using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IStream.Windows
{
    // One URL capability per playback, bound only to loopback. No upstream URL or Plex
    // token is included in the player address, the manifest, or any cache filename.
    internal sealed class StreamBuffer : IDisposable
    {
        const int Block = 4 * 1024 * 1024;
        const long Reserve = 512L * 1024 * 1024;
        static readonly HashSet<Task> active = new HashSet<Task>();
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        readonly CancellationToken stop;
        readonly HttpClient client;
        readonly Uri remote;
        readonly string referer, folder;
        readonly string route = "/" + Guid.NewGuid().ToString("N") + "/";
        readonly object gate = new object();
        readonly List<Task> connections = new List<Task>();
        TcpListener listener;
        BufferedPlaylist playlist;
        Task[] writers = new Task[0];
        Task server;
        long size;
        int cursor, closed, consecutiveFailures;
        bool[] claimed;
        bool canSeek, priorityBusy;
        internal volatile bool ReadFailed;
        TaskCompletionSource<bool>[] ready;
        string mime = "application/octet-stream";
        internal Uri Address { get; private set; }
        readonly TaskCompletionSource<bool> cleaned = Signal();
        internal Task Cleanup { get { return cleaned.Task; } }
        static TaskCompletionSource<bool> Signal()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        StreamBuffer(PlaybackSource source)
        {
            stop = lifetime.Token;
            remote = source.Url;
            referer = source.Referer;
            client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = !source.IsPlex, UseCookies = false,
                MaxConnectionsPerServer = 6 }) { Timeout = TimeSpan.FromSeconds(45) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("iStream/" + BuildInfo.Version);
            folder = Path.Combine(Path.GetTempPath(), "iPlex-" + Guid.NewGuid().ToString("N"));
            lock (active) active.Add(Cleanup);
        }

        // The message loop is gone, so a pending Open must be able to cancel on a pool thread.
        internal static void FinishCleanup()
        {
            Task[] pending;
            lock (active) pending = active.ToArray();
            Task.WaitAll(pending, TimeSpan.FromSeconds(3));
        }

        internal static async Task<StreamBuffer> Open(PlaybackSource source, double resume, CancellationToken cancel)
        {
            var cache = new StreamBuffer(source);
            bool started = false;
            try
            {
                using (cancel.Register(cache.lifetime.Cancel))
                {
                    await Task.Run(() => cache.Prepare(resume), cancel).ConfigureAwait(false);
                    cancel.ThrowIfCancellationRequested();
                }
                if (cache.Address == null) return null;
                started = true;
                return cache;
            }
            // A server that does not support prefetch can still play directly in VLC.
            catch (Exception)
            {
                cancel.ThrowIfCancellationRequested();
                return null;
            }
            finally { if (!started) cache.Dispose(); }
        }

        Task<HttpResponseMessage> Fetch(int index)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, remote);
            if (Network.WebUri(referer) != null) request.Headers.Referrer = Network.WebUri(referer);
            long start = (long)index * Block;
            request.Headers.Range = new RangeHeaderValue(start, size == 0 ? Block - 1 : Math.Min(size, start + Block) - 1);
            return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop);
        }

        async Task Prepare(double resume)
        {
            Directory.CreateDirectory(folder);
            HttpResponseMessage response = await Fetch(0);
            try
            {
                response.EnsureSuccessStatusCode();
                var content = response.Content;
                var headers = content.Headers;
                var address = response.RequestMessage.RequestUri;
                string type = headers.ContentType == null ? "" : headers.ContentType.MediaType.ToLowerInvariant();
                if (type.StartsWith("video/") || type.StartsWith("audio/")) mime = type;
                bool ranges = response.StatusCode == HttpStatusCode.PartialContent;
                var range = headers.ContentRange;
                size = ranges ? (range == null ? 0 : range.Length ?? 0) : headers.ContentLength ?? 0;
                var input = await content.ReadAsStreamAsync();
                var initial = new byte[4096];
                int count = 0;
                do
                {
                    int read = await Read(input, initial, count, initial.Length - count);
                    if (read == 0) break;
                    count += read;
                } while (count < 12);
                if (count == 0) return;
                if (type.Contains("mpegurl") || address.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                    Encoding.UTF8.GetString(initial, 0, count).TrimStart('\uFEFF',' ','\r','\n','\t').StartsWith("#EXTM3U", StringComparison.Ordinal))
                {
                    if (size > Block) return;
                    using (var text = new MemoryStream())
                    {
                        text.Write(initial, 0, count);
                        while (text.Length < Block)
                        {
                            int read = await Read(input, initial, 0, initial.Length);
                            if (read == 0) break;
                            text.Write(initial, 0, read);
                        }
                        if (text.Length >= Block) return;
                        playlist = await BufferedPlaylist.Prepare(client, address, Encoding.UTF8.GetString(text.ToArray()),
                            referer, folder, resume, stop);
                    }
                    if (playlist == null) return;
                }
                else
                {
                    if (size <= 0 || size > new DriveInfo(Path.GetPathRoot(folder)).AvailableFreeSpace - Reserve ||
                        size > 1024L * 1024 * 1024 * 1024 || type.StartsWith("text/") || type.Contains("json")) return;
                    ready = Enumerable.Range(0, (int)((size + Block - 1) / Block)).Select(i => Signal()).ToArray();
                    claimed = new bool[ready.Length];
                    stop.Register(() => { foreach (var item in ready) item.TrySetResult(false); });
                    if (ranges)
                    {
                        CheckRange(response, 0);
                        canSeek = true;
                        claimed[0] = true;
                        cursor = 1;
                        writers = new[] { Fill(), Fill() };
                        await WriteBlock(0, input, initial, count);
                    }
                    else
                    {
                        // One long download for origins that ignore Range. Keep its response alive until EOF.
                        writers = new[] { Sequential(response, input, initial, count) };
                        response = null;
                    }
                    // Prime 16 MiB (or the full file for short clips) before handing the URL to VLC.
                    for (int index = 0; index < Math.Min(4, ready.Length); index++)
                        if (!await ready[index].Task) return;
                }
                stop.ThrowIfCancellationRequested();
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start(16);
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string ext = Path.GetExtension(remote.AbsolutePath);
                if (ext.Length > 8 || ext.Skip(1).Any(c => !Char.IsLetterOrDigit(c))) ext = "";
                Address = new Uri("http://127.0.0.1:" + port + route + (playlist == null ? "video" + ext : "video.m3u8"));
                server = Serve();
            }
            finally { if (response != null) response.Dispose(); }
        }

        async Task<int> Read(Stream input, byte[] data, int offset, int count)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using (timeout.Token.Register(input.Dispose))
                    return await input.ReadAsync(data, offset, count, timeout.Token);
            }
        }

        void CheckRange(HttpResponseMessage response, int index)
        {
            var range = response.Content.Headers.ContentRange;
            long start = (long)index * Block;
            if (response.StatusCode != HttpStatusCode.PartialContent || range == null || range.From != start ||
                range.To != Math.Min(start + Block, size) - 1 || range.Length != size)
                throw new InvalidDataException("Video range changed.");
        }

        string BlockPath(int index) { return Path.Combine(folder, "part-" + index); }

        async Task WriteBlock(int index, Stream input, byte[] initial, int count)
        {
            var data = new byte[128 * 1024];
            long left = Math.Min(Block, size - (long)Block * index) - count;
            if (left < 0 || new DriveInfo(Path.GetPathRoot(folder)).AvailableFreeSpace < Reserve + Block)
                throw new IOException("Insufficient buffer space.");
            using (var file = File.Create(BlockPath(index)))
            {
                if (count > 0) await file.WriteAsync(initial, 0, count, stop);
                while (left > 0)
                {
                    int read = await Read(input, data, 0, (int)Math.Min(data.Length, left));
                    if (read == 0) throw new EndOfStreamException();
                    await file.WriteAsync(data, 0, read, stop);
                    left -= read;
                }
            }
            Interlocked.Exchange(ref consecutiveFailures, 0);
            ready[index].TrySetResult(true);
        }

        async Task Sequential(HttpResponseMessage response, Stream input, byte[] initial, int count)
        {
            using (response)
            try
            {
                for (int i = 0; i < ready.Length; i++) await WriteBlock(i, input, initial, i == 0 ? count : 0);
            }
            catch (Exception) { foreach (var item in ready) item.TrySetResult(false); }
        }

        async Task Fill()
        {
            while (!stop.IsCancellationRequested)
            {
                int index;
                lock (gate)
                {
                    while (cursor < claimed.Length && claimed[cursor]) cursor++;
                    if (cursor == claimed.Length)
                    {
                        cursor = Array.IndexOf(claimed, false);
                        if (cursor < 0) { cursor = claimed.Length; return; }
                    }
                    index = cursor++;
                    claimed[index] = true;
                }
                await DownloadBlock(index);
                if (Volatile.Read(ref consecutiveFailures) >= 3) return;
            }
        }

        async Task DownloadBlock(int index)
        {
            if (ready[index].Task.IsCompleted) return;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var response = await Fetch(index))
                    {
                        CheckRange(response, index);
                        await WriteBlock(index, await response.Content.ReadAsStreamAsync(), null, 0);
                    }
                    break;
                }
                catch (Exception)
                {
                    if (stop.IsCancellationRequested) return;
                    if (attempt == 2)
                    {
                        ready[index].TrySetResult(false);
                        // An expired URL should not generate thousands of further requests.
                        if (Interlocked.Increment(ref consecutiveFailures) >= 3)
                            foreach (var part in ready) part.TrySetResult(false);
                        return;
                    }
                }
                await Task.Delay(300 * (attempt + 1));
            }
        }

        // Allow one out-of-order read for an MP4 index or a seek even if both
        // prefetch workers are waiting on slow ranges. Share in-flight requests.
        async Task<bool> NeedBlock(int index)
        {
            bool urgent = false;
            lock (gate)
            {
                if (canSeek && !claimed[index])
                {
                    cursor = index;
                    if (!priorityBusy)
                    {
                        urgent = priorityBusy = claimed[index] = true;
                    }
                }
            }
            if (urgent)
            {
                try { await DownloadBlock(index); }
                finally { lock (gate) priorityBusy = false; }
            }
            if (await ready[index].Task) return true;
            if (!stop.IsCancellationRequested) ReadFailed = true;
            return false;
        }

        async Task Serve()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient peer;
                try { peer = await listener.AcceptTcpClientAsync(); }
                catch (Exception) { break; }
                connections.RemoveAll(t => t.IsCompleted);
                if (connections.Count >= 16) { peer.Close(); continue; }
                connections.Add(Respond(peer));
            }
            await Task.WhenAll(connections);
        }

        static Task Headers(NetworkStream output, string message)
        {
            byte[] bytes = Encoding.ASCII.GetBytes("HTTP/1.1 " + message +
                "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            return output.WriteAsync(bytes, 0, bytes.Length);
        }

        async Task Respond(TcpClient peer)
        {
            try
            {
                using (peer)
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
                using (timeout.Token.Register(peer.Close))
                using (var output = peer.GetStream())
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    var bytes = new byte[16384];
                    int count = 0;
                    string headers;
                    do
                    {
                        int n = await output.ReadAsync(bytes, count, bytes.Length - count, timeout.Token);
                        if (n <= 0) return;
                        count += n;
                        headers = Encoding.ASCII.GetString(bytes, 0, count);
                    } while (count < bytes.Length && !headers.Contains("\r\n\r\n"));
                    if (!headers.Contains("\r\n\r\n")) return;
                    timeout.CancelAfter(Timeout.Infinite);
                    var lines = headers.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var request = lines[0].Split(' ');
                    if (request.Length != 3 || (request[0] != "GET" && request[0] != "HEAD") ||
                        !request[1].StartsWith(route, StringComparison.Ordinal)) { await Headers(output, "404 Not Found"); return; }
                    string name = request[1].Substring(route.Length);
                    bool main = request[1] == Address.AbsolutePath;
                    if (name.Length == 0 || name.Length > 80 || name.Any(c => !Char.IsLetterOrDigit(c) && c != '.'))
                        return;
                    string segment = null;
                    long length = size;
                    string contentType = mime;
                    if (!main)
                    {
                        if (playlist == null || !playlist.Contains(name)) { await Headers(output, "404 Not Found"); return; }
                        segment = await playlist.Segment(name);
                        if (segment == null)
                        {
                            if (!stop.IsCancellationRequested) ReadFailed = true;
                            await Headers(output, "502 Bad Gateway");
                            return;
                        }
                        length = new FileInfo(segment).Length;
                        contentType = name.EndsWith(".ts") ? "video/mp2t" : name.EndsWith(".aac") ? "audio/aac" :
                            name.EndsWith(".mp3") ? "audio/mpeg" : name.EndsWith(".m4a") ? "audio/mp4" : "video/mp4";
                    }
                    else if (playlist != null)
                    {
                        length = playlist.Manifest.Length;
                        contentType = "application/vnd.apple.mpegurl";
                    }
                    string range = lines.FirstOrDefault(line => line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
                    long start = 0, end = length - 1;
                    if (range != null)
                    {
                        RangeHeaderValue parsed;
                        if (!RangeHeaderValue.TryParse(range.Substring(6).Trim(), out parsed) ||
                            parsed.Unit != "bytes" || parsed.Ranges.Count != 1)
                        { await Headers(output, "416 Range Not Satisfiable"); return; }
                        var part = parsed.Ranges.Single();
                        start = part.From ?? Math.Max(0, length - part.To.Value);
                        if (part.From.HasValue && part.To.HasValue) end = Math.Min(end, part.To.Value);
                        if (start > end) { await Headers(output, "416 Range Not Satisfiable\r\nContent-Range: bytes */" + length); return; }
                    }
                    string status = range == null ? "200 OK" : "206 Partial Content\r\nContent-Range: bytes " + start + "-" + end + "/" + length;
                    await Headers(output, status + "\r\nAccept-Ranges: bytes\r\nContent-Type: " + contentType +
                        "\r\nContent-Length: " + (end - start + 1));
                    if (request[0] == "HEAD") return;
                    if (playlist != null && main)
                    {
                        await output.WriteAsync(playlist.Manifest, (int)start, (int)(end - start + 1), stop);
                        return;
                    }
                    byte[] data = new byte[128 * 1024];
                    while (start <= end && !stop.IsCancellationRequested)
                    {
                        int index = (int)(start / Block);
                        string path = segment;
                        if (path == null)
                        {
                            if (!await NeedBlock(index)) return;
                            path = BlockPath(index);
                        }
                        using (var file = File.OpenRead(path))
                        {
                            file.Position = segment == null ? start % Block : start;
                            if (file.Position >= file.Length) return;
                            while (start <= end && file.Position < file.Length)
                            {
                                int n = await file.ReadAsync(data, 0, (int)Math.Min(data.Length, end - start + 1), stop);
                                if (n == 0) return;
                                await output.WriteAsync(data, 0, n, stop);
                                start += n;
                            }
                        }
                    }
                }
            }
            catch (Exception) { } // VLC closes the previous HTTP connection on seek.
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            lifetime.Cancel();
            if (listener != null) listener.Stop();
            client.Dispose();
            Task.Run(async () => {
                try
                {
                    var tasks = new List<Task>(writers);
                    if (server != null) tasks.Add(server);
                    if (playlist != null) tasks.Add(playlist.Completion);
                    try { await Task.WhenAll(tasks); } catch (Exception) { }
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
                    cleaned.TrySetResult(true);
                }
                catch (Exception) { cleaned.TrySetResult(false); }
                finally
                {
                    lock (active) active.Remove(Cleanup);
                    lifetime.Dispose();
                }
            });
        }
    }
}
