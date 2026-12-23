using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace IStream.Windows
{
    internal sealed class AnimeXResolver
    {
        readonly Network network;

        internal AnimeXResolver(Network network) { this.network = network; }

        internal async Task<PlaybackSource[]> Streams(AnimeSite site, Title title, Episode episode, CancellationToken token)
        {
            int number = episode == null ? 1 : episode.Number;
            int id;
            if (!Int32.TryParse(title.Id, out id) || id <= 0 || number <= 0) return new PlaybackSource[0];
            var html = await network.Page("https://plyr.animex.one/e/" + id + "/" + number, token);
            var reference = Reference(html, id, number);
            if (reference == null) return new PlaybackSource[0];
            var requests = new List<Task<PlaybackSource[]>>();
            foreach (var mode in new[] { "sub", "dub" })
            foreach (var provider in new[] { "nero", "zuna" })
            {
                var language = mode == "dub" ? "en" : title.AnimeOriginalLanguage;
                requests.Add(StreamSources.Optional(() => Load(site, reference, number, mode, language, provider, token), token));
            }
            return (await Task.WhenAll(requests)).SelectMany(items => items).ToArray();
        }

        internal static string Reference(string html, int id, int episode)
        {
            var match = Regex.Match(html, @"\bid:""([a-z0-9-]{1,160})"",anilistId:" + id +
                @"\b[^{}<>]{0,800}\bembedId:""" + id + @""",epNum:" + episode + @"\b");
            return match.Success ? match.Groups[1].Value : null;
        }

        async Task<PlaybackSource[]> Load(AnimeSite site, string reference, int episode, string mode, string language,
            string provider, CancellationToken token)
        {
            var address = "https://pp.animex.one/rest/api/sources?id=" + reference + "&epNum=" + episode +
                "&type=" + mode + "&providerId=" + provider;
            var data = await network.Document(address, token);
            var headers = Network.Object(data, "headers");
            var referer = Https(headers.FirstOrDefault(header => header.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase)).Value as string);
            var name = Char.ToUpperInvariant(provider[0]) + provider.Substring(1);
            var result = new List<PlaybackSource>();
            foreach (var row in Network.Rows(data, "sources"))
            {
                var url = Https(Network.Text(row, "url"));
                if (url == null) continue;
                var playlist = await network.Page(url.AbsoluteUri, token, referer, readPrefix: true);
                if (!playlist.StartsWith("#EXTM3U", StringComparison.Ordinal)) continue;
                var height = Regex.Matches(playlist, @"^#EXT-X-STREAM-INF:[^\r\n]*\bRESOLUTION=\d+x(\d+)",
                    RegexOptions.Multiline | RegexOptions.IgnoreCase).Cast<Match>()
                    .Select(match => { int value; return Int32.TryParse(match.Groups[1].Value, out value) ? value : 0; }).DefaultIfEmpty(0).Max();
                result.Add(new PlaybackSource
                {
                    Name = site.name, Detail = (height > 0 ? height + "p" : "HLS") + " · " + name,
                    Url = url, Referer = referer == null ? null : referer.AbsoluteUri,
                    Languages = String.IsNullOrEmpty(language) ? new string[0] : new[] { language }
                });
            }
            return result.ToArray();
        }

        static Uri Https(string address)
        {
            var url = Network.WebUri(address);
            return url != null && url.Scheme == "https" ? url : null;
        }
    }
}
