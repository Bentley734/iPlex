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
            internal string library = "3";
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
                calls.Add(request.Method.Method + " " + target);
                if (gate != null)
                {
                    var held = gate;
                    gate = null;
                    return held.Task;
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

        static string Timeline(string state, int milliseconds)
        {
            return "POST /:/timeline?ratingKey=12&key=/library/metadata/12&identifier=com.plexapp.plugins.library" +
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
                Console.WriteLine("Video sync checks passed: " + assertions + " assertions.");
            }
            finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
        }
    }
}
