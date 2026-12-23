using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using StreamApp = IStream.Windows;

namespace MusicRoom
{
    // Use the same authenticated requests, connection fallback and selected libraries as Movies and TV.
    // The iStream profile has no account token, server picker or connection cache.
    internal sealed partial class WindowsMediaService : StreamApp.ILinkedPlex
    {
        string streamMovie, streamShow, streamLibraries;
        Server streamServer;

        Server CurrentStreamServer()
        {
            Server server;
            return !disposed && account.Length != 0 && servers.TryGetValue(selectedServer, out server) ? server : null;
        }

        internal string StreamServerName
        {
            get { var server = CurrentStreamServer(); return server == null ? "" : server.Name; }
        }

        internal bool SetStreamLibraries(string movie, string show)
        {
            var server = CurrentStreamServer();
            var ids = String.Join(",", videoSections.Select(section => section.type + "/" + section.id));
            bool changed = server != streamServer || ids != streamLibraries || movie != streamMovie || show != streamShow;
            streamServer = server;
            streamLibraries = ids;
            streamMovie = movie;
            streamShow = show;
            return changed;
        }

        string[] StreamSections(string type)
        {
            string kind = type == "movie" ? "movie" : "show";
            string preferred = type == "movie" ? streamMovie : streamShow;
            return videoSections.Where(section => section.type == kind && ItemID.IsMatch(section.id))
                .OrderByDescending(section => section.id == preferred).Select(section => section.id).ToArray();
        }

        async Task<IDictionary<string, object>> StreamContainer(Server server, string path, CancellationToken token)
        {
            if (server != CurrentStreamServer() || !path.StartsWith("/library/", StringComparison.Ordinal))
                throw new IOException("The selected Plex server changed.");
            var response = await WithServer(server, root => FetchPlex(HttpMethod.Get, new Uri(root, path),
                server.Token, token, 8 * 1024 * 1024, 8), token);
            if (server != CurrentStreamServer()) throw new IOException("The selected Plex server changed.");
            return Map(Get(Map(response), "MediaContainer"));
        }

        public Task<StreamApp.Title[]> Browse(string type, string query, int offset, CancellationToken ct)
        {
            var server = CurrentStreamServer();
            if (server == null) throw new IOException("Connect a Plex server in iPlex Settings.");
            string section = StreamSections(type).FirstOrDefault();
            if (section == null) throw new IOException("No matching library on this Plex server.");
            return StreamApp.PlexClient.LinkedBrowse(type, query, offset, server.Id, section,
                (path, token) => StreamContainer(server, path, token), ct);
        }

        public Task<StreamApp.Title> Details(StreamApp.Title title, CancellationToken ct)
        {
            var server = CurrentStreamServer();
            if (server == null || server.Id != title.PlexServer) throw new IOException("Select this title’s Plex server in iPlex Settings.");
            return StreamApp.PlexClient.LinkedDetails(title, (path, token) => StreamContainer(server, path, token), ct);
        }

        public async Task<byte[]> Poster(StreamApp.Title title, CancellationToken ct)
        {
            var server = CurrentStreamServer();
            if (server == null || server.Id != title.PlexServer || !ArtPath.IsMatch(title.Poster ?? "")) return null;
            var image = await FetchArtwork(server, title.Poster, ct);
            return server == CurrentStreamServer() ? image : null;
        }

        internal bool CurrentPlexPart(Uri url)
        {
            var server = CurrentStreamServer();
            return server != null && url != null && url.Scheme == Uri.UriSchemeHttps && PartPath(url.AbsolutePath) &&
                server.Bases.Any(root => root.Authority == url.Authority) &&
                url.Query == "?X-Plex-Token=" + Uri.EscapeDataString(server.Token);
        }

        // Only a verified Plex part may update Plex history. Public streams keep local bookmarks.
        internal Action<string, double> StartStreamWatch(StreamApp.PlaybackSource source, ref double resume)
        {
            if (!source.IsPlex || source.PlexMetadata == null || !CurrentPlexPart(source.Url)) return null;
            string section = source.PlexLibraryId;
            var metadata = new Dictionary<string, object>(source.PlexMetadata);
            string type = Str(metadata, "type"), key = Str(metadata, "ratingKey");
            if ((type != "movie" && type != "episode") || !ItemID.IsMatch(key) ||
                !videoSections.Any(s => s.id == section && s.type == (type == "movie" ? "movie" : "show"))) return null;
            string id = selectedServer, scope = VideoScope(id);
            var row = ReconcileVideo(id, section, metadata);
            double saved = ResumeSeconds(row);
            if (saved >= 5 || Object.Equals(Get(row, "watched"), true)) resume = saved;
            return (result, seconds) => {
                bool ended = result == "ended";
                if (result == "failed" || (!ended && seconds < 5) || seconds > 2592000 || disposed ||
                    id != selectedServer || scope != VideoScope(id) || !CurrentPlexPart(source.Url)) return;
                string state = result == "progress" ? "playing" : result == "paused" ? "paused" : "stopped";
                SaveWatchProgress(id, section, key, type, row, seconds, ended, false, state);
            };
        }

        public async Task<StreamApp.PlaybackSource[]> LinkedPlexStreams(StreamApp.Title title, StreamApp.Episode episode, CancellationToken token)
        {
            var server = CurrentStreamServer();
            if (server == null || (title.PlexServer != null && title.PlexServer != server.Id))
                return Array.Empty<StreamApp.PlaybackSource>();
            var sections = StreamSections(title.Type);
            if (sections.Length == 0) return Array.Empty<StreamApp.PlaybackSource>();
            try
            {
                var items = await StreamApp.PlexClient.LinkedStreams(title, episode, server.Id, sections,
                    (path, ct) => StreamContainer(server, path, ct),
                    path => {
                        if (server != CurrentStreamServer() || server.Working == null || !PartPath(path)) return null;
                        var address = new Uri(server.Working, path + "?X-Plex-Token=" + Uri.EscapeDataString(server.Token));
                        return CurrentPlexPart(address) ? address : null;
                    }, token);
                token.ThrowIfCancellationRequested();
                if (server == CurrentStreamServer()) return items;
            }
            catch (IOException) { }
            catch (InvalidDataException) { }
            return Array.Empty<StreamApp.PlaybackSource>();
        }
    }
}
