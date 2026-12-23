using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace IStream.Windows
{
    internal sealed class StreamSources
    {
        internal static readonly string[] Names = { "7Movies", "Rive", "NOVA", "Cineruv", "Cinejoy", "Vumeto",
            "Flicx", "Q62", "Cno Beta", "Moonflix" };
        readonly Network network;
        internal StreamSources(Network network) { this.network = network; }

        internal IEnumerable<Task<PlaybackSource[]>> Requests(Title title, Episode episode, Preferences options, CancellationToken ct)
        {
            if (title.Type == "series" && episode == null) yield break;
            var allowed = new Func<string, bool>(name => !options.DisabledSources.Contains(name));
            var id = Regex.IsMatch(title.Tmdb ?? "", @"^[1-9][0-9]*$") ? title.Tmdb : null;
            var imdb = new[] { title.Imdb, title.Id }.FirstOrDefault(value => Regex.IsMatch(value ?? "", @"^tt[0-9]{7,12}$"));
            if (id != null)
            {
                if (allowed("7Movies")) yield return Optional(() => SevenMovies(id, episode, ct), ct);
                if (allowed("Rive"))
                    foreach (string lane in new[] { "citadel", "primevids", "riven", "rift" })
                        yield return Optional(() => Rive(id, episode, lane, ct), ct);
                if (allowed("NOVA")) yield return Optional(() => JsonFeed(id, episode, true, true, false, ct), ct);
                if (allowed("Cineruv") || allowed("Cinejoy"))
                    yield return Optional(() => JsonFeed(id, episode, false, allowed("Cineruv"), allowed("Cinejoy"), ct), ct);
                if (allowed("Vumeto")) yield return Optional(() => Vumeto(id, episode, ct), ct);
                if (allowed("Q62")) yield return Optional(() => Q62(title.Name, id, episode, ct), ct);
                if (allowed("Cno Beta")) yield return Optional(() => Cno(id, episode, ct), ct);
                if (allowed("Moonflix"))
                    foreach (bool backup in new[] { false, true })
                        yield return Optional(() => Moonflix(id, episode, backup, ct), ct);
            }
            if (imdb != null && allowed("Flicx")) yield return Optional(() => Flicx(imdb, episode, ct), ct);
            var identifier = episode == null ? imdb : imdb == null ? null : imdb + ":" + episode.Season + ":" + episode.Number;
            if (identifier != null)
                foreach (var manifest in options.Addons)
                    yield return Optional(() => Addon(manifest, title.Type, identifier, ct), ct);
        }

        internal static async Task<PlaybackSource[]> Optional(Func<Task<PlaybackSource[]>> request, CancellationToken ct)
        {
            try { return await request(); }
            catch (Exception error)
            {
                if (ct.IsCancellationRequested || !(error is System.Net.Http.HttpRequestException ||
                    error is OperationCanceledException || error is ArgumentException ||
                    error is System.IO.IOException || error is System.IO.InvalidDataException || error is InvalidOperationException)) throw;
                return Array.Empty<PlaybackSource>();
            }
        }

        internal static Uri AddonManifest(string input)
        {
            var address = Network.WebUri(input.Trim().Replace("stremio://", "https://"));
            if (address == null || address.Scheme != "https" || address.Query.Length != 0 ||
                address.Fragment.Length != 0 || !address.AbsolutePath.EndsWith("/manifest.json", StringComparison.Ordinal))
                throw new ArgumentException("Enter an HTTPS or stremio:// URL ending in manifest.json.");
            return address;
        }

        internal async Task<Uri> ValidateAddon(string input, CancellationToken ct)
        {
            var manifest = AddonManifest(input);
            var info = await network.Document(manifest.AbsoluteUri, ct);
            object resources;
            if (!info.TryGetValue("resources", out resources) || !(resources is System.Collections.IList))
                throw new ArgumentException("This add-on does not describe a stream resource.");
            var entries = ((System.Collections.IList)resources).Cast<object>();
            if (!entries.Any(entry => (entry as string) == "stream" ||
                (entry is IDictionary<string, object> && Network.Text((IDictionary<string, object>)entry, "name") == "stream")))
                throw new ArgumentException("This add-on does not provide streams.");
            return manifest;
        }

        async Task<PlaybackSource[]> Addon(string address, string type, string identifier, CancellationToken ct)
        {
            var manifest = AddonManifest(address);
            var root = new Uri(manifest, ".");
            var info = await network.Document(manifest.AbsoluteUri, ct);
            var streamPath = "stream/" + type + "/" + Network.Escape(identifier) + ".json";
            var result = await network.Document(new Uri(root, streamPath).AbsoluteUri, ct);
            return Network.Rows(result, "streams").Where(row => !Network.Object(row, "behaviorHints").ContainsKey("proxyHeaders"))
                .Select(row => Source(Network.WebUri(Network.Text(row, "url")), First(Network.Text(info, "name"), manifest.Host),
                    First(Network.Text(row, "description"), Network.Text(row, "title"), Network.Text(row, "name"), "Direct stream"), row))
                .Where(source => source != null).ToArray();
        }

        static string EpisodeQuery(Episode episode, string season = "season", string number = "episode")
        {
            return episode == null ? "" : "&" + season + "=" + episode.Season + "&" + number + "=" + episode.Number;
        }

        static string TitlePath(string id, Episode episode)
        {
            return episode == null ? "movie/" + id : "tv/" + id + "/" + episode.Season + "/" + episode.Number;
        }

        static string First(params string[] choices) { return choices.FirstOrDefault(value => !String.IsNullOrWhiteSpace(value)) ?? ""; }

        static PlaybackSource Source(Uri uri, string name, string detail, IDictionary<string, object> row, string referer = null)
        {
            if (uri == null) return null;
            return new PlaybackSource { Url = uri, Name = name, Detail = detail, Referer = referer,
                Languages = AudioPreferences.Tags(row, Network.Text(row, "name"), Network.Text(row, "label"), detail) };
        }

        async Task<PlaybackSource[]> SevenMovies(string id, Episode episode, CancellationToken ct)
        {
            const string site = "https://7movies.ws";
            const string embed = "https://embed.vidrift.net";
            string kind = episode == null ? "movie" : "tv";
            var grant = await network.Document(site + "/api/playback-token", ct,
                new Dictionary<string, string> { { "Origin", site }, { "Referer", site + "/" + kind + "/" + id + "/watch" } },
                post: true, body: new { tmdbId = Int32.Parse(id), type = kind, season = episode == null ? 0 : episode.Season, episode = episode == null ? 0 : episode.Number });
            string token = Network.Text(grant, "token");
            if (token.Length == 0) return Array.Empty<PlaybackSource>();
            var results = await Task.WhenAll(new[] { "titan", "atlas" }.Select(lane => Optional(async () =>
            {
                var result = await network.Document(embed + "/api/source/" + TitlePath(id, episode) +
                    "?token=" + Network.Escape(token) + "&provider=" + lane + "&parent=7movies.ws&nofallback=1",
                    ct, new Dictionary<string, string> { { "Referer", site }, { "x-embed-parent", site } });
                return Network.Rows(result, "streams").Select(row =>
                    Source(Network.WebUri(First(Network.Text(row, "proxyUrl"), Network.Text(row, "url")), new Uri(embed)),
                        "7Movies · " + First(Network.Text(row, "provider"), Network.Text(result, "provider"), lane),
                        First(Network.Text(row, "quality"), Network.Text(result, "quality"), "HLS"), row))
                    .Where(source => source != null).ToArray();
            }, ct)));
            return results.SelectMany(items => items).ToArray();
        }

        async Task<PlaybackSource[]> Rive(string id, Episode episode, string lane, CancellationToken ct)
        {
            var response = await network.Document("https://scrapper.rivestream.app/api/provider?provider=" + lane + "&id=" + id +
                EpisodeQuery(episode), ct, new Dictionary<string, string> { { "Referer", "https://www.rivestream.app/" } });
            return Network.Rows(Network.Object(response, "data"), "sources").Select(row =>
            {
                var uri = Network.WebUri(Network.Text(row, "url"));
                if (uri != null && uri.Host == "cors.corsflix.net" && (uri.AbsolutePath == "/m3u8" || uri.AbsolutePath == "/proxy"))
                    uri = Network.WebUri(System.Web.HttpUtility.ParseQueryString(uri.Query)["url"]);
                return Source(uri, "Rive · " + First(Network.Text(row, "source"), lane), First(Network.Text(row, "quality"), "HLS"), row);
            }).Where(source => source != null).ToArray();
        }

        async Task<PlaybackSource[]> JsonFeed(string id, Episode episode, bool nova, bool primary, bool cinejoy, CancellationToken ct)
        {
            var endpoint = new Uri(nova ? "https://novahd.cc/api/sources" : "https://api.movenerds.space/api/stream");
            string kind = episode == null ? "movie" : nova ? "show" : "tv";
            var response = await network.Document(endpoint.AbsoluteUri + "?tmdbId=" + id + "&type=" + kind + EpisodeQuery(episode), ct);
            var providers = Network.Object(response, "allProviders");
            var auxiliary = Network.Rows(providers, "cinejoy").ToArray();
            var auxiliaryUrls = new HashSet<Uri>(auxiliary.Select(row => Network.WebUri(Network.Text(row, "url"), endpoint)));
            var rows = nova ? Network.Rows(response, "sources") :
                Network.Rows(response, "primarySources").Concat(providers.Where(item => item.Key != "cinejoy").SelectMany(item => Network.Rows(item.Value)))
                    .Where(row => !auxiliaryUrls.Contains(Network.WebUri(Network.Text(row, "url"), endpoint)));
            var sources = primary ? rows.Select(row => FeedSource(row, endpoint, nova ? "NOVA" : "Cineruv", nova)) :
                Enumerable.Empty<PlaybackSource>();
            if (cinejoy) sources = sources.Concat(auxiliary.Where(row => Network.Text(row, "type").Equals("hls", StringComparison.OrdinalIgnoreCase))
                .Select(row => FeedSource(row, endpoint, "Cinejoy", false)).Where(source => source != null && source.Url.Scheme == "https"));
            return sources.Where(source => source != null).ToArray();
        }

        static PlaybackSource FeedSource(IDictionary<string, object> row, Uri endpoint, string name, bool nova)
        {
            var url = Network.WebUri(Network.Text(row, "url"), endpoint);
            if (url == null || new[] { "iframe", "embed", "torrent" }.Contains(Network.Text(row, "type"), StringComparer.OrdinalIgnoreCase)) return null;
            var headers = Network.Object(row, "headers");
            if (headers.Count > 0 &&
                (nova || !Network.Text(row, "requiresProxy").Equals("true", StringComparison.OrdinalIgnoreCase) ||
                 url.Scheme != "https" || url.Host != endpoint.Host || url.Port != endpoint.Port ||
                 !url.AbsolutePath.StartsWith("/api/proxy/", StringComparison.Ordinal) ||
                 headers.Keys.Any(header => !new[] { "referer", "origin", "user-agent" }.Contains(header, StringComparer.OrdinalIgnoreCase))))
                return null;
            var label = First(Network.Text(row, "name"), Network.Text(row, "providerName"), Network.Text(row, "provider"));
            return Source(url, label == "" ? name : name + " · " + label, First(Network.Text(row, "quality"), Network.Text(row, "type"), "Direct stream"), row);
        }

        async Task<PlaybackSource[]> Flicx(string imdb, Episode episode, CancellationToken ct)
        {
            const string site = "https://fli.cx";
            var response = await network.Document(site + "/api/sources/" + imdb +
                (episode == null ? "" : "?s=" + episode.Season + "&e=" + episode.Number), ct);
            if (Network.Text(response, "imdb") != imdb ||
                Network.Number(response, "season") != (episode == null ? 0 : episode.Season) || Network.Number(response, "episode") != (episode == null ? 0 : episode.Number))
                return Array.Empty<PlaybackSource>();
            foreach (var row in Network.Rows(response, "sources"))
            {
                if (Network.Text(row, "group") != "dedicated" || Network.Text(row, "kind") != "hls" ||
                    !Network.Text(row, "has").Equals("true", StringComparison.OrdinalIgnoreCase)) continue;
                var uri = Network.WebUri(Network.Text(row, "src"), new Uri(site));
                if (uri == null || uri.Scheme != "https" || !uri.IsDefaultPort ||
                    !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) continue;
                if ((uri.Host == "fli.cx" && uri.AbsolutePath.StartsWith("/api/s/")) ||
                    (uri.Host == "s.fli.cx" && uri.AbsolutePath.StartsWith("/s/")))
                    return new[] { Source(uri, "Flicx", First(Network.Text(row, "quality"), "HLS"), row) };
            }
            return Array.Empty<PlaybackSource>();
        }

        async Task<PlaybackSource[]> Vumeto(string id, Episode episode, CancellationToken ct)
        {
            const string root = "https://vumeto.xyz";
            var page = await network.Page(root + "/embed/" + TitlePath(id, episode), ct);
            var match = Regex.Match(page, "<meta\\s+name=\"vumeto-session\"\\s+content=\"([A-Za-z0-9_-]{1,256})\"");
            if (!match.Success) return Array.Empty<PlaybackSource>();
            var lanes = new Dictionary<string, string> { { "stream-library", "Astra" }, { "moviebox-0930", "Orion" }, { "uwu", "Kumo" } };
            var results = await Task.WhenAll(lanes.Select(lane => Optional(async () =>
            {
                var response = await network.Document(root + "/_player/resolve?type=" + (episode == null ? "movie" : "tv") +
                    "&id=" + id + EpisodeQuery(episode) + "&provider=" + lane.Key, ct,
                    new Dictionary<string, string> { { "X-Vumeto-Session", match.Groups[1].Value } });
                return Network.Rows(response, "sources").Select(row => Source(Network.WebUri(First(Network.Text(row, "directUrl"), Network.Text(row, "url"))),
                    "Vumeto · " + lane.Value, First(Network.Text(row, "quality"), "Auto"), row))
                    .Where(source => source != null && source.Url.Scheme == "https").ToArray();
            }, ct)));
            return results.SelectMany(items => items).ToArray();
        }

        async Task<PlaybackSource[]> Q62(string name, string id, Episode episode, CancellationToken ct)
        {
            const string root = "https://api.q62flix.ws";
            string kind = episode == null ? "movie" : "tvshow";
            var search = await network.Document(root + "/" + kind + "?q=" + Network.Escape(name) + "&size=20", ct);
            var title = Network.Rows(search, "content").FirstOrDefault(row => Network.Text(row, "tmdbId") == id);
            if (title == null || Network.Text(title, "id") == "") return Array.Empty<PlaybackSource>();
            string address = root + "/" + kind + "/" + Network.Escape(Network.Text(title, "id"));
            if (episode != null)
            {
                var seasons = Network.Rows(await network.Json(new Uri(address + "/season"), ct));
                var season = seasons.FirstOrDefault(item => Network.Number(item, "seasonNumber") == episode.Season);
                if (season == null || Network.Text(season, "id") == "") return Array.Empty<PlaybackSource>();
                address = root + "/season/" + Network.Escape(Network.Text(season, "id")) + "/episode";
                var chapters = Network.Rows(await network.Json(new Uri(address), ct));
                var chapter = chapters.FirstOrDefault(item => Network.Number(item, "episodeNumber") == episode.Number);
                if (chapter == null || Network.Text(chapter, "id") == "") return Array.Empty<PlaybackSource>();
                address += "/" + Network.Escape(Network.Text(chapter, "id"));
            }
            var release = await network.Document(address + "/release", ct);
            var path = Network.Text(release, "m3u8Url");
            var url = path.StartsWith("/stream/", StringComparison.Ordinal) ? Network.WebUri(path, new Uri("https://proxy.7movie.ws")) : null;
            if (url == null || url.Host != "proxy.7movie.ws" || !url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                return Array.Empty<PlaybackSource>();
            int quality = Network.Rows(release, "video").Select(row => Network.Number(row, "resolution")).DefaultIfEmpty(0).Max();
            return new[] { new PlaybackSource { Url = url, Name = "Q62", Detail = quality > 0 ? quality + "p" : "HLS",
                Languages = Network.Rows(release, "audios").SelectMany(row => AudioPreferences.Codes(Network.Text(row, "language"))).Distinct().ToArray() } };
        }

        async Task<PlaybackSource[]> Cno(string id, Episode episode, CancellationToken ct)
        {
            var url = new Uri("https://beta.cno.to/screen/master/" + TitlePath(id, episode));
            var playlist = await network.Page(url.AbsoluteUri, ct);
            return playlist.StartsWith("#EXTM3U", StringComparison.Ordinal) && playlist.Contains("#EXT-X-STREAM-INF:")
                ? new[] { new PlaybackSource { Url = url, Name = "Cno Beta", Detail = "HLS" } }
                : Array.Empty<PlaybackSource>();
        }

        async Task<PlaybackSource[]> Moonflix(string id, Episode episode, bool backup, CancellationToken ct)
        {
            string root = backup ? "https://vidzy-0aej.onrender.com/api/stream" : "https://vidbolt.onrender.com/api/stream";
            var feed = await network.Document(root + "?tmdb=" + id + EpisodeQuery(episode, "s", "e") +
                (episode == null ? "&type=movie" : backup ? "&type=tv" : ""), ct);
            if (Network.Text(feed, "available").Equals("false", StringComparison.OrdinalIgnoreCase)) return Array.Empty<PlaybackSource>();
            string referer = backup ? "https://player.vidzee.wtf/" : "https://embed.filmu.in/";
            string label = backup ? "Moonflix · Backup" : "Moonflix";
            var sources = Network.Rows(feed, "sources").Select(row => Source(Network.WebUri(Network.Text(row, "url")), label,
                First(Network.Text(row, "quality"), "HLS"), row, referer)).Where(source => source != null).ToList();
            var extra = Network.WebUri(Network.Text(feed, "m3u8"));
            var origin = Network.WebUri(Network.Text(feed, "_base"));
            if (extra == null && origin != null && sources.Count == 0) extra = Network.WebUri(Network.Text(feed, "m3u8_path"), origin);
            if (extra != null) sources.Add(new PlaybackSource { Url = extra, Name = label, Detail = "HLS", Referer = referer });
            return sources.ToArray();
        }
    }
}
