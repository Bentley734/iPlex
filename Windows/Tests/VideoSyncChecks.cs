// Run with run-video-sync-checks.ps1. Only the mock handler and a fresh SQLite profile are used.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace MusicRoom
{
    internal sealed partial class WindowsMediaService
    {
        const string FixtureAccount = "fixture-account-credential", FixtureToken = "fixture-server-credential";
        const string ReadEpisode = "GET /library/metadata/12", ReadSections = "GET /library/sections";
        static int assertions;
        static void CheckSync(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
            assertions++;
        }

        sealed class MockPlex : HttpMessageHandler
        {
            internal readonly List<string> calls = new List<string>();
            internal TaskCompletionSource<HttpResponseMessage> gate;
            internal HttpStatusCode writeStatus = HttpStatusCode.OK;
            internal long viewed = 1;
            internal string library = "3", gatePath;
            internal Dictionary<string, object[]> catalog;
            bool credentialsValid = true;

            internal static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK)
            {
                return new HttpResponseMessage(status) {
                    Content = new StringContent(body == null ? "" : Json().Serialize(body))
                };
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var uri = request.RequestUri;
                var target = Uri.UnescapeDataString(uri.PathAndQuery);
                IEnumerable<string> values;
                // Assert outside the handler because the sender catches transport errors for retry.
                credentialsValid &= uri.GetLeftPart(UriPartial.Authority) == "https://fixture.invalid" &&
                    request.Headers.TryGetValues("X-Plex-Token", out values) && values.SequenceEqual(new[] { FixtureToken }) &&
                    !target.Contains(FixtureToken) && !target.Contains(FixtureAccount) &&
                    !request.Headers.ToString().Contains(FixtureAccount) &&
                    target.IndexOf("X-Plex-Token", StringComparison.OrdinalIgnoreCase) < 0 && request.Content == null;
                bool libraryRequest = catalog != null && uri.AbsolutePath.StartsWith("/library/", StringComparison.Ordinal);
                string route = libraryRequest ? uri.AbsolutePath : target;
                if (libraryRequest && route.EndsWith("/all", StringComparison.Ordinal))
                    route += "?title=" + System.Web.HttpUtility.ParseQueryString(uri.Query)["title"];
                calls.Add(request.Method.Method + " " + route);
                if (gate != null && (gatePath == null || gatePath == uri.AbsolutePath))
                {
                    var held = gate;
                    gate = null;
                    return held.Task;
                }
                if (libraryRequest)
                {
                    object[] rows;
                    return Task.FromResult(catalog.TryGetValue(uri.AbsolutePath, out rows)
                        ? Reply(new { MediaContainer = new { Metadata = rows } })
                        : Reply(null, HttpStatusCode.NotFound));
                }
                if (target == "/library/sections")
                    return Task.FromResult(Reply(new { MediaContainer = new {
                        Directory = new[] { new { key = "3", type = "show", title = "TV" } } } }));
                if (target == "/library/metadata/12")
                    return Task.FromResult(Episode());
                return Task.FromResult(Reply(null, writeStatus));
            }

            internal HttpResponseMessage Episode()
            {
                return Reply(new { MediaContainer = new {
                    librarySectionID = library, Metadata = new[] { new { ratingKey = "12", type = "episode",
                        duration = 1800500, viewOffset = 42125, lastViewedAt = viewed } } } });
            }

            internal void Verify(params string[] expected)
            {
                CheckSync(credentialsValid, "Expected server authentication only in X-Plex-Token.");
                CheckSync(calls.SequenceEqual(expected), "Expected [" + String.Join(", ", expected) +
                    "], received [" + String.Join(", ", calls) + "].");
                calls.Clear();
            }
        }

        readonly MockPlex mock;
        WindowsMediaService(string path, MockPlex handler, string scope) : this(path, delegate { })
        {
            http.Dispose();
            mock = handler;
            http = new HttpClient(mock);
            account = FixtureAccount;
            loginScope = scope;
            clientID = "test-client";
            plexPrefs = new Dictionary<string, string>();
            selectedServer = "server";
            servers[selectedServer] = new Server { Id = selectedServer, Token = FixtureToken,
                Bases = new List<Uri> { new Uri("https://fixture.invalid") } };
            videoSections.Add(new Section { id = "3", type = "show" });
        }

        static string Timeline(string state, int milliseconds, string key = "12")
        {
            return "POST /:/timeline?ratingKey=" + key + "&key=/library/metadata/" + key + "&identifier=com.plexapp.plugins.library" +
                "&state=" + state + "&time=" + milliseconds + "&duration=1800500";
        }

        void UpdateEpisode(string action, double seconds = 0)
        {
            var request = new Dictionary<string, object> {
                { "server", "server" }, { "library", "3" }, { "kind", "show" }, { "type", "episode" },
                { "item", "12" }, { "seconds", seconds }, { "duration", 1800.5 }, { "state", action },
                { "watched", action == "watched" }, { "explicitlyUnwatched", action == "unwatched" },
                { "dismiss", action == "dismiss" }
            };
            VideoAction(request, action == "dismiss" ? "videoWatchClear" : "videoWatchUpdate", 0).GetAwaiter().GetResult();
        }

        void WaitForSender(WatchJournal journal = null)
        {
            if (journal == null) journal = Journal("server");
            CheckSync(SpinWait.SpinUntil(() => !Volatile.Read(ref journal.sending), 5000), "Sender failed to finish.");
        }

        void CheckActions()
        {
            UpdateEpisode("playing", 31.125);
            WaitForSender();
            mock.Verify(ReadEpisode, Timeline("playing", 31125));
            UpdateEpisode("paused", 62.75);
            UpdateEpisode("stopped", 63);
            UpdateEpisode("watched");
            CheckSync(videoWatch.WatchedIds(VideoScope("server"), "3").Contains("12"), "Missing local completion.");
            UpdateEpisode("unwatched");
            CheckSync(!videoWatch.WatchedIds(VideoScope("server"), "3").Contains("12"), "Missing local reset.");
            UpdateEpisode("dismiss");
            WaitForSender();
            mock.Verify(Timeline("paused", 62750), Timeline("stopped", 63000),
                "GET /:/scrobble?identifier=com.plexapp.plugins.library&key=12",
                "GET /:/unscrobble?identifier=com.plexapp.plugins.library&key=12",
                "PUT /actions/removeFromContinueWatching?ratingKey=12");

            // Hold an actual write open. Neither the seek nor the pause may overtake it.
            var first = mock.gate = new TaskCompletionSource<HttpResponseMessage>();
            UpdateEpisode("playing", 81);
            UpdateEpisode("playing", 123);
            UpdateEpisode("paused", 125.5);
            mock.Verify(Timeline("playing", 81000));
            first.SetResult(MockPlex.Reply(null));
            WaitForSender();
            mock.Verify(Timeline("paused", 125500));
            CheckSync(!HasPendingVideoProgress("server", "3", "12") && HasSyncedVideoProgress("server", "3", "12"),
                "Successful writes must drain the journal.");

            mock.writeStatus = HttpStatusCode.ServiceUnavailable;
            UpdateEpisode("playing", 144.75);
            WaitForSender();
            mock.Verify(Timeline("playing", 144750));
            var change = Journal("server").pending.Single();
            CheckSync(change.delayed && change.time == 144750, "The failed timeline was lost.");
            string saved = File.ReadAllText(Journal("server").path);
            CheckSync(!saved.Contains(FixtureToken) && !saved.Contains(FixtureAccount), "Credentials leaked into the journal.");
        }

        void Reconnect()
        {
            LoadSections(CancellationToken.None).GetAwaiter().GetResult();
            WaitForSender();
        }

        void CheckReconnect()
        {
            var change = Journal("server").pending.Single();
            CheckSync(change.delayed && change.action == "playing" && change.time == 144750 &&
                change.duration == 1800500 && change.timestamp > 0 && HasSyncedVideoProgress("server", "3", "12"),
                "Failed to restore the pending and confirmed progress.");
            CheckSync(!HasPendingVideoProgress("other", "3", "12") && !HasPendingVideoProgress("server", "4", "12"),
                "The journal crossed servers or libraries.");

            mock.library = "4";
            Reconnect();
            mock.Verify(ReadSections, ReadEpisode);
            CheckSync(HasPendingVideoProgress("server", "3", "12"), "Mismatched metadata acknowledged an unsent change.");
            mock.library = "3";
            Reconnect();
            mock.Verify(ReadSections, ReadEpisode, Timeline("stopped", 144750));
            CheckSync(!HasPendingVideoProgress("server", "3", "12"), "Replay was not acknowledged.");

            // Offline playback before discovery finishes must yield to a newer server rewind.
            videoSections.Clear();
            SaveWatchProgress("server", "3", "12", "episode", new Dictionary<string, object> {
                { "duration", 1800.5 } }, 270, false, false, "paused");
            mock.Verify();
            mock.viewed = Journal("server").pending.Single().timestamp + 120;
            Reconnect();
            mock.Verify(ReadSections, ReadEpisode);
            var record = videoWatch.Record(VideoScope("server"), "3", "12");
            CheckSync(!HasPendingVideoProgress("server", "3", "12") && ResumeSeconds(record) == 42.125 &&
                Num(record, "updatedAt") == mock.viewed, "Newer Plex progress did not win the conflict.");
        }

        void CheckSignInChange()
        {
            sessionOnly = true;
            var journal = Journal("server");
            var read = mock.gate = new TaskCompletionSource<HttpResponseMessage>();
            UpdateEpisode("playing", 99);
            mock.Verify(ReadEpisode);
            CheckSync(journal.sending && journal.pending.Count == 1 && !File.Exists(journal.path),
                "A session-only update must stay in memory while awaiting metadata.");

            // The next user chose the same server before the original metadata request finished.
            account = "next-account";
            loginScope = "next";
            servers["server"].Token = "next-token";
            read.SetResult(mock.Episode());
            WaitForSender(journal);
            FlushVideoProgress("server");
            WaitForSender();
            mock.Verify();
            CheckSync(!HasPendingVideoProgress("server", "3", "12") && !HasSyncedVideoProgress("server", "3", "12"),
                "An in-flight change crossed sign-ins.");
        }

        async Task CheckLinkedPlex()
        {
            const string film = "Day & Night";
            var token = CancellationToken.None;
            var movie = new IStream.Windows.Title { Id = "tt0000021", Imdb = "tt0000021", Type = "movie", Name = film, Year = "2019" };
            var anime = new IStream.Windows.Title { Id = "50", Type = "series", Anime = true, Name = "Seasons", Year = "2021" };
            var episode = new IStream.Windows.Episode { Season = 1, Number = 2, Id = "anime:50:2" };
            videoSections.Add(new Section { id = "4", type = "movie", name = "Archive" });
            videoSections.Add(new Section { id = "5", type = "movie", name = "Movies" });

            const string moviePart = "/library/parts/210/original.mp4", episodePart = "/library/parts/310/original.mp4";
            var movieRows = new object[] { new { ratingKey = "21", librarySectionID = "5", type = "movie", title = film,
                duration = 1800500, viewOffset = 61500, lastViewedAt = 100, Media = new[] {
                LinkedMedia("https://other.invalid/unrelated.mp4"), LinkedMedia(moviePart + "?other=1"), LinkedMedia(moviePart)
            } } };
            mock.catalog = new Dictionary<string, object[]> {
                { "/library/sections/4/all", new object[0] },
                { "/library/sections/5/all", new object[] { new { ratingKey = "21", librarySectionID = "5",
                    type = "movie", title = film, year = 2019, Guid = new[] { new { id = "imdb://tt0000021" } } } } },
                { "/library/metadata/21", movieRows },
                { "/library/sections/3/all", new object[] { new { ratingKey = "30", librarySectionID = "3",
                    type = "show", title = anime.Name, year = 2021 } } },
                { "/library/metadata/30/allLeaves", new object[] { new { ratingKey = "31", librarySectionID = "3",
                    type = "episode", grandparentRatingKey = "30", parentIndex = 1, index = 2 } } },
                { "/library/metadata/31", new object[] { new { ratingKey = "31", librarySectionID = "3",
                    type = "episode", Media = new[] { LinkedMedia(episodePart) } } } }
            };
            account = "";
            CheckSync((await LinkedPlexStreams(movie, null, token)).Length == 0, "Signed-out lookup returned a stream.");
            mock.Verify();
            account = FixtureAccount;
            var movieCalls = new[] { "GET /library/sections/4/all?title=" + film,
                "GET /library/sections/5/all?title=" + film, "GET /library/metadata/21" };
            var films = await LinkedPlexStreams(movie, null, token);
            mock.Verify(movieCalls);
            CheckSync(films.Length == 1, "Only the valid part from the second movie library should be playable.");
            CheckLinkedPart(films[0], moviePart);
            CheckLinkedProgress(films[0]);

            var episodes = await LinkedPlexStreams(anime, episode, token);
            mock.Verify("GET /library/sections/3/all?title=Seasons", "GET /library/metadata/30/allLeaves",
                "GET /library/metadata/31");
            CheckSync(episodes.Length == 1, "Expected the selected anime episode from the TV library.");
            CheckLinkedPart(episodes[0], episodePart);

            SetStreamLibraries("5", "3");
            var selected = await Browse("movie", film, 0, token);
            mock.Verify("GET /library/sections/5/all?title=" + film);
            CheckSync(selected.Length == 1 && selected[0].Id == "21" && selected[0].PlexServer == "server" &&
                selected[0].PlexSection == "5", "Browse ignored the selected second movie library.");

            // Complete the last metadata request after the user has changed Plex servers.
            mock.gatePath = "/library/metadata/21";
            var held = mock.gate = new TaskCompletionSource<HttpResponseMessage>();
            var pending = LinkedPlexStreams(selected[0], null, token);
            CheckSync(SpinWait.SpinUntil(() => Volatile.Read(ref mock.gate) == null || pending.IsCompleted, 5000) &&
                !pending.IsCompleted, "The final metadata request was not held.");
            selectedServer = "another";
            held.SetResult(MockPlex.Reply(new { MediaContainer = new { Metadata = movieRows } }));
            CheckSync((await pending).Length == 0, "A late response exposed a part from the previous server.");
            CheckSync(!CurrentPlexPart(films[0].Url), "Previous server media remained playable after a server change.");
            mock.Verify("GET /library/metadata/21");
        }

        void CheckLinkedProgress(IStream.Windows.PlaybackSource source)
        {
            double resume = 7;
            var unrelated = new IStream.Windows.PlaybackSource { IsPlex = true,
                Url = new Uri("https://other.invalid" + source.Url.PathAndQuery),
                PlexLibraryId = source.PlexLibraryId, PlexMetadata = source.PlexMetadata };
            CheckSync(StartStreamWatch(unrelated, ref resume) == null && resume == 7,
                "An unrelated host could update Plex history.");
            var record = StartStreamWatch(source, ref resume);
            CheckSync(record != null && resume == 61.5, "Plex resume time did not reach the iStream player.");
            record("progress", 81);
            record("paused", 88.125);
            WaitForSender();
            mock.Verify("GET /library/metadata/21", Timeline("playing", 81000, "21"), Timeline("paused", 88125, "21"));
            var scope = VideoScope("server");
            CheckSync(ResumeSeconds(videoWatch.Record(scope, "5", "21")) == 88.125 &&
                videoWatch.Record(scope, "4", "21") == null, "iStream progress went to the wrong Plex library.");
            record("ended", 1800.5);
            WaitForSender();
            mock.Verify("GET /:/scrobble?identifier=com.plexapp.plugins.library&key=21");
            CheckSync(videoWatch.WatchedIds(scope, "5").Contains("21"), "iStream completion is missing from Movies.");
        }

        static object LinkedMedia(string path)
        {
            return new { container = "mp4", videoResolution = "1080", Part = new[] { new {
                key = path, Stream = new[] { new { streamType = 2, languageCode = "eng" } } } } };
        }

        static void CheckLinkedPart(IStream.Windows.PlaybackSource part, string path)
        {
            CheckSync(part.IsPlex && part.Name == "Plex" && part.Detail == "1080p" && part.FileExtension == ".mp4" &&
                part.Languages.SequenceEqual(new[] { "en" }), "Linked Plex source metadata was lost.");
            CheckSync(part.Url.GetLeftPart(UriPartial.Path) == "https://fixture.invalid" + path &&
                System.Web.HttpUtility.ParseQueryString(part.Url.Query)["X-Plex-Token"] == FixtureToken &&
                !part.Url.AbsoluteUri.Contains(FixtureAccount), "The part did not use the selected server and token.");
        }

        static void Main(string[] args)
        {
            VideoWatchStore.Load(Path.GetFullPath(args[0]));
            string path = Path.Combine(Path.GetFullPath(args[1]), Guid.NewGuid().ToString("N"));
            try
            {
                using (var first = new WindowsMediaService(path, new MockPlex(), "original")) first.CheckActions();
                using (var other = new WindowsMediaService(path, new MockPlex(), "different"))
                {
                    other.Reconnect();
                    other.mock.Verify(ReadSections);
                    CheckSync(!other.HasPendingVideoProgress("server", "3", "12") &&
                        !other.HasSyncedVideoProgress("server", "3", "12") &&
                        other.videoWatch.Record(other.VideoScope("server"), "3", "12") == null,
                        "A different sign-in inherited progress.");
                }
                using (var restored = new WindowsMediaService(path, new MockPlex(), "original")) restored.CheckReconnect();
                using (var session = new WindowsMediaService(path, new MockPlex(), "temporary")) session.CheckSignInChange();
                using (var linked = new WindowsMediaService(path, new MockPlex(), "linked"))
                    linked.CheckLinkedPlex().GetAwaiter().GetResult();
                Console.WriteLine("Video sync checks passed: " + assertions + " assertions.");
            }
            finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
        }
    }
}
