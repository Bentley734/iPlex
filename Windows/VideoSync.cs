using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace MusicRoom
{
    internal sealed partial class WindowsMediaService
    {
        // A single ordered sender per sign-in/server prevents an old seek from overtaking a pause.
        sealed class WatchChange
        {
            public string library { get; set; }
            public string key { get; set; }
            public string action { get; set; }
            public long time { get; set; }
            public long duration { get; set; }
            public long timestamp { get; set; }
            internal bool delayed;
            internal bool Valid()
            {
                return ItemID.IsMatch(library ?? "") && ItemID.IsMatch(key ?? "") &&
                    (action == "playing" || action == "paused" || action == "stopped" ||
                     action == "watched" || action == "unwatched" || action == "dismiss") &&
                    time >= 0 && time <= 2592000000L && duration >= 0 && duration <= 2592000000L;
            }
            internal string RequestPath()
            {
                if (action == "dismiss") return "/actions/removeFromContinueWatching?ratingKey=" + key;
                if (action == "watched" || action == "unwatched")
                    return "/:/" + (action == "watched" ? "scrobble" : "unscrobble") +
                        "?identifier=com.plexapp.plugins.library&key=" + key;
                return "/:/timeline?ratingKey=" + key + "&key=%2Flibrary%2Fmetadata%2F" + key +
                    "&identifier=com.plexapp.plugins.library&state=" + (delayed ? "stopped" : action) +
                    "&time=" + time.ToString(CultureInfo.InvariantCulture) +
                    (duration > 0 ? "&duration=" + duration.ToString(CultureInfo.InvariantCulture) : "");
            }
        }

        sealed class WatchJournal
        {
            public List<WatchChange> pending { get; set; }
            public List<string> synced { get; set; }
            internal bool sending;
            internal string path;
            public WatchJournal() { pending = new List<WatchChange>(); synced = new List<string>(); }
        }

        readonly Dictionary<string, WatchJournal> watchJournals = new Dictionary<string, WatchJournal>();
        WatchJournal Journal(string server)
        {
            string scope = VideoScope(server);
            WatchJournal value;
            if (watchJournals.TryGetValue(scope, out value)) return value;
            string path = Path.Combine(root, "VideoSync-" + scope + ".json");
            value = new WatchJournal { path = path };
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length <= 1024 * 1024)
                {
                    var saved = Json().Deserialize<WatchJournal>(File.ReadAllText(path));
                    if (saved != null && saved.pending != null && saved.synced != null)
                    {
                        foreach (var change in saved.pending.Where(x => x != null && x.Valid()).Take(512))
                        {
                            change.delayed = true;
                            value.pending.Add(change);
                        }
                        value.synced.AddRange(saved.synced.Where(x => x != null && x.Length <= 41).Take(2048));
                    }
                }
            }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException || e is ArgumentException ||
                    e is InvalidOperationException || e is FormatException || e is OverflowException)) throw;
            }
            return watchJournals[scope] = value;
        }

        void SaveJournal(WatchJournal journal)
        {
            if (sessionOnly) return;
            try { Atomic(journal.path, Encoding.UTF8.GetBytes(Json().Serialize(journal))); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        bool HasPendingVideoProgress(string server, string library, string key)
        {
            return Journal(server).pending.Any(x => x.library == library && x.key == key);
        }

        bool HasSyncedVideoProgress(string server, string library, string key)
        {
            return Journal(server).synced.Contains(library + "/" + key);
        }

        void ReportVideoProgress(string server, string library, string key, double seconds, double duration,
            bool watched, bool explicitlyUnwatched, string state)
        {
            if (String.IsNullOrEmpty(server) || LoginScope().Length == 0 || disposed) return;
            var change = new WatchChange {
                delayed = selectedServer != server || !servers.ContainsKey(server) ||
                    !videoSections.Any(s => s.id == library && (s.type == "movie" || s.type == "show")),
                library = library, key = key, time = (long)Math.Round(seconds * 1000),
                duration = (long)Math.Round(duration * 1000), timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                action = watched ? "watched" : explicitlyUnwatched ? "unwatched" : state
            };
            if (!change.Valid()) return;
            var journal = Journal(server);
            journal.pending.RemoveAll(x => x.library == library && x.key == key);
            journal.pending.Add(change);
            if (journal.pending.Count > 512) journal.pending.RemoveAt(0);
            SaveJournal(journal);
            FlushVideoProgress(server);
        }

        async void FlushVideoProgress(string serverID)
        {
            Server server;
            if (disposed || account.Length == 0 || selectedServer != serverID || !servers.TryGetValue(serverID, out server)) return;
            var journal = Journal(serverID);
            if (journal.sending || journal.pending.Count == 0) return;
            journal.sending = true;
            var token = shutdown.Token;
            try
            {
                var attempted = new HashSet<WatchChange>();
                while (!disposed && selectedServer == serverID && Journal(serverID) == journal)
                {
                    var change = journal.pending.FirstOrDefault(x => !attempted.Contains(x) &&
                        videoSections.Any(s => s.id == x.library && (s.type == "movie" || s.type == "show")));
                    if (change == null) break;
                    attempted.Add(change);
                    string identity = change.library + "/" + change.key;
                    try
                    {
                        if (change.delayed || !journal.synced.Contains(identity))
                        {
                            var result = await WithServer(server, url => FetchPlex(HttpMethod.Get,
                                new Uri(url, "/library/metadata/" + change.key), server.Token, token, 4 * 1024 * 1024, 8), token);
                            if (disposed || selectedServer != serverID || Journal(serverID) != journal) break;
                            if (!journal.pending.Contains(change)) continue;
                            var metadata = Metadata(result, change.library).FirstOrDefault(row =>
                                Str(row,"ratingKey") == change.key && (Str(row,"type") == "movie" || Str(row,"type") == "episode"));
                            if (metadata == null) { change.delayed = true; continue; }
                            // A different device watched this title while the download was offline.
                            if (change.delayed && Num(metadata,"lastViewedAt") > change.timestamp)
                            {
                                journal.pending.Remove(change);
                                SaveJournal(journal);
                                ReconcileVideo(serverID, change.library, metadata);
                                continue;
                            }
                        }
                        string path = change.RequestPath();
                        HttpMethod method = change.action == "dismiss" ? HttpMethod.Put :
                            change.action == "watched" || change.action == "unwatched" ? HttpMethod.Get : HttpMethod.Post;
                        await WithServer(server, url => FetchBytes(PlexRequest(method, new Uri(url, path), server.Token),
                            1024 * 1024, token, 8), token);
                        if (disposed || Journal(serverID) != journal) break;
                        journal.pending.Remove(change);
                        journal.synced.Remove(identity);
                        journal.synced.Insert(0,identity);
                        if (journal.synced.Count > 2048) journal.synced.RemoveAt(2048);
                        SaveJournal(journal);
                    }
                    catch (Exception error)
                    {
                        if (disposed || token.IsCancellationRequested) break;
                        change.delayed = true;
                        if (error is HttpRequestException || error is OperationCanceledException) break;
                    }
                }
            }
            finally { journal.sending = false; }
        }
    }
}
