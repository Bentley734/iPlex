// Part of run-video-checks.ps1. Simulate a reordered playlist and an offline album
// across a process restart, without connecting to Plex or starting playback.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace MusicRoom
{
    internal sealed partial class WindowsMediaService
    {
        sealed class FreshPlaylist : HttpMessageHandler
        {
            internal int Requests;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                CheckVideo(request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/playlists/42/items",
                    "Resume must request the current playlist.");
                Requests++;
                var tracks = new[] { "903", "904", "901" }.Select(occurrence => new {
                    type = "track", title = "Fresh " + occurrence, ratingKey = occurrence == "904" ? "51" : "50",
                    playlistItemID = occurrence, duration = 180000,
                    Media = new[] { new { Part = new[] { new { key = "/library/parts/" + occurrence + "/fresh.mp3" } } } }
                }).ToArray();
                var body = Json().Serialize(new { MediaContainer = new { Metadata = tracks } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
            }
        }

        static string TrackHandle(object entry)
        {
            return new Uri(Str(Map(Json().DeserializeObject(Json().Serialize(entry))), "url")).Segments.Last();
        }

        static void ListeningLogin(WindowsMediaService service)
        {
            service.account = "fixture";
            service.loginScope = "first";
            service.selectedServer = "music";
            service.selectedSection = "4";
        }

        static async Task CheckListening(string root)
        {
            var events = new Dictionary<string, Dictionary<string, object>>();
            Action<string, object> capture = (name, value) => events[name] = Map(Json().DeserializeObject(Json().Serialize(value)));
            var download = Guid.NewGuid().ToString("N");
            var playOffline = new Dictionary<string, object> { { "media", download } };
            string original, second;
            using (var service = new WindowsMediaService(root, capture))
            {
                ListeningLogin(service);
                var tracks = new List<MediaTrack> {
                    new MediaTrack { title = "First", plexID = "50", playlistItemID = "901", durationSeconds = 180 },
                    new MediaTrack { title = "Second", plexID = "50", playlistItemID = "903", durationSeconds = 180,
                        token = "secret-for-test", remote = new Uri("https://fake.invalid/private.mp3") }
                };
                var queue = service.QueueEntries(tracks, "42", true, new LibraryItem { Title = "Mix", Kind = "playlist" });
                original = TrackHandle(queue[0]);
                second = TrackHandle(queue[1]);
                var scope = service.ListeningScope(false);
                service.RememberListening(new Dictionary<string, object> {
                    { "action", "listeningEnded" }, { "handle", original }, { "next", second }
                });
                var point = service.ListeningRows(scope).Single();
                CheckVideo(point.occurrence == "903" && point.seconds == 0, "A gapless transition lost the next occurrence.");
                service.RememberListening(new Dictionary<string, object> { { "handle", second }, { "seconds", 61.75 } });
                service.RememberListening(new Dictionary<string, object> { { "handle", original }, { "action", "listeningEnded" } });
                point = service.ListeningRows(scope).Single();
                CheckVideo(point.seconds == 61.75 && point.occurrence == "903", "Stale finish removed another playlist occurrence.");
                var raw = File.ReadAllText(service.ListeningPath(scope));
                CheckVideo(!raw.Contains(second) && !raw.Contains("secret-for-test") && !raw.Contains("fake.invalid"),
                    "Persistent progress contains an ephemeral handle or credential.");
                service.selectedSection = "5";
                service.RememberListening(new Dictionary<string, object> { { "handle", second }, { "seconds", 99 } });
                CheckVideo(!service.ListeningRows(service.ListeningScope(false)).Any(), "Old handle crossed library boundaries.");
                service.selectedSection = "4";
                service.selectedServer = "different";
                CheckVideo(!service.ListeningRows(service.ListeningScope(false)).Any(), "Another server inherited progress.");
                ListeningLogin(service);
                service.loginScope = "second";
                CheckVideo(!service.ListeningRows(service.ListeningScope(false)).Any(), "Another login inherited music progress.");
                ListeningLogin(service);

                var folder = Path.Combine(service.OfflineRoot, download);
                Directory.CreateDirectory(folder);
                var files = new[] { "1.mp3", "2.mp3" }.Select(name => new { name, title = "Track " + name, durationSeconds = 200 }).ToArray();
                foreach (var file in files) File.WriteAllBytes(Path.Combine(folder, file.name), new byte[1]);
                File.WriteAllText(Path.Combine(folder, "media.json"), Json().Serialize(new { id = download, title = "Album", kind = "music", files }));
                await service.HandleOffline("offlinePlay", playOffline);
                string local = TrackHandle(Rows(events["offlineQueue"]["tracks"]).Last());
                service.RememberListening(new Dictionary<string, object> { { "handle", local }, { "seconds", 27 } });
                CheckVideo(service.ListeningRows("downloads").Single().track == "2", "Downloaded track position missing.");
            }

            using (var restored = new WindowsMediaService(root, capture))
            {
                ListeningLogin(restored);
                var handler = new FreshPlaylist();
                restored.http.Dispose();
                typeof(WindowsMediaService).GetField("http", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(restored, new HttpClient(handler));
                restored.servers.Add("music", new Server { Id = "music", Token = "fixture",
                    Bases = new List<Uri> { new Uri("https://fake.invalid/") } });
                await restored.ResumeListening(new Dictionary<string, object> { { "album", "42" } }, 61);
                var result = events["musicEnqueued"];
                var position = Map(result["position"]);
                var entries = Rows(result["tracks"]).ToArray();
                var handle = TrackHandle(entries[0]);
                CheckVideo(handler.Requests == 1 && entries.Length == 3 && handle != original && handle != second,
                    "Resume did not rebuild the current queue.");
                CheckVideo(Num(position, "trackIndex") == 0 && Str(position, "trackTitle") == "Fresh 903" &&
                    Convert.ToDouble(position["seconds"]) == 61.75, "Wrong duplicate selected after playlist reorder.");
                restored.RememberListening(new Dictionary<string, object> { { "action", "listeningEnded" }, { "handle", handle } });
                CheckVideo(restored.ListeningRows(restored.ListeningScope(false)).Count == 0, "Finished playlist retained a position.");
                restored.RememberListening(new Dictionary<string, object> { { "handle", handle }, { "seconds", 10 } });
                restored.ForgetListening("42", false);
                CheckVideo(restored.ListeningRows(restored.ListeningScope(false)).Count == 0, "Playlist removal failed.");

                playOffline["source"] = "continue";
                await restored.HandleOffline("offlinePlay", playOffline);
                position = Map(events["offlineQueue"]["position"]);
                CheckVideo(Num(position, "trackIndex") == 1 && Num(position, "seconds") == 27, "Offline resume did not select track two.");
                await restored.HandleOffline("offlineRemove", playOffline);
                CheckVideo(restored.ListeningRows("downloads").Count == 0, "Removed download left progress behind.");
            }
            using (var final = new WindowsMediaService(root, capture))
            {
                ListeningLogin(final);
                CheckVideo(!final.ListeningRows(final.ListeningScope(false)).Any() && !final.ListeningRows("downloads").Any(),
                    "Removed music returned on relaunch.");
            }
        }
    }
}
