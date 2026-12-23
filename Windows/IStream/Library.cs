using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace IStream.Windows
{
    internal sealed class Title
    {
        public string Id { get; set; }
        public string Type { get; set; }
        public string Name { get; set; }
        public string Year { get; set; }
        public string OriginalTitle { get; set; }
        internal string PlexSection;
        public string Summary { get; set; }
        public string Poster { get; set; }
        public string Imdb { get; set; }
        public string Tmdb { get; set; }
        public string PlexServer { get; set; }
        public bool Anime { get; set; }
        public string AnimeSearchTitle { get; set; }
        public string AnimeOriginalLanguage { get; set; }
        public Episode[] Episodes { get; set; }
        public string Key { get { return (Anime ? "anime" : PlexServer ?? "discover") + "/" + Type + "/" + Id; } }
        public override string ToString() { return Name; }
    }

    internal sealed class Episode
    {
        public string Id { get; set; }
        public int Season { get; set; }
        public int Number { get; set; }
        internal string Year;
        public string Name { get; set; }
        public override string ToString() { return "S" + Season + " · E" + Number + " — " + Name; }
    }

    internal sealed class PlaybackSource
    {
        internal string Name, Detail, Referer, FileExtension;
        internal Uri Url;
        internal bool IsPlex;
        internal string PlexLibraryId;
        internal IDictionary<string, object> PlexMetadata;
        internal string[] Languages = new string[0];
        internal bool Downloadable
        {
            get
            {
                return Url.Scheme == "https" && new[] { ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".mpg", ".mpeg" }
                    .Contains(FileExtension ?? Path.GetExtension(Url.AbsolutePath), StringComparer.OrdinalIgnoreCase);
            }
        }
        public override string ToString()
        {
            return Name + "  ·  " + Detail + "  ·  " +
                (Languages.Length == 0 ? "Audio unknown" : String.Join(", ", Languages.Select(AudioPreferences.Label)));
        }
    }

    internal sealed class WatchRecord
    {
        public Title Title { get; set; }
        public Episode Episode { get; set; }
        public double Seconds { get; set; }
        public DateTime Updated { get; set; }
    }

    internal sealed class SavedVideo
    {
        public Title Title { get; set; }
        public Episode Episode { get; set; }
        public string Name { get; set; }
        public string File { get; set; }
        public string[] Languages { get; set; }
        public override string ToString() { return Title.Name + (Episode == null ? "" : " · " + Episode) + "  ·  " + Name; }
    }

    internal sealed class Preferences
    {
        public string Language = "all";
        public bool IncludeUnknown;
        public bool ShowCategories = true;
        public bool AutoPlayHighestQuality;
        public string MovieCategory = "All Movies";
        public List<string> Addons = new List<string>();
        public List<string> DisabledAnimeSites = new List<string>();
        public List<string> DisabledSources = new List<string>();
        public List<Title> Watchlist = new List<Title>();
        public List<WatchRecord> History = new List<WatchRecord>();
        public List<SavedVideo> Downloads = new List<SavedVideo>();
    }

    internal sealed class LocalLibrary
    {
        readonly string folder;
        readonly string settings;
        internal readonly Preferences Values;

        internal LocalLibrary(string folder)
        {
            this.folder = folder;
            Directory.CreateDirectory(folder);
            settings = Path.Combine(folder, "library.json");
            try
            {
                if (File.Exists(settings)) Values = new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(settings));
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            if (Values == null) Values = new Preferences();
        }

        internal void Save()
        {
            var temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(Values), Encoding.UTF8);
                if (File.Exists(settings)) File.Replace(temporary, settings, null);
                else File.Move(temporary, settings);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        internal double Position(Title title, Episode episode)
        {
            var found = Values.History.FirstOrDefault(row => row.Title.Key == title.Key && SameEpisode(row.Episode, episode));
            return found == null ? 0 : found.Seconds;
        }

        internal void Record(Title title, Episode episode, double seconds, bool completed)
        {
            if (seconds < 5 && !completed) return;
            Values.History.RemoveAll(row => row.Title.Key == title.Key && SameEpisode(row.Episode, episode));
            if (!completed) Values.History.Insert(0, new WatchRecord { Title = title, Episode = episode, Seconds = seconds, Updated = DateTime.UtcNow });
            if (Values.History.Count > 100) Values.History.RemoveRange(100, Values.History.Count - 100);
            Save();
        }

        static bool SameEpisode(Episode first, Episode second) { return (first == null ? null : first.Id) == (second == null ? null : second.Id); }

        internal string VideoPath(SavedVideo item)
        {
            return Path.Combine(folder, "Downloads", Path.GetFileName(item.File));
        }

        internal PlaybackSource DownloadedSource(SavedVideo item)
        {
            var path = VideoPath(item);
            return !File.Exists(path) ? null : new PlaybackSource
            {
                Url = new Uri(path), Name = item.Name, Detail = "Downloaded",
                Languages = item.Languages ?? Array.Empty<string>()
            };
        }

        static bool HasVideoHeader(string path, string extension)
        {
            var bytes = new byte[16];
            using (var input = File.OpenRead(path))
                if (input.Read(bytes, 0, bytes.Length) < 12) return false;
            switch (extension.ToLowerInvariant())
            {
                case ".mkv": case ".webm": return bytes.Take(4).SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 });
                case ".avi": return Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "AVI ";
                case ".mpg": case ".mpeg": return bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 1 && (bytes[3] == 0xba || bytes[3] == 0xb3);
                default: return new[] { "ftyp", "moov", "mdat", "wide", "free", "skip", "pnot" }
                    .Contains(Encoding.ASCII.GetString(bytes, 4, 4));
            }
        }

        internal async Task Download(Title title, Episode episode, PlaybackSource source, Network network, CancellationToken cancellation)
        {
            if (!source.Downloadable) throw new InvalidOperationException("This source is only available for streaming.");
            var item = new SavedVideo { Title = title, Episode = episode, Name = source.Name, Languages = source.Languages,
                File = Guid.NewGuid().ToString("N") + (source.FileExtension ?? Path.GetExtension(source.Url.AbsolutePath)) };
            var destination = VideoPath(item);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            var part = destination + ".part";
            try
            {
                await network.Download(source, part, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (!HasVideoHeader(part, Path.GetExtension(destination))) throw new InvalidDataException("The source did not return a video file.");
                File.Move(part, destination);
                Values.Downloads.Insert(0, item);
                try { Save(); }
                catch { Values.Downloads.Remove(item); File.Delete(destination); throw; }
            }
            finally { if (File.Exists(part)) File.Delete(part); }
        }
    }
}
