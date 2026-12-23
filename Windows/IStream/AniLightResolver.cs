using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace IStream.Windows
{
    internal sealed class AniLightResolver
    {
        const string Api = "https://api.anilight.live/api";
        readonly Network network;

        internal AniLightResolver(Network network) { this.network = network; }

        internal async Task<PlaybackSource[]> Streams(AnimeSite site, Title title, Episode episode, CancellationToken token)
        {
            int number = episode == null ? 1 : episode.Number;
            int id;
            if (!Int32.TryParse(title.Id, out id) || id <= 0 || number <= 0) return new PlaybackSource[0];
            var session = await network.Document(Api + "/sources/session", token, post: true, body: new Dictionary<string, object>());
            var key = Network.Text(session, "sessionToken");
            if (String.IsNullOrWhiteSpace(key)) return new PlaybackSource[0];
            var headers = new Dictionary<string, string> { { "x-source-session", key } };
            var batches = await Task.WhenAll(
                Fetch(site, id, number, "sub", title.AnimeOriginalLanguage, headers, token),
                Fetch(site, id, number, "dub", "en", headers, token));
            return batches.SelectMany(batch => batch).ToArray();
        }

        Task<PlaybackSource[]> Fetch(AnimeSite site, int id, int number, string mode, string language,
            IDictionary<string, string> headers, CancellationToken token)
        {
            return StreamSources.Optional(async () =>
            {
                var endpoint = Api + "/sources?id=" + id + "&episode=" + number + "&language=" + mode;
                var payload = await network.Document(endpoint, token, headers: headers);
                return Parse(payload, site, id, language);
            }, token);
        }

        internal static PlaybackSource[] Parse(IDictionary<string, object> payload, AnimeSite site, int id, string language)
        {
            if (Network.Number(payload, "animeId") != id) return new PlaybackSource[0];
            var seen = new HashSet<Uri>();
            var streams = new List<PlaybackSource>();
            foreach (var entry in Network.Rows(payload, "sources"))
            {
                var kind = Network.Text(entry, "type").ToLowerInvariant();
                if (kind != "mp4" && kind != "hls" && kind != "m3u8") continue;
                object source;
                if (!entry.TryGetValue("url", out source)) continue;
                var list = source as System.Collections.IList;
                if (!(source is string) && list == null) continue;
                var values = list == null ? new[] { (string)source } : list.OfType<string>();
                var quality = Network.Text(entry, "quality");
                var format = kind == "mp4" ? "MP4" : "HLS";
                var detail = Regex.IsMatch(quality, @"\A(?:[0-9]{3,4}p|[248]K)\z", RegexOptions.IgnoreCase) ? quality + " · " + format : format;
                var url = values.Select(candidate => PlaybackUrl(candidate, kind == "mp4")).FirstOrDefault(candidate => candidate != null);
                if (url == null || !seen.Add(url)) continue;
                streams.Add(new PlaybackSource
                {
                    Name = site.name, Detail = detail, Url = url,
                    FileExtension = kind == "mp4" ? ".mp4" : null,
                    Languages = String.IsNullOrEmpty(language) ? new string[0] : new[] { language }
                });
            }
            return streams.ToArray();
        }

        static Uri PlaybackUrl(string value, bool allowOpaque)
        {
            var url = Network.WebUri(value);
            if (url != null) return url.Scheme == "https" ? url : null;
            if (!allowOpaque || value.Length > 4096 || !Regex.IsMatch(value, @"\A[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\z")) return null;
            return new Uri(Api + "/lb/e/" + value);
        }
    }
}
