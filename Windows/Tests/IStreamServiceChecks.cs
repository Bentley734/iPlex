// Run with run-istream-checks.ps1. Both HTTP clients use in-process fixtures.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace IStream.Windows
{
    internal static class IStreamServiceChecks
    {
        sealed class Fixture : HttpMessageHandler
        {
            internal Func<HttpRequestMessage, object> Reply;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var result = Reply(request);
                var content = result is byte[] ? (HttpContent)new ByteArrayContent((byte[])result)
                    : new StringContent(new JavaScriptSerializer().Serialize(result));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
            }
        }

        static int passed;
        static readonly CancellationToken Token = CancellationToken.None;

        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
            passed++;
        }

        static void Main()
        {
            var folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var web = new Fixture();
                var secure = new Fixture();
                using (var network = new Network(web, secure))
                {
                    var library = new LocalLibrary(folder);
                    var show = CatalogChecks(network, web).GetAwaiter().GetResult();
                    SourceChecks(network, web, show).GetAwaiter().GetResult();
                    LibraryChecks(network, web, folder, library, show).GetAwaiter().GetResult();
                    MatchChecks();
                    PlexChecks().GetAwaiter().GetResult();
                }
                Console.WriteLine("Passed {0} offline iStream service checks.", passed);
            }
            finally { Directory.Delete(folder, true); }
        }

        static async Task<Title> CatalogChecks(Network network, Fixture web)
        {
            var catalog = new Catalog(network);
            var series = new { id = "tt0001234", type = "series", name = "Test Show",
                year = 2024, original_title = "Original", tmdb_id = "123", videos = new[] {
                new { id = "special", season = 0, episode = 1 }, new { id = "regular", season = 2, episode = 1 } } };
            web.Reply = request =>
            {
                Check(request.RequestUri.AbsoluteUri.Contains("/search=One%20%26%20Two.json"), "Search query was not escaped.");
                return new { metas = new object[] { series, new { id = "" } } };
            };
            var results = await catalog.Browse("series", "One & Two", "", Token);
            Check(results.Length == 1 && results[0].Name == series.name, "Invalid catalog entry was retained.");
            web.Reply = request => new { meta = series };
            var show = await catalog.Details(results[0], Token);
            Check(show.OriginalTitle == "Original" && show.Year == "2024" && show.Tmdb == "123", "Missing alternate catalog fields.");
            Check(show.Episodes.Length == 2 && show.Episodes[0].Id == "regular", "Specials should follow regular episodes.");

            var anime = new AnimeCatalog(network);
            var media = new { id = 44, title = new { english = "A & B" }, countryOfOrigin = "JP", format = "TV",
                description = "First<br/>Second", episodes = 12, nextAiringEpisode = new { episode = 5 } };
            web.Reply = request =>
            {
                Check(request.Method == HttpMethod.Post && request.Content.ReadAsStringAsync().Result.Contains("\"page\":2"),
                    "Incorrect anime page request.");
                return new { data = new { Page = new { pageInfo = new { hasNextPage = true }, media = new[] { media } } } };
            };
            var page = await anime.Browse("Test", 2, Token);
            Check(page.Item2 && page.Item1.Single().Episodes.Length == 0, "Incorrect anime browse result.");
            web.Reply = request => new { data = new { Media = media } };
            var title = await anime.Details(page.Item1[0], Token);
            Check(title.Episodes.Length == 4 && title.AnimeOriginalLanguage == "ja", "Incorrect aired episode count or audio language.");
            Check(title.Summary == "First\nSecond", "Anime summary should be plain text.");
            var sites = AnimeCatalog.Sites;
            Check(sites.Any(site => site.adapter == null) && sites.All(site => site.Link(title).Scheme == "https"),
                "Missing website links in the embedded anime catalog.");
            var options = new Preferences();
            options.DisabledAnimeSites.AddRange(sites.Where(site => site.adapter != null).Select(site => site.id));
            Check(!anime.Streams(title, title.Episodes[0], options, Token).Any(), "Website-only entries started a stream request.");
            return show;
        }

        static async Task SourceChecks(Network network, Fixture web, Title show)
        {
            var sources = new StreamSources(network);
            var options = new Preferences { Language = "en", IncludeUnknown = false, AutoPlayHighestQuality = true };
            options.DisabledSources.AddRange(StreamSources.Names);
            Check(!sources.Requests(show, show.Episodes[0], options, Token).Any(), "A disabled provider was queried.");
            web.Reply = request =>
            {
                if (request.RequestUri.AbsolutePath.EndsWith("manifest.json"))
                    return new { name = "Fixture", resources = new[] { new { name = "stream" } } };
                Check(Uri.UnescapeDataString(request.RequestUri.AbsolutePath).EndsWith("/series/tt0001234:2:1.json"),
                    "Incorrect add-on episode ID.");
                return new { streams = new[] {
                    new { title = "English 720p", url = "https://fixture.invalid/media.mp4" },
                    new { title = "Spanish 1080p", url = "https://fixture.invalid/media.m3u8" },
                    new { title = "Invalid", url = "file:///invalid" } } };
            };
            var manifest = await sources.ValidateAddon("stremio://fixture.invalid/manifest.json", Token);
            options.Addons.Add(manifest.AbsoluteUri);
            var rows = await sources.Requests(show, show.Episodes[0], options, Token).Single();
            Check(rows.Length == 2 && rows[0].Downloadable && !rows[1].Downloadable, "Invalid add-on URL or download type.");
            Check(AudioPreferences.Accepts(rows[0], options) && !AudioPreferences.Accepts(rows[1], options), "Audio filter failed.");
            Check(VideoQuality.Ordered(rows).First() == rows[1], "Expected highest quality first.");
            Check((await StreamSources.Optional(() => { throw new IOException(); }, Token)).Length == 0, "Provider error escaped.");
            var cancelled = new CancellationToken(true);
            try
            {
                await StreamSources.Optional(() => { throw new OperationCanceledException(cancelled); }, cancelled);
                Check(false, "Provider swallowed cancellation.");
            }
            catch (OperationCanceledException ex) { Check(ex.CancellationToken == cancelled, "Cancellation token changed."); }
        }

        static async Task LibraryChecks(Network network, Fixture web, string folder, LocalLibrary library, Title show)
        {
            var legacyPath = Path.Combine(folder, "legacy");
            Directory.CreateDirectory(legacyPath);
            File.WriteAllText(Path.Combine(legacyPath, "library.json"),
                new JavaScriptSerializer().Serialize(new { Language = "ja", PlexServer = "old", MovieLibrary = "7" }));
            var legacy = new LocalLibrary(legacyPath);
            legacy.Save();
            Check(legacy.Values.Language == "ja" && !File.ReadAllText(Path.Combine(legacyPath, "library.json")).Contains("PlexServer"),
                "Legacy independent connection options should be ignored while keeping preferences.");
            var episode = show.Episodes[0];
            library.Values.Watchlist.Add(show);
            library.Record(show, episode, 4.9, false);
            Check(library.Position(show, episode) == 0, "A short accidental start created history.");
            library.Record(show, episode, 111, false);
            var reopened = new LocalLibrary(folder);
            Check(reopened.Values.Watchlist.Single().Key == show.Key && reopened.Position(show, episode) == 111,
                "Watchlist or history lost on reopen.");
            Check(reopened.Position(show, show.Episodes[1]) == 0, "Another episode inherited history.");
            Check(new LocalLibrary(Path.Combine(folder, "other")).Position(show, episode) == 0, "Another profile inherited history.");
            library.Record(show, episode, 200, true);
            Check(library.Position(show, episode) == 0, "Completed episode retained a resume position.");
            var source = new PlaybackSource { Name = "Fixture", Url = new Uri("https://fixture.invalid/video.mp4") };
            web.Reply = request => Encoding.ASCII.GetBytes("1234ftyp12345678");
            await library.Download(show, episode, source, network, Token);
            Check(library.DownloadedSource(library.Values.Downloads.Single()).Url.IsFile, "Downloaded file unavailable.");
            web.Reply = request => Encoding.ASCII.GetBytes("Not a video file");
            try
            {
                await library.Download(show, episode, source, network, Token);
                Check(false, "Invalid media was accepted.");
            }
            catch (InvalidDataException)
            {
                Check(library.Values.Downloads.Count == 1 && !Directory.EnumerateFiles(Path.Combine(folder, "Downloads"), "*.part").Any(),
                    "Invalid download left a partial file or an extra library entry.");
            }
        }

        static void MatchChecks()
        {
            var movie = new Title { Type = "movie", Id = "tt0001234", Tmdb = "123", Name = "Moon: Rise", Year = "2024" };
            var exact = new Title { Type = "movie", Id = "10", Imdb = movie.Id, Name = "Localized" };
            var fallback = new Title { Type = "movie", Id = "11", Name = "Moon Rise", Year = movie.Year };
            var remake = new Title { Type = "movie", Id = "12", Name = fallback.Name, Year = "1997" };
            var conflict = new Title { Type = "movie", Id = "13", Imdb = movie.Id, Tmdb = "456", Name = movie.Name, Year = movie.Year };
            var series = new Title { Type = "series", Id = "14", Name = movie.Name, Tmdb = movie.Tmdb, Year = movie.Year };
            Check(PlexMatch.Find(movie, new[] { fallback, exact }) == exact, "IMDb ID should outrank title matching.");
            Check(PlexMatch.Find(movie, new[] { conflict, series, remake }) == null, "Conflicting IDs, type or remake were accepted.");
            Check(PlexMatch.Find(movie, new[] { fallback, remake, fallback }) == fallback, "Title normalization or duplicate search failed.");
            remake.Year = movie.Year;
            Check(PlexMatch.Find(movie, new[] { fallback, remake }) == null, "Ambiguous titles should be skipped.");
            movie.Year = "";
            Check(PlexMatch.Find(movie, new[] { fallback }) == null, "Name alone is not enough.");
            exact.Imdb = null;
            exact.Tmdb = movie.Tmdb;
            Check(PlexMatch.Find(movie, new[] { exact }) == exact, "TMDB ID match failed.");

            var tv = new Title { Type = "series", Name = "Moon Rise", Year = "2024–2026" };
            var episode = new Episode { Season = 2, Number = 3 };
            var other = new Episode { Id = "20", Season = 1, Number = 3 };
            var right = new Episode { Id = "21", Season = 2, Number = 3 };
            Check(PlexMatch.Find(tv, new[] { series }) == series, "Series release range lost the premiere year.");
            Check(PlexMatch.EpisodeFor(tv, episode, series, new[] { other, right }) == right, "Wrong TV season.");
            Check(PlexMatch.EpisodeFor(tv, episode, series, new[] { other }) == null, "Substituted another season.");
            Check(PlexMatch.EpisodeFor(tv, episode, series, new[] { right, new Episode { Id = "22", Season = 2, Number = 3 } }) == null,
                "Ambiguous episode was accepted.");

            var anime = new Title { Anime = true, Type = "series", Name = "Orbit Season 2", AnimeSearchTitle = "Kido 2nd Season", Year = "2026" };
            var combined = new Title { Id = "30", Type = "series", Name = "Localized", OriginalTitle = "Kid\u014D", Year = "2023" };
            var premiere = new Episode { Id = "31", Season = 2, Number = 1, Year = "2026-01-03" };
            var selected = new Episode { Season = 1, Number = 3 };
            Check(PlexMatch.Queries(anime).Contains("Orbit") && PlexMatch.Queries(anime).Contains("Kido"), "Missing anime aliases.");
            Check(PlexMatch.Find(anime, new[] { combined }) == combined, "Romaji and original title did not match.");
            Check(PlexMatch.EpisodeFor(anime, selected, combined, new[] { other, premiere, right }) == right, "Explicit anime season ignored.");
            premiere.Year = "2025";
            Check(PlexMatch.EpisodeFor(anime, selected, combined, new[] { other, premiere, right }) == null, "Wrong anime season year.");
            Check(PlexMatch.EpisodeFor(anime, selected, combined, new[] { other }) == null, "Anime silently fell back to season one.");
            right.Year = "2026";
            Check(PlexMatch.EpisodeFor(anime, selected, combined, new[] { right }) == right, "Year-safe partial anime library failed.");
            var standalone = new Title { Id = "32", Type = "series", Name = anime.Name, Year = anime.Year };
            Check(PlexMatch.EpisodeFor(anime, selected, standalone, new[] { other }) == other, "Standalone season failed.");
            Check(PlexMatch.EpisodeFor(anime, selected, standalone, new[] { other, right }) == right,
                "Explicit season should win over a separate listing fallback.");
            anime.Type = "movie";
            Check(PlexMatch.Find(anime, new[] { combined, new Title { Id = "33", Type = "movie", Name = "Kido", Year = anime.Year } }) == null,
                "A standalone anime movie lost part of its title.");
        }

        static async Task PlexChecks()
        {
            var show = new { ratingKey = "1", type = "show", librarySectionID = "3", title = "Moon", year = 2020,
                Guid = new[] { new { id = "imdb://tt0001234" }, new { id = "tmdb://123" } } };
            var movie = new { ratingKey = "5", type = "movie", originalTitle = "Hikari", title = "Light", year = 2022 };
            var media = new { container = "mp4", videoResolution = "1080", Part = new[] { new {
                key = "/library/parts/1/a.mp4", Stream = new[] { new { streamType = 2, languageCode = "eng" } } } } };
            var invalid = new { Part = new[] { new { key = "/library/parts/1/%2e%2e/file.mp4" } } };
            var responseId = "2";
            Func<string, CancellationToken, Task<IDictionary<string, object>>> container = (path, token) =>
            {
                object[] rows;
                switch (path.Split('?')[0])
                {
                    case "/library/sections/3/all": case "/library/metadata/1":
                        rows = new object[] { show, new { ratingKey = "999", type = "show", librarySectionID = "4" },
                            new { ratingKey = "../bad", type = "show" } };
                        break;
                    case "/library/sections/4/all": rows = new object[] { movie }; break;
                    case "/library/metadata/1/allLeaves":
                        rows = new object[] {
                            new { ratingKey = "2", grandparentRatingKey = "1", index = 3, parentIndex = 1 },
                            new { ratingKey = "3", grandparentRatingKey = "999", index = 3, parentIndex = 1 } };
                        break;
                    case "/library/metadata/2":
                        rows = new object[] { new { ratingKey = responseId, grandparentRatingKey = "1", type = "episode",
                            Media = new object[] { media, invalid } } };
                        break;
                    case "/library/metadata/5": rows = new object[] { new { ratingKey = "5", type = "movie", Media = new[] { media } } }; break;
                    default: throw new Exception("Unexpected Plex request " + path);
                }
                var json = new JavaScriptSerializer();
                return Task.FromResult((IDictionary<string, object>)json.DeserializeObject(json.Serialize(new { Metadata = rows })));
            };
            Func<string, Uri> partUri = key => new Uri("https://fixture.invalid" + key);
            var tv = (await PlexClient.LinkedBrowse("series", "Moon", 0, "one", "3", container, Token)).Single();
            Check(tv.Imdb == "tt0001234" && tv.Tmdb == "123" && tv.PlexServer == "one", "Incorrect linked title mapping.");
            var details = await PlexClient.LinkedDetails(tv, container, Token);
            Check(details.Episodes.Single().Id == "2", "Episode from another series was retained.");
            var wanted = new Title { Type = "series", Name = "Moon", Id = "tt0001234" };
            var selected = new Episode { Season = 1, Number = 3 };
            var linked = (await PlexClient.LinkedStreams(wanted, selected, "one", new[] { "3" }, container, partUri, Token)).Single();
            Check(linked.IsPlex && linked.Languages.Single() == "en" && linked.Detail == "1080p", "Incorrect Plex source.");
            Check(linked.PlexLibraryId == "3" && Network.Text(linked.PlexMetadata, "ratingKey") == "2", "Missing sync metadata.");
            var lower = new PlaybackSource { IsPlex = true, Detail = "480p" };
            var addon = new PlaybackSource { Name = "Plex", Detail = "4K" };
            var preferences = new Preferences { Language = "de" };
            Check(AudioPreferences.Accepts(linked, preferences) && !AudioPreferences.Accepts(addon, preferences), "Untrusted language bypass.");
            Check(VideoQuality.Ordered(new[] { addon, lower, linked }).SequenceEqual(new[] { linked, lower, addon }),
                "Linked Plex streams should rank first, then by resolution.");
            responseId = "999";
            Check(!(await PlexClient.LinkedStreams(tv, details.Episodes[0], "one", new[] { "3" }, container, partUri, Token)).Any(),
                "Different episode rating key was accepted.");
            var anime = new Title { Anime = true, Type = "movie", Name = "Other", AnimeSearchTitle = "Hikari", Year = "2022" };
            var film = (await PlexClient.LinkedStreams(anime, null, "one", new[] { "4" }, container, partUri, Token)).Single();
            Check(film.PlexLibraryId == "4" && Network.Text(film.PlexMetadata, "type") == "movie", "Standalone anime movie failed.");
        }
    }
}
