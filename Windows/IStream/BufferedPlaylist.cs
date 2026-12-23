using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace IStream.Windows
{
    // Only complete, clear VOD playlists are buffered. VLC opens the original URL
    // for live, protected, byte-range or alternate-rendition presentations.
    internal sealed class BufferedPlaylist
    {
        const int Workers = 4, MaxManifest = 2 * 1024 * 1024, MaxSegment = 256 * 1024 * 1024;
        const long Reserve = 512L * 1024 * 1024;
        static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        sealed class Part
        {
            internal Uri Url;
            internal string Name;
            internal double Start, Duration;
            internal Part Map;
            internal int Index;
            internal bool Required;
            internal LinkedListNode<Part> Pending;
            internal readonly TaskCompletionSource<string> Ready =
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        readonly HttpClient client;
        readonly Uri referer;
        readonly string folder;
        readonly DriveInfo drive;
        readonly CancellationToken lifetime;
        readonly Dictionary<string, Part> paths = new Dictionary<string, Part>(StringComparer.Ordinal);
        readonly List<Part> media = new List<Part>();
        readonly LinkedList<Part> queue = new LinkedList<Part>();

        internal byte[] Manifest { get; private set; }
        internal Task Completion { get; private set; }

        BufferedPlaylist(HttpClient client, string referer, string folder, CancellationToken lifetime)
        {
            this.client = client;
            this.folder = Path.GetFullPath(folder);
            this.lifetime = lifetime;
            drive = new DriveInfo(Path.GetPathRoot(this.folder));
            Uri address;
            if (Uri.TryCreate(referer, UriKind.Absolute, out address) && Web(address)) this.referer = address;
        }

        internal static async Task<BufferedPlaylist> Prepare(HttpClient client, Uri playlistUrl, string initialPlaylist,
            string referer, string folder, double resumeSeconds, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (client == null || !Web(playlistUrl) || String.IsNullOrEmpty(folder)) return null;
            try
            {
                var buffer = new BufferedPlaylist(client, referer, folder, ct);
                var text = initialPlaylist;
                for (int depth = 0; depth < 3; depth++)
                {
                    if (String.IsNullOrEmpty(text) || text.Length > MaxManifest) return null;
                    var lines = text.TrimStart('\uFEFF').Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                    if (lines.Length < 3 || lines[0] != "#EXTM3U" ||
                        lines.Any(s => s.Length > 16384 || s.StartsWith("#EXT-X-KEY", StringComparison.OrdinalIgnoreCase) ||
                            s.StartsWith("#EXT-X-SESSION-KEY", StringComparison.OrdinalIgnoreCase))) return null;
                    if (!lines.Any(s => s.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)))
                    {
                        if (!buffer.ParseMedia(playlistUrl, lines)) return null;
                        return await buffer.Start(resumeSeconds).ConfigureAwait(false) ? buffer : null;
                    }

                    Uri variant = Variant(playlistUrl, lines);
                    if (variant == null || depth == 2) return null;
                    using (var data = new MemoryStream())
                    {
                        playlistUrl = await buffer.Fetch(variant, data, MaxManifest, ct).ConfigureAwait(false);
                        text = Utf8.GetString(data.ToArray());
                    }
                }
            }
            catch (Exception)
            {
                // Unsupported or unavailable sources fall back to VLC. Never log upstream URLs.
                ct.ThrowIfCancellationRequested();
            }
            return null;
        }

        static bool Web(Uri url)
        {
            return url != null && url.IsAbsoluteUri && (url.Scheme == "http" || url.Scheme == "https") &&
                !String.IsNullOrEmpty(url.Host) && url.UserInfo.Length == 0 && url.Fragment.Length == 0;
        }

        static Uri Resolve(Uri basis, string value)
        {
            Uri url;
            if (value.Length == 0 || value.Contains("{$") || value.Contains("\\") || value.Any(Char.IsControl) ||
                !Uri.TryCreate(basis, value, out url) || !Web(url)) throw new InvalidDataException();
            return url;
        }

        // Pick the highest bandwidth self-contained rendition. Never drop separate audio or subtitles.
        static Uri Variant(Uri basis, string[] lines)
        {
            Uri best = null;
            long bandwidth = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
                {
                    var attributes = line.Substring("#EXT-X-STREAM-INF:".Length);
                    var value = Regex.Match(attributes, @"(?:^|,)\s*BANDWIDTH=(\d+)(?:,|$)");
                    long rate;
                    if (!Int64.TryParse(value.Groups[1].Value, out rate) || rate <= 0 ||
                        Regex.IsMatch(attributes, @"(?:^|,)\s*(AUDIO|VIDEO|SUBTITLES)=") ||
                        ++i >= lines.Length || lines[i][0] == '#') return null;
                    var url = Resolve(basis, lines[i]);
                    if (rate > bandwidth) { bandwidth = rate; best = url; }
                }
                else if (line[0] != '#' || line.StartsWith("#EXT-X-DEFINE:", StringComparison.Ordinal) ||
                    line.StartsWith("#EXTINF:", StringComparison.Ordinal)) return null;
            }
            return best;
        }

        Part Add(Uri url, string extension)
        {
            if (paths.Count >= 20000) throw new InvalidDataException();
            var part = new Part { Name = "s" + paths.Count.ToString(Invariant) + extension, Url = url, Index = media.Count };
            paths.Add(part.Name, part);
            part.Pending = queue.AddLast(part);
            return part;
        }

        bool ParseMedia(Uri basis, string[] lines)
        {
            // Rebuild the manifest from known fields only; tags and labels can contain private URLs.
            var body = new StringBuilder();
            double duration = 0, start = 0, longest = 0;
            long sequence = 0;
            Part map = null;
            bool end = false;
            foreach (string line in lines.Skip(1))
            {
                if (line[0] == '#' && !line.StartsWith("#EXT", StringComparison.OrdinalIgnoreCase)) continue;
                if (end) return false;
                int colon = line.IndexOf(':');
                var tag = colon < 0 ? line : line.Substring(0, colon);
                var value = colon < 0 ? "" : line.Substring(colon + 1);
                switch (tag)
                {
                    case "#EXT-X-VERSION":
                    case "#EXT-X-TARGETDURATION":
                        int n;
                        if (!Int32.TryParse(value, NumberStyles.None, Invariant, out n) || n <= 0) return false;
                        break;
                    case "#EXT-X-MEDIA-SEQUENCE":
                        if (!Int64.TryParse(value, NumberStyles.None, Invariant, out sequence)) return false;
                        break;
                    case "#EXT-X-PLAYLIST-TYPE":
                        if (value != "VOD") return false;
                        break;
                    case "#EXT-X-INDEPENDENT-SEGMENTS":
                    case "#EXT-X-PROGRAM-DATE-TIME":
                        break;
                    case "#EXT-X-MAP":
                        var match = Regex.Match(value, "^URI=\"([^\"]+)\"$");
                        if (!match.Success || duration > 0) return false;
                        map = Add(Resolve(basis, match.Groups[1].Value), ".mp4");
                        body.Append("#EXT-X-MAP:URI=\"").Append(map.Name).Append("\"\n");
                        break;
                    case "#EXT-X-DISCONTINUITY":
                        body.Append("#EXT-X-DISCONTINUITY\n");
                        break;
                    case "#EXTINF":
                        if (duration != 0 || !Double.TryParse(value.Split(',')[0], NumberStyles.AllowDecimalPoint,
                            Invariant, out duration) || !(duration > 0 && duration <= 86400)) return false;
                        break;
                    case "#EXT-X-ENDLIST":
                        end = true;
                        break;
                    default:
                        if (line[0] == '#' || duration <= 0) return false;
                        var url = Resolve(basis, line);
                        string extension = Path.GetExtension(url.AbsolutePath).ToLowerInvariant();
                        switch (extension)
                        {
                            case ".ts": case ".m4s": case ".mp4": case ".aac": case ".mp3": case ".m4a": break;
                            default: extension = map == null ? ".ts" : ".m4s"; break;
                        }
                        var part = Add(url, extension);
                        part.Map = map;
                        part.Duration = duration;
                        part.Start = start;
                        media.Add(part);
                        body.Append("#EXTINF:").Append(duration.ToString("0.#########", Invariant)).Append(",\n")
                            .Append(part.Name).Append('\n');
                        start += duration;
                        longest = Math.Max(duration, longest);
                        duration = 0;
                        break;
                }
            }
            if (!end || duration != 0 || media.Count == 0 || paths.Count == 0 || paths.Count > 20000) return false;
            Manifest = Utf8.GetBytes("#EXTM3U\n#EXT-X-VERSION:" + (map == null ? "3" : "6") +
                "\n#EXT-X-TARGETDURATION:" + Math.Ceiling(longest).ToString(Invariant) +
                "\n#EXT-X-MEDIA-SEQUENCE:" + sequence.ToString(Invariant) +
                "\n#EXT-X-PLAYLIST-TYPE:VOD\n" + body + "#EXT-X-ENDLIST\n");
            return true;
        }

        async Task<bool> Start(double resume)
        {
            if (!HasSpace()) return false;
            Directory.CreateDirectory(folder);
            int index = media.FindLastIndex(part => part.Start <= resume);
            if (index > 0 && resume < media[index].Start + media[index].Duration)
                Prioritize(index, resume, true);
            Prioritize(0, 0, true);

            var startup = paths.Values.Where(part => part.Required).Select(part => part.Ready.Task).ToArray();
            Completion = Run();
            var files = await Task.WhenAll(startup).ConfigureAwait(false);
            if (lifetime.IsCancellationRequested || files.Any(file => file == null))
            {
                await Completion.ConfigureAwait(false);
                lifetime.ThrowIfCancellationRequested();
                return false;
            }
            return true;
        }

        internal bool Contains(string name) { return paths.ContainsKey(name); }

        // Only the VLC-requested file and its immediate playback window jump the queue.
        // A seek shares any in-flight request rather than starting a second transfer.
        internal Task<string> Segment(string path)
        {
            Part part;
            if (path == null || lifetime.IsCancellationRequested || !paths.TryGetValue(path, out part))
                return Task.FromResult<string>(null);
            lock (queue)
            {
                if (part.Pending != null && part.Index < media.Count)
                    Prioritize(part.Index, media[part.Index].Start, false);
            }
            return part.Ready.Task;
        }

        void Prioritize(int first, double position, bool required)
        {
            int end = first + 1;
            while (end < media.Count && media[end].Start < position + 25) end++;
            for (int i = end - 1; i >= first; --i)
            {
                Promote(media[i], required);
                if (media[i].Map != null) Promote(media[i].Map, required);
            }
        }

        void Promote(Part part, bool required)
        {
            if (part.Pending == null) return;
            part.Required |= required;
            queue.Remove(part.Pending);
            queue.AddFirst(part.Pending);
        }

        async Task Run()
        {
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime))
            {
                try
                {
                    var workers = Enumerable.Range(0, Math.Min(Workers, paths.Count))
                        .Select(_ => Task.Run(() => Worker(stop))).ToArray();
                    await Task.WhenAll(workers).ConfigureAwait(false);
                }
                finally
                {
                    // Release every pending reader even when a startup transfer fails.
                    foreach (var part in paths.Values) part.Ready.TrySetResult(null);
                }
            }
        }

        async Task Worker(CancellationTokenSource stop)
        {
            while (!stop.IsCancellationRequested)
            {
                Part part;
                lock (queue)
                {
                    if (queue.Count == 0) return;
                    part = queue.First.Value;
                    queue.RemoveFirst();
                    part.Pending = null;
                }
                string file = null;
                try
                {
                    file = await Download(part, stop.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    if (part.Required || !HasSpace()) stop.Cancel();
                }
                finally { part.Ready.TrySetResult(file); }
            }
        }

        async Task<string> Download(Part part, CancellationToken token)
        {
            string path = Path.Combine(folder, part.Name);
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                bool created = false;
                try
                {
                    using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        created = true;
                        await Fetch(part.Url, output, MaxSegment, token).ConfigureAwait(false);
                    }
                    return path;
                }
                catch (Exception error)
                {
                    if (created) File.Delete(path);
                    if (attempt != 0 || token.IsCancellationRequested || !(error is HttpRequestException ||
                        error is IOException || error is OperationCanceledException) || !HasSpace()) throw;
                }
                await Task.Delay(300, token).ConfigureAwait(false);
            }
        }

        bool HasSpace()
        {
            // Recheck during long transfers, allowing for concurrent workers between probes.
            return drive.AvailableFreeSpace > Reserve + Workers * 2L * 1024 * 1024;
        }

        async Task<Uri> Fetch(Uri url, Stream output, int limit, CancellationToken token)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                if (referer != null) request.Headers.Referrer = referer;
                var ct = timeout.Token;
                using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false))
                using (ct.Register(response.Dispose))
                {
                    response.EnsureSuccessStatusCode();
                    var resolved = response.RequestMessage == null ? url : response.RequestMessage.RequestUri;
                    var expected = response.Content.Headers.ContentLength;
                    if (!Web(resolved) || response.StatusCode != HttpStatusCode.OK || expected > limit)
                        throw new InvalidDataException();
                    using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    {
                        var bytes = new byte[65536];
                        long total = 0, nextProbe = 0;
                        int read;
                        while ((read = await input.ReadAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false)) != 0)
                        {
                            if (total + read > limit) throw new InvalidDataException();
                            if (limit == MaxSegment && total >= nextProbe)
                            {
                                if (!HasSpace()) throw new IOException();
                                nextProbe = total + 1024 * 1024;
                            }
                            await output.WriteAsync(bytes, 0, read, ct).ConfigureAwait(false);
                            total += read;
                        }
                        if (total == 0 || (expected.HasValue && expected != total)) throw new IOException();
                    }
                    return resolved;
                }
            }
        }
    }
}
