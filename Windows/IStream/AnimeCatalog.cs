using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace IStream.Windows
{
    internal sealed class AnimeSite
    {
        public string id { get; set; }
        public string name { get; set; }
        public string homepage { get; set; }
        public string path { get; set; }
        public string query { get; set; }
        public string adapter { get; set; }

        internal Uri Link(Title title)
        {
            var uri = new UriBuilder(homepage);
            if (path != null && query != null)
            {
                uri.Path = path;
                uri.Query = query + "=" + Network.Escape(title.AnimeSearchTitle ?? title.Name);
            }
            return uri.Uri;
        }
    }

    internal sealed class AnimeCatalog
    {
        const string Fields = "id title { english romaji } countryOfOrigin format status episodes nextAiringEpisode { episode } " +
            "description(asHtml: false) startDate { year } coverImage { large }";
        internal const int PageSize = 24;
        internal static readonly AnimeSite[] Sites = LoadSites();
        readonly Network network;

        internal AnimeCatalog(Network network) { this.network = network; }

        internal IEnumerable<Task<PlaybackSource[]>> Streams(Title title, Episode episode, Preferences preferences, CancellationToken token)
        {
            foreach (var site in Enabled(preferences))
            {
                switch (site.adapter)
                {
                    case "animex":
                        yield return StreamSources.Optional(() => new AnimeXResolver(network).Streams(site, title, episode, token), token);
                        break;
                    case "anilight":
                        yield return StreamSources.Optional(() => new AniLightResolver(network).Streams(site, title, episode, token), token);
                        break;
                    case "animo":
                        yield return StreamSources.Optional(() => new AnimoResolver(network).Streams(site, title, episode, token), token);
                        break;
                }
            }
        }

        static AnimeSite[] LoadSites()
        {
            using (var stream = typeof(AnimeCatalog).Assembly.GetManifestResourceStream("IStream.AnimeSources.json"))
            using (var reader = new StreamReader(stream))
                return new JavaScriptSerializer().Deserialize<AnimeSite[]>(reader.ReadToEnd());
        }

        internal static IEnumerable<AnimeSite> Enabled(Preferences preferences)
        {
            return Sites.Where(site => !preferences.DisabledAnimeSites.Contains(site.id));
        }

        async Task<IDictionary<string, object>> Request(string query, object variables, CancellationToken token)
        {
            var result = await network.Document("https://graphql.anilist.co", token, post: true, body: new { query, variables });
            if (!result.ContainsKey("data")) throw new InvalidDataException("Anime catalog returned an invalid response.");
            return Network.Object(result, "data");
        }

        internal async Task<Tuple<Title[], bool>> Browse(string search, int page, CancellationToken token)
        {
            bool searching = !String.IsNullOrWhiteSpace(search);
            var variables = new Dictionary<string, object> { { "page", page } };
            if (searching) variables.Add("search", search);
            var definition = searching ? ", $search: String!" : "";
            var argument = searching ? "search: $search, sort: SEARCH_MATCH" : "sort: TRENDING_DESC";
            var result = await Request("query ($page: Int!" + definition + ") { Page(page: $page, perPage: " + PageSize +
                ") { pageInfo { hasNextPage } media(type: ANIME, isAdult: false, " + argument + ") { " + Fields +
                " } } }", variables, token);
            var data = Network.Object(result, "Page");
            if (!data.ContainsKey("media")) throw new InvalidDataException("Anime catalog returned an invalid response.");
            var titles = Network.Rows(data, "media").Select(row => ToTitle(row, false)).Where(title => title != null).ToArray();
            object next;
            var more = Network.Object(data, "pageInfo").TryGetValue("hasNextPage", out next) && next is bool && (bool)next;
            return Tuple.Create(titles, more);
        }

        internal async Task<Title> Details(Title title, CancellationToken token)
        {
            int id;
            if (!Int32.TryParse(title.Id, out id) || id <= 0) throw new InvalidDataException("Invalid anime title.");
            var result = await Request("query ($id: Int!) { Media(id: $id, type: ANIME, isAdult: false) { " + Fields + " } }",
                new { id }, token);
            var details = ToTitle(Network.Object(result, "Media"), true);
            if (details == null) throw new InvalidDataException("Anime title is unavailable.");
            return details;
        }

        static Title ToTitle(IDictionary<string, object> row, bool includeEpisodes)
        {
            var id = Network.Number(row, "id");
            var titles = Network.Object(row, "title");
            var english = Network.Text(titles, "english");
            var romaji = Network.Text(titles, "romaji");
            if (id <= 0 || (english.Length == 0 && romaji.Length == 0)) return null;
            var movie = Network.Text(row, "format") == "MOVIE";
            string originalLanguage = null;
            switch (Network.Text(row, "countryOfOrigin"))
            {
                case "JP": originalLanguage = "ja"; break;
                case "CN":
                case "TW": originalLanguage = "zh"; break;
                case "KR": originalLanguage = "ko"; break;
            }
            var count = Network.Number(row, "episodes");
            var next = Network.Number(Network.Object(row, "nextAiringEpisode"), "episode");
            if (next > 0) count = next - 1;
            if (!includeEpisodes || movie || Network.Text(row, "status") == "NOT_YET_RELEASED") count = 0;
            var summary = Regex.Replace(Network.Text(row, "description"), @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            return new Title
            {
                Anime = true, Id = id.ToString(), Type = movie ? "movie" : "series", AnimeOriginalLanguage = originalLanguage,
                Name = english.Length == 0 ? romaji : english, AnimeSearchTitle = romaji.Length == 0 ? null : romaji,
                Year = Network.Text(Network.Object(row, "startDate"), "year"),
                Poster = Network.Text(Network.Object(row, "coverImage"), "large"),
                Summary = WebUtility.HtmlDecode(Regex.Replace(summary, "<[^>]+>", "")),
                Episodes = Enumerable.Range(1, Math.Min(5000, Math.Max(0, count))).Select(number =>
                    new Episode { Id = "anime:" + id + ":" + number, Name = "Episode " + number, Season = 1, Number = number }).ToArray()
            };
        }
    }
}
