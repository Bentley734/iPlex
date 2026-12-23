// Run with run-video-checks.ps1. The test executable links the production sources,
// but never connects to Plex or opens a player.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MusicRoom
{
    internal sealed partial class WindowsMediaService
    {
        static int checks;
        static void CheckVideo(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
            ++checks;
        }

        static Dictionary<string, object> Episode(long viewed, long offset, int count = 0)
        {
            return new Dictionary<string, object> {
                { "type", "episode" }, { "ratingKey", "12" }, { "title", "L’été" }, { "duration", 1800000 },
                { "viewOffset", offset }, { "viewCount", count }, { "lastViewedAt", viewed },
                { "grandparentTitle", "TV" }, { "parentIndex", 3 }, { "index", 4 }
            };
        }

        void CheckWatch()
        {
            account = "fixture";
            loginScope = "first";
            string scope = VideoScope("server");
            File.WriteAllText(TokenFile, "fixture");
            File.SetLastWriteTimeUtc(TokenFile, DateTime.UtcNow.AddHours(-1));
            long cutoff = new DateTimeOffset(File.GetLastWriteTimeUtc(TokenFile)).ToUnixTimeSeconds();
            string legacy = Json().Serialize(new { key = "77", type = "movie", seconds = 91 });
            videoWatch.Save("server", "8", "77", false, legacy, false, cutoff + 1);
            videoWatch.Save("server", "9", "77", false, legacy, false, cutoff - 1);
            videoWatch.Save("server", "10", "77", false, legacy, false, cutoff);
            AdoptLegacyWatch("server");
            CheckVideo(ResumeSeconds(videoWatch.Record(scope, "8", "77")) == 91, "Missing current-login legacy resume.");
            CheckVideo(videoWatch.Record(scope, "9", "77") == null && videoWatch.Record("server", "9", "77") != null,
                "A previous sign-in's progress should remain unclaimed.");
            CheckVideo(videoWatch.Record(scope, "10", "77") == null, "Ambiguous legacy row migrated.");
            CheckVideo(Journal("server").pending.Count == 0, "Migration must not send past viewing history.");
            var first = ReconcileVideo("server", "3", Episode(101, 240500, 1));
            CheckVideo(ResumeSeconds(first) == 240.5, "A Plex rewatch uses the partial offset.");
            CheckVideo(Str(first, "series") == "TV" && Str(first, "subtitle") == "S3 E4", "Missing series and episode labels.");
            CheckVideo(Num(videoWatch.Record(scope, "3", "12"), "updatedAt") == 101, "Plex timestamps must survive SQLite storage.");
            CheckVideo(videoWatch.Record(scope, "4", "12") == null, "A second library inherited the first one's progress.");
            CheckVideo(videoWatch.Record(VideoScope("other"), "3", "12") == null, "A second server inherited the first one's progress.");
            loginScope = "second";
            CheckVideo(videoWatch.Records(VideoScope("server"), "3").Count == 0, "A different sign-in inherited history.");
            loginScope = "first";
            CheckVideo(ResumeSeconds(ReconcileVideo("server", "3", Episode(100, 590000))) == 240.5, "Stale metadata replaced a newer save.");
            CheckVideo(ResumeSeconds(ReconcileVideo("server", "3", Episode(102, 42000))) == 42, "Newer rewind on another device was ignored.");
            ReconcileVideo("server", "3", Episode(103, 0, 1));
            CheckVideo(videoWatch.WatchedIds(scope, "3").Contains("12"), "Missing Plex completion.");
            ReconcileVideo("server", "3", Episode(104, 50000, 1));
            CheckVideo(!videoWatch.WatchedIds(scope, "3").Contains("12"), "Completed video cannot restart.");
            CheckVideo(ResumeSeconds(ReconcileVideo("server", "3", Episode(0, 0))) == 0, "Remote reset did not clear synced progress.");
            CheckVideo(Journal("server").pending.Count == 0, "Reading the server queued a write.");
            var media = ReconcileVideo("server", "3", Episode(106, 99000));
            string id = Guid.NewGuid().ToString("N");
            string folder = Path.Combine(OfflineRoot, id);
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "1.mkv"), new byte[1]);
            var download = new OfflineItem { id = id, videoServer = "server", videoLibrary = "3", videoScope = scope,
                kind = "episode", video = media, files = new List<OfflineFile> { new OfflineFile { name = "1.mkv" } } };
            File.WriteAllText(Path.Combine(folder, "media.json"), Json().Serialize(download));
            CheckVideo(OfflineVideo(id) != null && OfflinePosition(id) == 99, "Offline playback did not inherit the Plex position.");
            RememberOfflinePosition(id, 640.25, false, "paused");
            CheckVideo(HasPendingVideoProgress("server", "3", "12"), "Offline progress did not queue.");
            var stale = ReconcileVideo("server", "3", Episode(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 100, 5000));
            CheckVideo(ResumeSeconds(stale) == 640.25, "Plex overwrote an unsent offline save.");
            RememberOfflinePosition(id, 0, true);
            CheckVideo(OfflinePosition(id) == 0 && videoWatch.WatchedIds(scope, "3").Contains("12"), "Offline completion not recorded.");
            RememberOfflinePosition(id, 2, false, "paused");
            CheckVideo(videoWatch.WatchedIds(scope, "3").Contains("12") && Journal("server").pending.Single().action == "watched",
                "An early pause on replay undid completion.");
            RememberOfflinePosition(id, 8, false);
            CheckVideo(ResumeSeconds(videoWatch.Record(scope, "3", "12")) == 8, "Offline rewatch cannot save progress.");
            RememberOfflinePosition(id, 1, false, "paused");
            CheckVideo(OfflinePosition(id) == 0, "A rewind to the beginning must clear the saved offset.");
            RememberOfflinePosition(id, 9, false);
            loginScope = "second";
            CheckVideo(OfflinePosition(id) == 0, "Offline positions crossed sign-ins.");
            loginScope = "first";
            SaveWatchProgress("server", "3", "12", "episode", media, 0, false, false, "dismiss");
            CheckVideo(Journal("server").pending.Single().action == "dismiss", "Removal should not mark the episode unwatched.");
            CheckVideo(ResumeSeconds(ReconcileVideo("server", "3", Episode(101, 120000))) == 0, "Stale Plex response resurrected a dismissed title.");

            var server = new Server { Id = "server", Token = "fixture" };
            var basis = new Uri("https://plex.invalid");
            foreach (var extension in new[] { "mp4", "mkv", "avi", "wmv", "ts", "mov", "divx", "mxf", "webm" })
            {
                var data = new Dictionary<string, object> {
                    { "Part", new[] { new Dictionary<string, object> { { "key", "/library/parts/123/media." + extension } } } }
                };
                var version = DescribeVideoVersion(data, 0, server, basis);
                CheckVideo(version.canNative && NativeVideoSource(version.url) != null, "No VLC source for " + extension);
            }
            CheckVideo(NativeVideoSource(RegisterVideoFallback(server, basis, "/library/metadata/12", 0, false)) == null,
                "The native player should only receive original files.");
        }

        static void Main(string[] args)
        {
            VideoWatchStore.Load(Path.GetFullPath(args[0]));
            var path = Path.Combine(Path.GetFullPath(args[1]), Guid.NewGuid().ToString("N"));
            try
            {
                using (var service = new WindowsMediaService(path, delegate { })) service.CheckWatch();
                using (var restored = new WindowsMediaService(path, delegate { }))
                {
                    restored.account = "fixture";
                    restored.loginScope = "first";
                    var record = restored.videoWatch.Record(restored.VideoScope("server"), "3", "12");
                    CheckVideo(Str(record, "title") == "L’été" && ResumeSeconds(record) == 0, "SQLite state not restored on relaunch.");
                    CheckVideo(restored.HasPendingVideoProgress("server", "3", "12"), "Pending changes did not survive relaunch.");
                }
                Console.WriteLine("Video watch checks passed: " + checks + " assertions.");
                checks = 0;
                CheckListening(path).GetAwaiter().GetResult();
                Console.WriteLine("Music listening checks passed: " + checks + " assertions.");
            }
            finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
        }
    }
}
