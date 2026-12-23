// Compile together with Windows/IStream/BufferedPlaylist.cs and System.Net.Http.dll.
// No origin requests leave this process.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IStream.Windows
{
    internal static class BufferedPlaylistChecks
    {
        static readonly Uri Address = new Uri("https://origin.invalid/main/master.m3u8?private=1");
        const string Referer = "https://site.invalid/watch";
        const string Master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1500\nlow.m3u8\n" +
            "#EXT-X-STREAM-INF:CODECS=\"avc1.640028,mp4a.40.2\",BANDWIDTH=5000\nhigh.m3u8\n";
        const string Simple = "#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXTINF:5,\nclip.ts\n#EXT-X-ENDLIST\n";

        sealed class LocalOrigin : HttpMessageHandler
        {
            internal readonly ConcurrentDictionary<int, int> Calls = new ConcurrentDictionary<int, int>();
            internal readonly TaskCompletionSource<bool>[] Gates = Enumerable.Range(0, 24)
                .Select(i => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            internal bool InvalidRequest, Map, Variant, Truncate;
            internal int Running, Requests;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref Requests);
                if (Interlocked.Increment(ref Running) > 4 || request.Headers.Referrer == null ||
                    request.Headers.Referrer.AbsoluteUri != Referer) InvalidRequest = true;
                try
                {
                    var uri = request.RequestUri;
                    if (uri.AbsoluteUri == "https://origin.invalid/main/high.m3u8")
                    {
                        Variant = true;
                        const string head = "#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXT-X-MEDIA-SEQUENCE:45\n" +
                            "#EXT-X-MAP:URI=\"init.mp4?secret=1\"\n";
                        var list = head + String.Concat(Enumerable.Range(0, Gates.Length).Select(i =>
                            (i == 18 ? "#EXT-X-DISCONTINUITY\n" : "") +
                            "#EXTINF:10,https://private.invalid/\n" + i + ".m4s?secret=1\n")) + "#EXT-X-ENDLIST\n";
                        return new HttpResponseMessage(HttpStatusCode.OK) {
                            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://cdn.invalid/stream/media.m3u8"),
                            Content = new StringContent(list)
                        };
                    }
                    if (uri.AbsolutePath == "/main/clip.ts")
                    {
                        var content = new ByteArrayContent(new byte[] { 71, 26, 55, 60 });
                        if (Truncate) content.Headers.ContentLength = 200;
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                    }
                    if (uri.Host != "cdn.invalid" || uri.Query != "?secret=1" || !uri.AbsolutePath.StartsWith("/stream/"))
                        InvalidRequest = true;
                    int number = -1;
                    if (uri.AbsolutePath == "/stream/init.mp4") Map = true;
                    else
                    {
                        number = Int32.Parse(Path.GetFileNameWithoutExtension(uri.AbsolutePath));
                        Calls.AddOrUpdate(number, 1, (_, count) => count + 1);
                        var gate = Gates[number];
                        using (ct.Register(() => gate.TrySetCanceled())) await gate.Task.ConfigureAwait(false);
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK) {
                        Content = new ByteArrayContent(new byte[] { 0, 1, (byte)(number + 1), 255 })
                    };
                }
                finally { Interlocked.Decrement(ref Running); }
            }
        }

        static void Check(bool value, string label)
        {
            if (!value) throw new Exception(label);
        }

        static async Task WaitFor(Func<bool> condition)
        {
            for (int i = 0; i < 500; i++)
            {
                if (condition()) return;
                await Task.Delay(10);
            }
            throw new Exception("Timed out waiting for the next request");
        }

        static async Task Playback(string folder)
        {
            var origin = new LocalOrigin();
            using (var client = new HttpClient(origin))
            using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                foreach (int i in new[] { 0, 1, 10, 11, 12 }) origin.Gates[i].SetResult(true);
                var opening = BufferedPlaylist.Prepare(client, Address, Master, Referer, folder, 102, stop.Token);
                await WaitFor(() => origin.Calls.ContainsKey(12) && origin.Calls.ContainsKey(2));
                Check(!opening.IsCompleted, "Started before 25 seconds were available");
                origin.Gates[2].SetResult(true);
                var playlist = await opening;
                Check(playlist != null && origin.Map && origin.Variant, "Missing variant or initialization segment");
                Check(!playlist.Completion.IsCompleted && File.Exists(await playlist.Segment("s13.m4s")),
                    "Did not prime the resume region before startup");
                string local = Encoding.UTF8.GetString(playlist.Manifest);
                Check(local.Contains("#EXT-X-MAP:URI=\"s0.mp4\"") && local.Contains("#EXT-X-MEDIA-SEQUENCE:45") &&
                    local.Contains("#EXT-X-DISCONTINUITY") && !local.Contains("https:") && !local.Contains("secret"),
                    "Manifest rewriting leaked metadata or lost required tags");
                Check(await playlist.Segment("../s1.m4s") == null && await playlist.Segment("s2.ts") == null,
                    "Only declared segment names may be served");

                await WaitFor(() => origin.Running == 4 && origin.Calls.ContainsKey(6));
                var sought = playlist.Segment("s18.m4s");
                var duplicate = playlist.Segment("s18.m4s");
                origin.Gates[3].SetResult(true);
                await WaitFor(() => origin.Calls.ContainsKey(17));
                Check(!origin.Calls.ContainsKey(7), "Seek did not jump ahead of sequential prefetch");
                origin.Gates[17].SetResult(true);
                var result = await sought;
                Check(result == await duplicate && File.ReadAllBytes(result).SequenceEqual(new byte[] { 0, 1, 18, 255 }),
                    "Segment bytes were altered or work duplicated");
                foreach (var gate in origin.Gates) gate.TrySetResult(true);
                await playlist.Completion;
                Check(origin.Running == 0 && !origin.InvalidRequest && origin.Calls.Count == 24 &&
                    origin.Calls.Values.All(n => n == 1), "Unexpected connection count, duplicate fetch or missing Referer");
            }
        }

        static async Task Cancel(string folder)
        {
            var origin = new LocalOrigin();
            using (var client = new HttpClient(origin))
            using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                for (int i = 0; i < 3; ++i) origin.Gates[i].SetResult(true);
                var playlist = await BufferedPlaylist.Prepare(client, Address, Master, Referer, folder, 0, stop.Token);
                var waiting = playlist.Segment("s22.m4s");
                stop.Cancel();
                await playlist.Completion;
                Check(origin.Running == 0 && await waiting == null, "Cancellation left a writer or reader open");
            }
        }

        static async Task Validation(string root)
        {
            var origin = new LocalOrigin();
            using (var client = new HttpClient(origin))
            {
                foreach (var invalid in new[] {
                    "not a playlist", Simple.Replace("#EXT-X-ENDLIST", ""), Simple.Replace("clip.ts", "file:///local"),
                    Simple.Replace("#EXTINF:", "#EXT-X-BYTERANGE:16@0\n#EXTINF:"),
                    Simple.Replace("#EXTINF:", "#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:"),
                    Master.Replace("#EXTM3U", "#EXTM3U\n#EXT-X-SESSION-KEY:METHOD=SAMPLE-AES,URI=\"key\""),
                    Master.Replace("BANDWIDTH=5000", "AUDIO=\"external\",BANDWIDTH=5000"),
                    Simple.Replace("#EXTINF:5,", "#EXTINF:-1,") })
                {
                    Check(await BufferedPlaylist.Prepare(client, Address, invalid, Referer, root, 0, CancellationToken.None)
                          == null, "Invalid manifest was buffered");
                }
                Check(origin.Requests == 0, "Unsupported manifest triggered segment traffic");
                origin.Truncate = true;
                Check(await BufferedPlaylist.Prepare(client, Address, Simple, Referer, root, 0, CancellationToken.None)
                    == null && !File.Exists(Path.Combine(root, "s0.ts")), "Incomplete file was made available");
                origin.Truncate = false;
                var simple = await BufferedPlaylist.Prepare(client, Address, Simple, Referer, root, 0, CancellationToken.None);
                Check(simple != null && File.ReadAllBytes(await simple.Segment("s0.ts"))[0] == 71, "Short VOD failed");
                await simple.Completion;
            }
        }

        static void Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "iPlex-buffer-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                Playback(Path.Combine(root, "playback")).GetAwaiter().GetResult();
                Cancel(Path.Combine(root, "cancel")).GetAwaiter().GetResult();
                Validation(Path.Combine(root, "validation")).GetAwaiter().GetResult();
                Console.WriteLine("Offline HLS preparation, resume, seeking, cancellation and fallback checks passed.");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }
    }
}
