using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace IStream.Windows
{
    internal sealed class AnimoResolver
    {
        readonly Network network;

        internal AnimoResolver(Network network) { this.network = network; }

        internal async Task<PlaybackSource[]> Streams(AnimeSite site, Title title, Episode episode, CancellationToken token)
        {
            int number = episode == null ? 1 : episode.Number;
            if (number <= 0) return new PlaybackSource[0];
            var slugs = new[] { title.Name, title.AnimeSearchTitle ?? title.Name }.Select(Slug).Distinct();
            foreach (var slug in slugs.Where(value => value.Length > 0))
            {
                var page = new Uri(new Uri(site.homepage), slug + "-episode-" + number + "/");
                string html;
                try { html = await network.Page(page.AbsoluteUri, token); }
                catch (System.Net.Http.HttpRequestException) { continue; }
                var items = EpisodeVideos(html, page, number);
                var resolved = await Task.WhenAll(items.Select(url => Resolve(site, url, token)));
                var streams = resolved.Where(item => item != null).ToArray();
                if (streams.Length > 0) return streams;
            }
            return new PlaybackSource[0];
        }

        async Task<PlaybackSource> Resolve(AnimeSite site, Uri url, CancellationToken token)
        {
            string detail = "MP4";
            if (url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                string playlist;
                try { playlist = await network.Page(url.AbsoluteUri, token); }
                catch (System.Net.Http.HttpRequestException) { return null; }
                if (!playlist.StartsWith("#EXTM3U", StringComparison.Ordinal)) return null;
                var best = Regex.Matches(playlist, @"^#EXT-X-STREAM-INF:[^\r\n]*\bRESOLUTION=\d+x(\d+)", RegexOptions.IgnoreCase | RegexOptions.Multiline)
                    .Cast<Match>().Select(match => { int height; return Int32.TryParse(match.Groups[1].Value, out height) ? height : 0; })
                    .DefaultIfEmpty(0).Max();
                detail = best > 0 ? best + "p · Adaptive" : "Adaptive stream";
            }
            return new PlaybackSource { Name = site.name, Detail = detail, Url = url };
        }

        internal static IEnumerable<Uri> EpisodeVideos(string html, Uri page, int episode)
        {
            var urls = new HashSet<Uri>();
            var serializer = new JavaScriptSerializer { MaxJsonLength = 12 * 1024 * 1024 };
            foreach (Match match in Regex.Matches(html, @"<script\b[^>]*\btype=[""']application/ld\+json[""'][^>]*>(.*?)</script\s*>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                IDictionary<string, object> root;
                try { root = serializer.DeserializeObject(match.Groups[1].Value) as IDictionary<string, object>; }
                catch (ArgumentException) { continue; }
                catch (InvalidOperationException) { continue; }
                if (root == null) continue;
                var nodes = Network.Rows(root, "@graph").ToArray();
                var references = new HashSet<string>(nodes.Where(node => Network.Text(node, "@type") == "TVEpisode" &&
                    Network.Number(node, "episodeNumber") == episode && SamePage(page, Network.WebUri(Network.Text(node, "url"))))
                    .Select(node => Network.Text(Network.Object(node, "video"), "@id"))
                    .Where(id => id.Length > 0));
                foreach (var node in nodes.Where(node => Network.Text(node, "@type") == "VideoObject" && references.Contains(Network.Text(node, "@id"))))
                {
                    var url = Network.WebUri(Network.Text(node, "contentUrl"));
                    if (url != null && url.Scheme == "https" &&
                        new[] { ".m3u8", ".mp4" }.Contains(System.IO.Path.GetExtension(url.AbsolutePath), StringComparer.OrdinalIgnoreCase)) urls.Add(url);
                }
            }
            return urls.OrderBy(url => url.AbsoluteUri, StringComparer.Ordinal);
        }

        static bool SamePage(Uri page, Uri canonical)
        {
            return canonical != null && canonical.Scheme == page.Scheme && canonical.Host == page.Host &&
                canonical.AbsolutePath.TrimEnd('/') == page.AbsolutePath.TrimEnd('/');
        }

        static string Slug(string title)
        {
            var normalized = Regex.Replace(title.Normalize(NormalizationForm.FormD), @"\p{Mn}", "").ToLowerInvariant();
            return Regex.Replace(normalized.Replace("'", "").Replace("’", ""), "[^a-z0-9]+", "-").Trim('-');
        }
    }
}
