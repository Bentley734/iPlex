using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace IStream.Windows
{
    internal sealed class Catalog
    {
        const string Metadata = "https://v3-cinemeta.strem.io";
        internal const string Holiday = "Holiday";
        internal static readonly string[] Categories = { "All Movies", Holiday, "Action", "Adventure", "Animation",
            "Biography", "Comedy", "Crime", "Documentary", "Drama", "Family", "Fantasy", "History", "Horror", "Mystery",
            "Romance", "Sci-Fi", "Sport", "Thriller", "War", "Western" };
        static readonly string[] Christmas = { "tt0099785", "tt0319343", "tt4729430", "tt2709692", "tt0097958", "tt0038650",
            "tt0338348", "tt0104940", "tt0111070", "tt0087056", "tt0116705", "tt0039628" };
        readonly Network network;

        internal Catalog(Network network) { this.network = network; }

        internal static string CategoryLabel(string stored)
        {
            if (stored == "Christmas Movies") return Holiday;
            return Categories.Contains(stored) ? stored : "All Movies";
        }

        internal async Task<Title[]> Browse(string type, string query, string category, CancellationToken cancellation)
        {
            var address = Metadata + "/catalog/" + type + "/top";
            if (!String.IsNullOrWhiteSpace(query)) address += "/search=" + Network.Escape(query.Trim());
            else if (type == "movie" && category == Holiday)
            {
                var items = await Task.WhenAll(Christmas.Select(async id =>
                {
                    try { return await Details(new Title { Type = "movie", Id = id }, cancellation); }
                    catch (Exception) { if (cancellation.IsCancellationRequested) throw; return null; }
                }));
                cancellation.ThrowIfCancellationRequested();
                if (items.All(item => item == null)) throw new IOException("The holiday collection could not be loaded.");
                return items.Where(item => item != null).ToArray();
            }
            else if (type == "movie" && category != "All Movies" && Categories.Contains(category))
                address += "/genre=" + Network.Escape(category);
            var response = await network.Document(address + ".json", cancellation);
            return Network.Rows(response, "metas").Select(ReadTitle).Where(title => title != null).ToArray();
        }

        internal async Task<Title> Details(Title title, CancellationToken cancellation)
        {
            var result = await network.Document(Metadata + "/meta/" + title.Type + "/" + Network.Escape(title.Id) + ".json", cancellation);
            var details = ReadTitle(Network.Object(result, "meta"));
            if (details == null) throw new IOException("This title could not be loaded.");
            return details;
        }

        static Title ReadTitle(IDictionary<string, object> row)
        {
            string id = Network.Text(row, "id"), type = Network.Text(row, "type"), name = Network.Text(row, "name");
            if (String.IsNullOrEmpty(name) || String.IsNullOrEmpty(id) || (type != "movie" && type != "series")) return null;
            var year = Network.Text(row, "releaseInfo");
            var original = Network.Text(row, "originalTitle");
            var tmdb = Network.Text(row, "moviedb_id");
            return new Title
            {
                Id = id, Type = type, Name = name, OriginalTitle = original.Length == 0 ? Network.Text(row, "original_title") : original,
                Year = year.Length == 0 ? Network.Text(row, "year") : year, Summary = Network.Text(row, "description"),
                Poster = Network.Text(row, "poster"), Tmdb = tmdb.Length == 0 ? Network.Text(row, "tmdb_id") : tmdb,
                Imdb = Network.Text(row, "imdb_id"),
                Episodes = Network.Rows(row, "videos").Where(item => Network.Number(item, "episode") > 0).Select(item => new Episode
                {
                    Id = Network.Text(item, "id"), Name = Network.Text(item, "title"), Season = Network.Number(item, "season"), Number = Network.Number(item, "episode")
                }).Where(episode => !String.IsNullOrEmpty(episode.Id))
                  .OrderBy(episode => episode.Season == 0 ? Int32.MaxValue : episode.Season).ThenBy(episode => episode.Number).ToArray()
            };
        }
    }

    internal sealed class AudioPreferences
    {
        internal readonly string Code, Name;
        internal readonly string[] Aliases;
        AudioPreferences(string code, string name, string aliases)
        {
            Code = code; Name = name; Aliases = (code + "|" + name.ToLowerInvariant() + "|" + aliases)
                .Split('|').Where(alias => alias.Length != 0).ToArray();
        }
        public override string ToString() { return Name; }

        internal static readonly AudioPreferences[] Choices = {
            new AudioPreferences("all", "All languages", ""), new AudioPreferences("en", "English", "eng"),
            new AudioPreferences("es", "Spanish", "spa|español|espanol|castellano|latino"),
            new AudioPreferences("fr", "French", "fra|fre|français|francais"), new AudioPreferences("de", "German", "ger|deu|deutsch"),
            new AudioPreferences("it", "Italian", "ita|italiano"), new AudioPreferences("pt", "Portuguese", "por|português|portugues|brazilian"),
            new AudioPreferences("hi", "Hindi", "hin"), new AudioPreferences("ta", "Tamil", "tam"), new AudioPreferences("te", "Telugu", "tel"),
            new AudioPreferences("ml", "Malayalam", "mal"), new AudioPreferences("bn", "Bengali", "ben|bangla"),
            new AudioPreferences("ja", "Japanese", "jpn"), new AudioPreferences("ko", "Korean", "kor"),
            new AudioPreferences("zh", "Chinese", "zho|chi|mandarin|cantonese"), new AudioPreferences("ar", "Arabic", "ara"),
            new AudioPreferences("ru", "Russian", "rus"), new AudioPreferences("tr", "Turkish", "tur"),
            new AudioPreferences("nl", "Dutch", "nld|dut"), new AudioPreferences("pl", "Polish", "pol"),
            new AudioPreferences("th", "Thai", "tha"), new AudioPreferences("id", "Indonesian", "ind"),
            new AudioPreferences("sv", "Swedish", "swe")
        };

        internal static string Label(string code) { return (Choices.FirstOrDefault(choice => choice.Code == code) ?? Choices[0]).Name; }
        internal static string[] Codes(string value, int minimumLength = 2)
        {
            var words = new HashSet<string>(Regex.Split((value ?? "").ToLowerInvariant(), @"[^\p{L}]+"));
            return Choices.Skip(1).Where(choice => choice.Aliases.Any(alias => alias.Length >= minimumLength && words.Contains(alias)))
                .Select(choice => choice.Code).ToArray();
        }

        internal static string TrackLanguage(string name)
        {
            var normalized = (name ?? "").Trim().ToLowerInvariant();
            var primary = normalized.Split('-', '_')[0];
            var exact = Choices.Skip(1).FirstOrDefault(choice => choice.Aliases.Contains(normalized) ||
                (primary.Length <= 3 && choice.Aliases.Contains(primary)));
            if (exact != null) return exact.Code;
            var found = Codes(name, 3);
            return found.Length == 1 ? found[0] : null;
        }

        internal static string[] Tags(IDictionary<string, object> row, params string[] labels)
        {
            var tags = new HashSet<string>();
            foreach (var key in new[] { "language", "languages", "audioLanguage", "audioLanguages", "audio_languages", "audio_tracks" })
            {
                object value;
                if (!row.TryGetValue(key, out value)) continue;
                if (value is string) tags.UnionWith(Codes((string)value));
                else if (value is System.Collections.IList)
                    foreach (var entry in (System.Collections.IList)value)
                    {
                        if (entry is string) tags.UnionWith(Codes((string)entry));
                        else if (entry is IDictionary<string, object>)
                            foreach (var field in new[] { "language", "lang", "code", "name" })
                                tags.UnionWith(Codes(Network.Text((IDictionary<string, object>)entry, field)));
                    }
            }
            foreach (string label in labels)
                tags.UnionWith(Codes(Regex.Replace(label ?? "", @"\b(?:subs?|subtitles?|captions?|cc)\b.*$", "",
                    RegexOptions.IgnoreCase), 4));
            return tags.ToArray();
        }

        internal static bool Accepts(PlaybackSource source, Preferences options)
        {
            return source.IsPlex || options.Language == "all" || source.Languages.Contains(options.Language) ||
                (options.IncludeUnknown && source.Languages.Length == 0);
        }
    }

    internal static class VideoQuality
    {
        static readonly string[] Patterns = {
            @"\b(?:4320p?|8k)\b", @"\b(?:2160p?|4k|uhd|ultra[ -]?hd)\b", @"\b(?:1440p?|qhd|2k)\b",
            @"\b(?:1080[pi]?|fhd|full[ -]?hd)\b", @"\b900p\b", @"\b(?:720p?|hd)\b",
            @"\b576[pi]?\b", @"\b(?:480[pi]?|sd)\b", @"\b360p?\b", @"\b240p?\b"
        };

        internal static IEnumerable<PlaybackSource> Ordered(IEnumerable<PlaybackSource> sources)
        {
            return sources.OrderByDescending(source => source.IsPlex).ThenBy(source =>
            {
                int rank = Array.FindIndex(Patterns, pattern => Regex.IsMatch(source.Detail ?? "", pattern, RegexOptions.IgnoreCase));
                return rank < 0 ? Patterns.Length : rank;
            });
        }
    }
}
