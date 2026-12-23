using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace IStream.Windows
{
    // iPlex owns the account, server, connection and credentials. The catalog deals only in metadata.
    internal static class PlexClient
    {
        static bool ValidKey(string value)
        {
            return !String.IsNullOrEmpty(value) && Regex.IsMatch(value, @"\A[1-9][0-9]*\z");
        }

        static bool Matches(IDictionary<string, object> item, string field, string expected)
        {
            return !item.ContainsKey(field) || Network.Text(item, field) == expected;
        }

        static string Year(IDictionary<string, object> row)
        {
            var year = Network.Text(row, "year");
            return year.Length == 0 ? Network.Text(row, "originallyAvailableAt") : year;
        }

        static Title ReadTitle(IDictionary<string, object> row, string server, string section)
        {
            string id = Network.Text(row, "ratingKey"), kind = Network.Text(row, "type");
            if (!ValidKey(id) || (kind != "movie" && kind != "show")) return null;
            var key = Network.Text(row, "librarySectionID");
            if (key.Length != 0 && (!ValidKey(key) || (section != null && key != section))) return null;
            var guids = Network.Rows(row, "Guid").Select(item => Network.Text(item, "id"))
                .Concat(new[] { Network.Text(row, "guid") }).Select(value => value.Split('?')[0]).ToArray();
            var imdb = guids.Where(value => value.StartsWith("imdb://") || value.StartsWith("com.plexapp.agents.imdb://"))
                .Select(value => value.Substring(value.LastIndexOf('/') + 1)).Where(PlexMatch.ImdbId).Distinct().ToArray();
            var tmdb = guids.Where(value => value.StartsWith("tmdb://") || value.StartsWith("com.plexapp.agents.themoviedb://"))
                .Select(value => value.Substring(value.LastIndexOf('/') + 1)).Where(ValidKey).Distinct().ToArray();
            if (imdb.Length > 1 || tmdb.Length > 1) return null;
            return new Title { Id = id, Type = kind == "show" ? "series" : "movie", Name = Network.Text(row, "title"),
                OriginalTitle = Network.Text(row, "originalTitle"), Year = Year(row), Summary = Network.Text(row, "summary"),
                Poster = Network.Text(row, "thumb"), PlexServer = server, PlexSection = section ?? (key.Length == 0 ? null : key),
                Imdb = imdb.FirstOrDefault(), Tmdb = tmdb.FirstOrDefault(), Episodes = Array.Empty<Episode>() };
        }

        internal static async Task<Title[]> LinkedBrowse(string type, string query, int offset, string serverId, string sectionId,
            Func<string, CancellationToken, Task<IDictionary<string, object>>> container, CancellationToken ct)
        {
            if (!ValidKey(sectionId) || String.IsNullOrEmpty(serverId) || (type != "movie" && type != "series") || offset < 0)
                return Array.Empty<Title>();
            var response = await container("/library/sections/" + sectionId +
                "/all?includeGuids=1&sort=titleSort%3Aasc&X-Plex-Container-Start=" + offset + "&X-Plex-Container-Size=100" +
                (String.IsNullOrWhiteSpace(query) ? "" : "&title=" + Network.Escape(query.Trim())), ct);
            if (!Matches(response, "librarySectionID", sectionId)) return Array.Empty<Title>();
            return Network.Rows(response, "Metadata").Select(row => ReadTitle(row, serverId, sectionId))
                .Where(item => item != null && item.Type == type).ToArray();
        }

        static async Task<Episode[]> Episodes(Title series,
            Func<string, CancellationToken, Task<IDictionary<string, object>>> container, CancellationToken ct)
        {
            var response = await container("/library/metadata/" + series.Id + "/allLeaves", ct);
            if (series.PlexSection != null && !Matches(response, "librarySectionID", series.PlexSection)) return Array.Empty<Episode>();
            return Network.Rows(response, "Metadata").Where(item => Matches(item, "type", "episode") &&
                Matches(item, "grandparentRatingKey", series.Id) && ValidKey(Network.Text(item, "ratingKey")) &&
                (series.PlexSection == null || Matches(item, "librarySectionID", series.PlexSection)) &&
                Regex.IsMatch(Network.Text(item, "parentIndex"), @"\A[0-9]+\z") && Network.Number(item, "index") > 0)
                .Select(item => new Episode { Id = Network.Text(item, "ratingKey"), Name = Network.Text(item, "title"),
                    Season = Network.Number(item, "parentIndex"), Number = Network.Number(item, "index"), Year = Year(item) })
                .OrderBy(episode => episode.Season == 0 ? Int32.MaxValue : episode.Season).ThenBy(episode => episode.Number).ToArray();
        }

        internal static async Task<Title> LinkedDetails(Title title,
            Func<string, CancellationToken, Task<IDictionary<string, object>>> container, CancellationToken ct)
        {
            if (!ValidKey(title.Id) || String.IsNullOrEmpty(title.PlexServer)) throw new IOException("Invalid Plex title.");
            var response = await container("/library/metadata/" + title.Id + "?includeGuids=1", ct);
            var row = Network.Rows(response, "Metadata").FirstOrDefault(item => Network.Text(item, "ratingKey") == title.Id);
            var result = row == null ? null : ReadTitle(row, title.PlexServer, title.PlexSection);
            if (result == null || result.Type != title.Type || (result.PlexSection != null &&
                !Matches(response, "librarySectionID", result.PlexSection))) throw new IOException("The Plex title is unavailable.");
            if (result.Type == "series") result.Episodes = await Episodes(result, container, ct);
            return result;
        }

        internal static async Task<PlaybackSource[]> LinkedStreams(Title title, Episode episode, string serverId, string[] sectionIds,
            Func<string, CancellationToken, Task<IDictionary<string, object>>> container, Func<string, Uri> partUri, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (String.IsNullOrEmpty(serverId) || title == null || (title.Type != "series" && title.Type != "movie") ||
                (title.Type == "series") != (episode != null)) return Array.Empty<PlaybackSource>();
            var sections = (sectionIds ?? Array.Empty<string>()).Where(ValidKey).Distinct().ToArray();
            if (sections.Length == 0) return Array.Empty<PlaybackSource>();
            if (title.PlexServer == null)
            {
                var queries = PlexMatch.Queries(title);
                var pages = await Task.WhenAll(sections.SelectMany(section => queries.Select(query =>
                    LinkedBrowse(title.Type, query, 0, serverId, section, container, ct))));
                var match = PlexMatch.Find(title, pages.SelectMany(page => page));
                if (match == null) return Array.Empty<PlaybackSource>();
                if (episode != null)
                {
                    episode = PlexMatch.EpisodeFor(title, episode, match, await Episodes(match, container, ct));
                    if (episode == null) return Array.Empty<PlaybackSource>();
                }
                title = match;
            }
            if (title.PlexServer != serverId || !ValidKey(title.Id) || (title.PlexSection != null && !sections.Contains(title.PlexSection)))
                return Array.Empty<PlaybackSource>();
            var key = episode == null ? title.Id : episode.Id;
            if (!ValidKey(key)) return Array.Empty<PlaybackSource>();
            var response = await container("/library/metadata/" + key, ct);
            ct.ThrowIfCancellationRequested();
            var allowed = title.PlexSection == null ? sections : new[] { title.PlexSection };
            if (response.ContainsKey("librarySectionID") && !allowed.Contains(Network.Text(response, "librarySectionID")))
                return Array.Empty<PlaybackSource>();
            var entries = Network.Rows(response, "Metadata").Where(item => Matches(item, "ratingKey", key) &&
                Matches(item, "type", episode == null ? "movie" : "episode") &&
                (!item.ContainsKey("librarySectionID") || allowed.Contains(Network.Text(item, "librarySectionID"))) &&
                (episode == null || (Matches(item, "grandparentRatingKey", title.Id) &&
                    Matches(item, "parentIndex", episode.Season.ToString(CultureInfo.InvariantCulture)) &&
                    Matches(item, "index", episode.Number.ToString(CultureInfo.InvariantCulture)))));
            var result = new List<PlaybackSource>();
            foreach (var entry in entries)
            foreach (var media in Network.Rows(entry, "Media"))
            {
                var parts = Network.Rows(media, "Part").ToArray();
                if (parts.Length != 1) continue;
                var path = Network.Text(parts[0], "key");
                if (!ValidPart(path)) continue;
                var uri = partUri(path);
                if (uri == null || !uri.IsAbsoluteUri || Network.WebUri(uri.AbsoluteUri) == null) continue;
                string resolution = Network.Text(media, "videoResolution");
                if (ValidKey(resolution)) resolution += "p";
                var extension = Network.Text(media, "container");
                result.Add(new PlaybackSource {
                    Name = "Plex", IsPlex = true, Detail = resolution.Length == 0 ? "Original" : resolution, Url = uri,
                    PlexMetadata = entry, PlexLibraryId = entry.ContainsKey("librarySectionID") ? Network.Text(entry, "librarySectionID") :
                        response.ContainsKey("librarySectionID") ? Network.Text(response, "librarySectionID") : allowed.Length == 1 ? allowed[0] : null,
                    FileExtension = Regex.IsMatch(extension, @"\A[a-zA-Z0-9]+\z") ? "." + extension : null,
                    Languages = Network.Rows(parts[0], "Stream").Where(track => Network.Number(track, "streamType") == 2)
                        .SelectMany(track => AudioPreferences.Codes(Network.Text(track, "languageCode") + " " + Network.Text(track, "language")))
                        .Distinct().ToArray()
                });
            }
            return result.ToArray();
        }

        static bool ValidPart(string path)
        {
            if (!Regex.IsMatch(path, @"\A/library/parts/[1-9][0-9]*/")) return false;
            foreach (string part in path.Substring(1).Split('/'))
            {
                var value = Uri.UnescapeDataString(part);
                if (value.Length == 0 || value == "." || value == ".." || value.Any(Char.IsControl) ||
                    value.IndexOfAny(new[] { '/', '\\', '?', '#', '%' }) >= 0) return false;
            }
            return true;
        }
    }

    internal static class PlexMatch
    {
        static readonly Regex SeasonEnd = new Regex(@"(?:\s+|\s*[:\-–]\s*)(?:season\s+([1-9][0-9]?)|([1-9][0-9]?)(?:st|nd|rd|th)\s+season)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool ImdbId(string value) { return Regex.IsMatch(value ?? "", @"\Att[0-9]+\z"); }

        static string Imdb(Title title)
        {
            if (ImdbId(title.Imdb)) return title.Imdb;
            return ImdbId(title.Id) ? title.Id : null;
        }

        static int Year(string text)
        {
            var match = Regex.Match(text ?? "", @"^\s*([12][0-9]{3})(?:\D|$)");
            return match.Success ? Int32.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        }

        static string Normalize(string value)
        {
            var text = value.Normalize(NormalizationForm.FormKD).ToLowerInvariant().Replace("&", " and ");
            // Ignore accents in Latin transliterations, preserving distinctions such as voiced kana.
            text = Regex.Replace(text, @"([a-z])\p{Mn}+", "$1");
            return Regex.Replace(text.Replace("'", "").Replace("’", ""), @"[^\p{L}\p{M}\p{Nd}]+", " ").Trim();
        }

        static string[] Names(Title title)
        {
            return new[] { title.Name, title.AnimeSearchTitle, title.OriginalTitle }
                .Where(name => !String.IsNullOrWhiteSpace(name)).Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        static int Season(Title title)
        {
            var seasons = Names(title).Select(name => SeasonEnd.Match(name)).Where(m => m.Success)
                .Select(m => Int32.Parse(m.Groups[1].Value + m.Groups[2].Value, CultureInfo.InvariantCulture)).Distinct().ToArray();
            return seasons.Length > 1 ? -1 : seasons.FirstOrDefault();
        }

        internal static string[] Queries(Title wanted)
        {
            var names = Names(wanted);
            if (!wanted.Anime || wanted.Type != "series") return names;
            return names.Concat(names.Select(name => SeasonEnd.Replace(name, "").Trim()))
                .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        // A shared ID is authoritative. A conflicting second ID must never fall through to title matching.
        static int Identity(Title wanted, Title item)
        {
            var imdb = Imdb(wanted);
            bool hasImdb = imdb != null && Imdb(item) != null;
            bool hasTmdb = Regex.IsMatch(wanted.Tmdb ?? "", @"\A[1-9][0-9]*\z") &&
                Regex.IsMatch(item.Tmdb ?? "", @"\A[1-9][0-9]*\z");
            if ((hasImdb && imdb != Imdb(item)) || (hasTmdb && wanted.Tmdb != item.Tmdb)) return -1;
            return hasImdb || hasTmdb ? 1 : 0;
        }

        internal static Title Find(Title wanted, IEnumerable<Title> candidates)
        {
            var items = candidates.Where(item => item.Type == wanted.Type && Identity(wanted, item) >= 0)
                .GroupBy(item => item.Key).Select(group => group.First()).ToArray();
            var exact = items.Where(item => Identity(wanted, item) == 1).ToArray();
            if (exact.Length != 0) return exact.All(item => Identity(exact[0], item) >= 0) ? exact[0] : null;
            var year = Year(wanted.Year);
            if (year == 0) return null;
            var names = new HashSet<string>(Queries(wanted).Select(Normalize).Where(name => name.Length > 0));
            bool laterSeason = wanted.Anime && wanted.Type == "series" && Season(wanted) > 1;
            var possible = items.Where(item => Names(item).Select(Normalize).Any(names.Contains) &&
                (Year(item.Year) == year || (laterSeason && Year(item.Year) > 0 && Year(item.Year) < year))).ToArray();
            return possible.Length == 1 ? possible[0] : null;
        }

        internal static Episode EpisodeFor(Title wanted, Episode selected, Title matched, IEnumerable<Episode> episodes)
        {
            int season = selected.Season;
            int marker = wanted.Anime ? Season(wanted) : 0;
            if (marker < 0 || selected.Number <= 0 || season < 0) return null;
            if (marker > 0)
            {
                if (season != 1 && season != marker) return null;
                var onServer = Season(matched);
                if (onServer != 0 && onServer != marker) return null;
                // A separately cataloged season can have its own season 1. A combined series must use the explicit number.
                bool separate = onServer == marker && Year(wanted.Year) != 0 && Year(wanted.Year) == Year(matched.Year);
                season = separate && !episodes.Any(item => item.Season == marker) ? selected.Season : marker;
            }
            var rows = episodes.Where(item => item.Season == season).ToArray();
            if (marker > 0 && Identity(wanted, matched) == 0)
            {
                // Never use a remake or a different year's season just because its show name matches.
                var premiereYears = rows.Where(item => item.Number == 1).Select(item => Year(item.Year))
                    .Where(year => year != 0).Distinct().ToArray();
                if (premiereYears.Length > 1) return null;
                int release = premiereYears.FirstOrDefault();
                if (release == 0) release = rows.Where(item => item.Number == selected.Number)
                    .Select(item => Year(item.Year)).FirstOrDefault(year => year != 0);
                if ((release == 0 ? Year(matched.Year) : release) != Year(wanted.Year)) return null;
            }
            var results = rows.Where(item => item.Number == selected.Number).GroupBy(item => item.Id).ToArray();
            return results.Length == 1 ? results[0].First() : null;
        }
    }
}
