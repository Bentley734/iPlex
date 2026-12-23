using System;
using System.Collections.Concurrent;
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
    // Exercises both HTTP hops on loopback. The origin can hold selected blocks
    // until we know that an overlapping seek, open, or disposal is in progress.
    internal static class StreamBufferChecks
    {
        const int Block = 4 * 1024 * 1024;
        const string Referer = "https://example.invalid/watch";

        sealed class Origin : IDisposable
        {
            readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            readonly ConcurrentBag<Task> handlers = new ConcurrentBag<Task>();
            readonly Task accepting;
            internal readonly ConcurrentDictionary<int, int> Requested = new ConcurrentDictionary<int, int>();
            internal readonly TaskCompletionSource<bool>[] Release = Enumerable.Range(0, 10)
                .Select(i => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            internal readonly byte[] Video;
            internal volatile bool BadHeaders;
            internal int FailedBlock = -1;
            internal int SegmentRequests;

            internal Origin(int length = 0)
            {
                Video = new byte[length];
                for (int i = 0; i < Video.Length; i++) Video[i] = (byte)(i * 13 + (i >> 15) * 31);
                listener.Start();
                accepting = Accept();
            }

            internal PlaybackSource Source(string name)
            {
                return new PlaybackSource { Url = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port +
                    "/" + name + "?signed=private"), Referer = Referer };
            }

            async Task Accept()
            {
                try
                {
                    while (true)
                    {
                        var connection = await listener.AcceptTcpClientAsync();
                        handlers.Add(Respond(connection));
                    }
                }
                catch (ObjectDisposedException) { }
                catch (SocketException) { }
            }

            async Task Respond(TcpClient connection)
            {
                using (connection)
                using (var stream = connection.GetStream())
                using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
                {
                    string request = await reader.ReadLineAsync();
                    if (request == null) return;
                    string name = request.Split(' ')[1].Split('?')[0];
                    string line, referer = null, agent = null;
                    RangeHeaderValue range = null;
                    while (!String.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                        int at = line.IndexOf(':');
                        if (at < 0) continue;
                        var value = line.Substring(at + 1).Trim();
                        switch (line.Substring(0, at).ToLowerInvariant())
                        {
                            case "range": range = RangeHeaderValue.Parse(value); break;
                            case "referer": referer = value; break;
                            case "user-agent": agent = value; break;
                            case "cookie": BadHeaders = true; break;
                        }
                    }
                    if (agent == null || !agent.Contains("iStream/") || referer != Referer) BadHeaders = true;
                    byte[] data = Video;
                    int offset = 0, count = data.Length;
                    string type = "video/mp4", status = "200 OK";
                    if (name == "/direct.mp4")
                    {
                        var bytes = range.Ranges.Single();
                        offset = (int)bytes.From.Value;
                        int end = Math.Min(data.Length - 1, (int)bytes.To.Value);
                        count = end - offset + 1;
                        status = "206 Partial Content\r\nContent-Range: bytes " + offset + "-" + end + "/" + data.Length;
                        int index = offset / Block;
                        Requested.AddOrUpdate(index, 1, (_, times) => times + 1);
                        await Release[index].Task;
                        if (index == FailedBlock) { status = "503 Service Unavailable"; count = 0; }
                    }
                    else if (name == "/show.m3u8")
                    {
                        type = "application/vnd.apple.mpegurl";
                        data = Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-TARGETDURATION:10\n" +
                            "#EXTINF:10,\na.ts?private=1\n#EXTINF:9,\nb.ts?private=2\n#EXT-X-ENDLIST\n");
                        count = data.Length;
                    }
                    else if (name == "/a.ts" || name == "/b.ts")
                    {
                        Interlocked.Increment(ref SegmentRequests);
                        type = "video/mp2t";
                        data = new byte[] { 71, (byte)name[1], 32, 33, 173 };
                        count = data.Length;
                    }
                    else if (name != "/single.mp4") throw new Exception("Unexpected fixture request");
                    var headers = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Length: " + count +
                        "\r\nContent-Type: " + type + "\r\nSet-Cookie: upstream=private\r\nConnection: close\r\n\r\n");
                    try
                    {
                        await stream.WriteAsync(headers, 0, headers.Length);
                        await stream.WriteAsync(data, offset, count);
                    }
                    catch (IOException) { } // The cancellation checks intentionally close a client first.
                }
            }

            public void Dispose()
            {
                listener.Stop();
                foreach (var block in Release) block.TrySetResult(true);
                accepting.GetAwaiter().GetResult();
                Task.WhenAll(handlers).GetAwaiter().GetResult();
            }
        }

        static void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
        }

        static async Task WaitFor(Func<bool> ready, string description)
        {
            for (int i = 0; i < 1000; i++)
            {
                if (ready()) return;
                await Task.Delay(10);
            }
            throw new TimeoutException(description);
        }

        static async Task Close(StreamBuffer buffer)
        {
            buffer.Dispose();
            buffer.Dispose();
            await WaitFor(() => buffer.Cleanup.IsCompleted, "Disposal did not release active requests");
            await buffer.Cleanup;
            Check(((Task<bool>)buffer.Cleanup).Result, "The video cache could not be removed");
        }

        static async Task RangePlayback(HttpClient player)
        {
            using (var remote = new Origin(9 * Block + 7247))
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
            {
                for (int i = 0; i < 3; i++) remote.Release[i].SetResult(true);
                var opening = StreamBuffer.Open(remote.Source("direct.mp4"), 0, deadline.Token);
                await WaitFor(() => remote.Requested.ContainsKey(3) && remote.Requested.ContainsKey(4),
                    "Missing startup ranges");
                Check(!opening.IsCompleted, "Player received a URL before the first 16 MiB were ready");
                remote.Release[3].SetResult(true);
                var buffer = await opening;
                Check(buffer != null && buffer.Address.IsLoopback && buffer.Address.Query == "", "Direct open failed");
                try
                {
                    await WaitFor(() => remote.Requested.ContainsKey(5), "No proactive fetch beyond startup");
                    using (var request = new HttpRequestMessage(HttpMethod.Head, buffer.Address))
                    using (var response = await player.SendAsync(request))
                    {
                        Check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength == remote.Video.Length
                            && !response.Headers.Contains("Set-Cookie"), "Invalid local HEAD response");
                    }

                    const int start = 8 * Block + 295, length = 32768;
                    using (var request = new HttpRequestMessage(HttpMethod.Get, buffer.Address))
                    {
                        request.Headers.Range = new RangeHeaderValue(start, start + length - 1);
                        using (var response = await player.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
                        {
                            Check(response.StatusCode == HttpStatusCode.PartialContent &&
                                response.Content.Headers.ContentRange.From == start, "Seek did not return 206");
                            // The seek must work while both prefetch readers are blocked.
                            await WaitFor(() => remote.Requested.ContainsKey(8), "The seek did not take priority");
                            Check(!remote.Requested.ContainsKey(6), "Unexpected sequential read before the seek");
                            remote.Release[8].SetResult(true);
                            var bytes = await response.Content.ReadAsByteArrayAsync();
                            Check(remote.Video.Skip(start).Take(length).SequenceEqual(bytes), "Incorrect seek bytes");
                        }
                    }
                    foreach (var block in remote.Release) block.TrySetResult(true);
                    await WaitFor(() => remote.Requested.Count == 10, "Prefetch skipped earlier ranges after a seek");
                    var full = await player.GetByteArrayAsync(buffer.Address);
                    Check(remote.Video.SequenceEqual(full), "Direct response differed from the original bytes");
                    Check(!remote.BadHeaders && remote.Requested.Values.All(n => n == 1), "Duplicate ranges or lost headers");
                }
                finally { Close(buffer).GetAwaiter().GetResult(); }
            }
        }

        static async Task SequentialAndHls(HttpClient player)
        {
            using (var remote = new Origin(Block + 193))
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                var sequential = await StreamBuffer.Open(remote.Source("single.mp4"), 0, deadline.Token);
                Check(sequential != null, "Origin without byte ranges failed");
                try
                {
                    var data = await player.GetByteArrayAsync(sequential.Address);
                    Check(remote.Video.SequenceEqual(data), "Sequential stream altered bytes");
                }
                finally { Close(sequential).GetAwaiter().GetResult(); }

                var playlist = await StreamBuffer.Open(remote.Source("show.m3u8"), 0, deadline.Token);
                Check(playlist != null, "Local HLS endpoint failed to start");
                try
                {
                    var text = await player.GetStringAsync(playlist.Address);
                    Check(text.Contains("s0.ts") && text.Contains("s1.ts") && !text.Contains("private") &&
                        !text.Contains("http"), "Upstream paths appeared in local manifest");
                    var data = await player.GetByteArrayAsync(new Uri(playlist.Address, "s1.ts"));
                    Check(data.SequenceEqual(new byte[] { 71, (byte)'b', 32, 33, 173 }), "HLS response altered bytes");
                    Check(remote.SegmentRequests == 2 && !remote.BadHeaders, "Incorrect HLS origin requests");
                }
                finally { Close(playlist).GetAwaiter().GetResult(); }
            }
        }

        static async Task Cancel()
        {
            using (var remote = new Origin(6 * Block))
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                var opening = StreamBuffer.Open(remote.Source("direct.mp4"), 0, deadline.Token);
                await WaitFor(() => remote.Requested.Count == 1, "First range never arrived");
                deadline.Cancel();
                await WaitFor(() => opening.IsCompleted, "Cancellation did not interrupt startup");
                Check(opening.IsCanceled, "Canceled open returned a playable URL");
            }
            using (var remote = new Origin(6 * Block))
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                for (int i = 0; i < 4; i++) remote.Release[i].SetResult(true);
                var buffer = await StreamBuffer.Open(remote.Source("direct.mp4"), 0, deadline.Token);
                Check(buffer != null, "Unable to open test video");
                await WaitFor(() => remote.Requested.ContainsKey(4), "No pending read during disposal");
                await Close(buffer);
            }
        }

        static async Task Interrupted(HttpClient player)
        {
            using (var remote = new Origin(5 * Block) { FailedBlock = 4 })
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                foreach (var release in remote.Release) release.TrySetResult(true);
                var buffer = await StreamBuffer.Open(remote.Source("direct.mp4"), 0, deadline.Token);
                Check(buffer != null && !buffer.ReadFailed, "Startup incorrectly failed on a future range");
                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, buffer.Address))
                    {
                        request.Headers.Range = new RangeHeaderValue(4 * Block, null);
                        try { using (var response = await player.SendAsync(request)) { } }
                        catch (HttpRequestException) { }
                    }
                    Check(remote.Requested[4] == 3 && buffer.ReadFailed, "Interrupted stream mistaken for completion");
                }
                finally { Close(buffer).GetAwaiter().GetResult(); }
            }
        }

        static void Main()
        {
            using (var player = new HttpClient(new HttpClientHandler { UseProxy = false, UseCookies = false })
                { Timeout = TimeSpan.FromSeconds(12) })
            {
                RangePlayback(player).GetAwaiter().GetResult();
                SequentialAndHls(player).GetAwaiter().GetResult();
                Interrupted(player).GetAwaiter().GetResult();
                Cancel().GetAwaiter().GetResult();
            }
            Console.WriteLine("Loopback range, startup, seek, sequential, HLS and disposal checks passed.");
        }
    }
}
