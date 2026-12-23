using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace MusicRoom
{
    internal sealed partial class WindowsMediaService
    {
        // Never persist a queue, URL, token, download path or transient media handle.
        sealed class ListeningPoint
        {
            public string collection { get; set; }
            public string kind { get; set; }
            public string context { get; set; }
            public string track { get; set; }
            public string occurrence { get; set; }
            public string title { get; set; }
            public string artist { get; set; }
            public string thumb { get; set; }
            public double seconds { get; set; }
            public double duration { get; set; }

            public bool Valid(bool offline)
            {
                Guid id;
                return collection != null && track != null && seconds >= 0 && seconds < 86400 &&
                    duration >= 0 && duration <= 86400 && (duration == 0 || seconds < duration) &&
                    (thumb == null || (thumb.Length < 180 && ArtPath.IsMatch(thumb))) &&
                    (String.IsNullOrEmpty(occurrence) || ItemID.IsMatch(occurrence)) && ItemID.IsMatch(track) &&
                    (offline ? kind == "offline" && Guid.TryParseExact(collection, "N", out id) :
                        ItemID.IsMatch(collection) && (kind == "album" || kind == "track" || kind == "playlist"));
            }
        }

        string loginScope;
        readonly Dictionary<string, List<ListeningPoint>> listening = new Dictionary<string, List<ListeningPoint>>();

        string ListeningScope(bool offline)
        {
            if (offline) return "downloads";
            if (account.Length == 0 || selectedServer.Length == 0 || selectedSection.Length == 0) return "";
            LoginScope();
            using (var sha = SHA256.Create())
            {
                var key = Encoding.UTF8.GetBytes(loginScope + "|" + selectedServer + "|" + selectedSection);
                return BitConverter.ToString(sha.ComputeHash(key)).Replace("-", "");
            }
        }

        string LoginScope()
        {
            if (account.Length == 0) return "";
            using (var sha = SHA256.Create())
            {
                if (loginScope == null)
                {
                    // The protected file changes on sign-in. A temporary login gets a private in-memory shelf.
                    loginScope = Guid.NewGuid().ToString("N");
                    try
                    {
                        if (!sessionOnly && File.Exists(TokenFile))
                            loginScope = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(TokenFile)));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                return loginScope;
            }
        }

        string ListeningPath(string scope) { return Path.Combine(root, "Listening-" + scope + ".json"); }

        List<ListeningPoint> ListeningRows(string scope)
        {
            if (scope.Length == 0) return new List<ListeningPoint>();
            List<ListeningPoint> rows;
            if (listening.TryGetValue(scope, out rows)) return rows;
            rows = new List<ListeningPoint>();
            string path = ListeningPath(scope);
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length <= 512 * 1024)
                {
                    var saved = Json().Deserialize<List<ListeningPoint>>(File.ReadAllText(path));
                    if (saved != null) rows.AddRange(saved.Where(x => x != null && x.Valid(scope == "downloads"))
                        .GroupBy(x => x.collection).Select(group => group.First()).Take(12));
                }
            }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException || e is ArgumentException ||
                    e is InvalidOperationException || e is FormatException || e is OverflowException)) throw;
            }
            return listening[scope] = rows;
        }

        object ListeningSnapshot(bool offline)
        {
            return ListeningRows(ListeningScope(offline)).Select(row => new {
                id = row.collection, row.kind, row.context, row.artist, row.title, row.seconds, row.duration,
                artwork = offline ? "" : RegisterArtwork(row.thumb)
            }).ToArray();
        }

        void SaveListening(bool offline)
        {
            string scope = ListeningScope(offline);
            if (scope.Length == 0) return;
            if (offline || !sessionOnly)
            {
                try { Atomic(ListeningPath(scope), Encoding.UTF8.GetBytes(Json().Serialize(ListeningRows(scope)))); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            Send("musicListening", new { offline, items = ListeningSnapshot(offline) });
        }

        static string ListeningText(string text) { return String.Concat((text ?? "").Take(300)); }

        void RememberListening(Dictionary<string, object> body)
        {
            MediaTrack track, next;
            lock (handles)
            {
                if (!handles.TryGetValue(Str(body, "handle"), out track)) return;
                handles.TryGetValue(Str(body, "next"), out next);
            }
            bool offline = track.collectionKind == "offline";
            string scope = ListeningScope(offline);
            if (scope.Length == 0 || track.listeningScope != scope) return;
            var rows = ListeningRows(scope);
            double seconds = 0, duration = 0;
            if (Str(body, "action") == "listeningEnded")
            {
                if (next == null || next.collection != track.collection || next.listeningScope != scope)
                {
                    if (rows.RemoveAll(x => x.collection == track.collection && x.track == track.plexID &&
                        x.occurrence == track.playlistItemID) > 0) SaveListening(offline);
                    return;
                }
                // Gapless transition. Keep the next track even when playback stops immediately.
                track = next;
            }
            else
            {
                if (!Double.TryParse(Str(body, "seconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
                    || seconds < 5) return;
                Double.TryParse(Str(body, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
            }
            if (duration <= 0) duration = track.durationSeconds ?? 0;
            var point = new ListeningPoint {
                collection = track.collection, kind = track.collectionKind, context = ListeningText(track.collectionTitle),
                title = ListeningText(track.title), artist = ListeningText(track.artist), track = track.plexID,
                occurrence = track.playlistItemID, seconds = seconds, duration = duration, thumb = track.artwork
            };
            if (!point.Valid(offline)) return;
            rows.RemoveAll(x => x.collection == point.collection);
            rows.Insert(0, point);
            if (rows.Count > 12) rows.RemoveAt(12);
            SaveListening(offline);
        }

        void ForgetListening(string key, bool offline)
        {
            var rows = ListeningRows(ListeningScope(offline));
            if (rows.RemoveAll(x => x.collection == key) > 0) SaveListening(offline);
        }

        static int ListeningIndex(List<MediaTrack> tracks, ListeningPoint point)
        {
            return tracks.FindIndex(t => t.plexID == point.track &&
                (String.IsNullOrEmpty(point.occurrence) || t.playlistItemID == point.occurrence));
        }

        async Task ResumeListening(Dictionary<string, object> body, long id)
        {
            var scope = ListeningScope(false);
            var point = ListeningRows(scope).FirstOrDefault(x => x.collection == Str(body, "album"));
            Server server;
            if (point == null || !servers.TryGetValue(selectedServer, out server))
                throw Problem("This item is no longer available in Continue Listening.");
            int generation = musicGeneration;
            var tracks = await LoadAlbumTracks(server, selectedSection, point.collection, point.kind, shutdown.Token);
            if (generation != musicGeneration || scope != ListeningScope(false)) return;
            int index = ListeningIndex(tracks, point);
            if (index < 0 || (tracks[index].durationSeconds ?? Double.MaxValue) <= point.seconds)
                throw Problem("The saved track has changed. Open the album or playlist to choose another track.");
            var item = new LibraryItem { Kind = point.kind, Title = point.context };
            Send("musicEnqueued", new { id, context = point.context,
                position = new { trackIndex = index, trackTitle = tracks[index].title, point.seconds },
                tracks = QueueEntries(tracks, point.collection, false, item) });
        }
    }
}
