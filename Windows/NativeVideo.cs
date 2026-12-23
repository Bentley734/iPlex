using System;
using System.Drawing;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace MusicRoom
{
    internal sealed class NativeVideoRuntime
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr New(int count, IntPtr args);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Release(IntPtr item);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr CreatePlayer(IntPtr instance);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr CreateMedia(IntPtr instance, IntPtr url);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void SetPointer(IntPtr player, IntPtr value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int IntValue(IntPtr player);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate long LongValue(IntPtr player);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int SetInt(IntPtr player, int value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void SetLong(IntPtr player, long value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint GetTracks(IntPtr media, out IntPtr tracks);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void ReleaseTracks(IntPtr tracks, uint count);
        readonly GetTracks getTracks;
        readonly ReleaseTracks releaseTracks;
        readonly CreatePlayer getMedia;
        readonly IntValue videoTrack;

        internal readonly New Create;
        internal readonly Release ReleaseInstance, ReleasePlayer, ReleaseMedia, Pause, Stop;
        internal readonly CreatePlayer Player;
        internal readonly CreateMedia Media, LocalMedia;
        internal readonly SetPointer SetMedia, Window, AddOption;
        internal readonly IntValue Play, State, Seekable, SubtitleCount, Subtitle, VideoOutputs;
        internal readonly SetInt SetSubtitle, SetVolume, SetAudio;
        internal readonly IntValue Audio, AudioCount;
        internal readonly IntValue Volume;
        readonly CreatePlayer subtitleDescriptions, audioDescriptions;
        readonly Release releaseDescriptions;

        [StructLayout(LayoutKind.Sequential)]
        struct TrackDescription
        {
            internal int Id;
            internal IntPtr Name, Next;
        }

        internal sealed class Track
        {
            internal readonly int Id;
            readonly string name;
            internal Track(int id, string name) { Id = id; this.name = name; }
            public override string ToString() { return name; }
        }
        internal readonly LongValue Time, Length;
        internal readonly SetLong Seek;
        static readonly Lazy<NativeVideoRuntime> shared = new Lazy<NativeVideoRuntime>(() => new NativeVideoRuntime());

        internal static NativeVideoRuntime Load()
        {
            return shared.Value;
        }

        NativeVideoRuntime()
        {
            string architecture = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE");
            string arch = IntPtr.Size == 4 ? "x86" :
                String.Equals(architecture, "ARM64", StringComparison.OrdinalIgnoreCase) ? "arm64" : "x64";
            string root = Extract(arch);
            Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", Path.Combine(root, "plugins"));
            // Search the DLL's own directory and Windows system directories for native dependencies.
            var module = LoadLibraryEx(Path.Combine(root, "libvlc.dll"), IntPtr.Zero, 0x0100 | 0x0800);
            if (module == IntPtr.Zero) throw new InvalidOperationException("Couldn’t load the native video engine.");
            Create = Bind<New>(module, "libvlc_new");
            ReleaseInstance = Bind<Release>(module, "libvlc_release");
            Player = Bind<CreatePlayer>(module, "libvlc_media_player_new");
            ReleasePlayer = Bind<Release>(module, "libvlc_media_player_release");
            Media = Bind<CreateMedia>(module, "libvlc_media_new_location");
            LocalMedia = Bind<CreateMedia>(module, "libvlc_media_new_path");
            AddOption = Bind<SetPointer>(module, "libvlc_media_add_option");
            VideoOutputs = Bind<IntValue>(module, "libvlc_media_player_has_vout");
            ReleaseMedia = Bind<Release>(module, "libvlc_media_release");
            getMedia = Bind<CreatePlayer>(module, "libvlc_media_player_get_media");
            videoTrack = Bind<IntValue>(module, "libvlc_video_get_track");
            getTracks = Bind<GetTracks>(module, "libvlc_media_tracks_get");
            releaseTracks = Bind<ReleaseTracks>(module, "libvlc_media_tracks_release");
            SetMedia = Bind<SetPointer>(module, "libvlc_media_player_set_media");
            Window = Bind<SetPointer>(module, "libvlc_media_player_set_hwnd");
            Play = Bind<IntValue>(module, "libvlc_media_player_play");
            Pause = Bind<Release>(module, "libvlc_media_player_pause");
            Stop = Bind<Release>(module, "libvlc_media_player_stop");
            State = Bind<IntValue>(module, "libvlc_media_player_get_state");
            Seekable = Bind<IntValue>(module, "libvlc_media_player_is_seekable");
            Time = Bind<LongValue>(module, "libvlc_media_player_get_time");
            Length = Bind<LongValue>(module, "libvlc_media_player_get_length");
            Seek = Bind<SetLong>(module, "libvlc_media_player_set_time");
            Audio = Bind<IntValue>(module, "libvlc_audio_get_track");
            AudioCount = Bind<IntValue>(module, "libvlc_audio_get_track_count");
            SetAudio = Bind<SetInt>(module, "libvlc_audio_set_track");
            audioDescriptions = Bind<CreatePlayer>(module, "libvlc_audio_get_track_description");
            Subtitle = Bind<IntValue>(module, "libvlc_video_get_spu");
            SetSubtitle = Bind<SetInt>(module, "libvlc_video_set_spu");
            SetVolume = Bind<SetInt>(module, "libvlc_audio_set_volume");
            Volume = Bind<IntValue>(module, "libvlc_audio_get_volume");
            SubtitleCount = Bind<IntValue>(module, "libvlc_video_get_spu_count");
            subtitleDescriptions = Bind<CreatePlayer>(module, "libvlc_video_get_spu_description");
            releaseDescriptions = Bind<Release>(module, "libvlc_track_description_list_release");
        }

        // The libVLC 3 track list reports the visible raster, sample aspect ratio, and
        // rotation separately. The raw stored width and height alone can be misleading.
        [StructLayout(LayoutKind.Sequential)]
        struct MediaTrackInfo
        {
            internal uint Codec, OriginalCodec;
            internal int Id, Type, Profile, Level;
            internal IntPtr Details;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct VideoTrackInfo
        {
            internal uint Height, Width, SarNum, SarDen, FrameRateNum, FrameRateDen;
            internal int Orientation;
        }

        internal double DisplayAspect(IntPtr player)
        {
            if (player == IntPtr.Zero) return 0;
            var media = getMedia(player);
            if (media == IntPtr.Zero) return 0;
            IntPtr tracks = IntPtr.Zero;
            uint count = 0;
            try
            {
                int selected = videoTrack(player);
                count = getTracks(media, out tracks);
                double first = 0;
                for (int i = 0; i < count; i++)
                {
                    var ptr = Marshal.ReadIntPtr(tracks, i * IntPtr.Size);
                    if (ptr == IntPtr.Zero) continue;
                    var track = Marshal.PtrToStructure<MediaTrackInfo>(ptr);
                    if (track.Type != 1 || track.Details == IntPtr.Zero) continue;
                    var video = Marshal.PtrToStructure<VideoTrackInfo>(track.Details);
                    if (video.Width == 0 || video.Height == 0) continue;
                    double ratio = (double)video.Width / video.Height;
                    if (video.SarNum > 0 && video.SarDen > 0) ratio *= (double)video.SarNum / video.SarDen;
                    if (video.Orientation >= 4 && video.Orientation <= 7) ratio = 1 / ratio;
                    if (track.Id == selected) return ratio;
                    if (first == 0) first = ratio;
                }
                return first;
            }
            finally
            {
                if (count != 0) releaseTracks(tracks, count);
                ReleaseMedia(media);
            }
        }

        internal List<Track> Subtitles(IntPtr player) { return Tracks(player, false); }

        internal List<Track> Tracks(IntPtr player, bool audio)
        {
            var tracks = new List<Track>();
            var first = audio ? audioDescriptions(player) : subtitleDescriptions(player);
            try
            {
                var cursor = first;
                for (int index = 0; cursor != IntPtr.Zero && index < 256; index++)
                {
                    var row = Marshal.PtrToStructure<TrackDescription>(cursor);
                    if (row.Id >= 0)
                    {
                        string name = ReadUtf8(row.Name);
                        tracks.Add(new Track(row.Id, name.Length == 0 ? "Track " + (index + 1) : name));
                    }
                    cursor = row.Next;
                }
            }
            finally { if (first != IntPtr.Zero) releaseDescriptions(first); }
            return tracks;
        }

        static string ReadUtf8(IntPtr address)
        {
            if (address == IntPtr.Zero) return "";
            int length = 0;
            while (length < 4096 && Marshal.ReadByte(address, length) != 0) length++;
            var bytes = new byte[length];
            Marshal.Copy(address, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        static T Bind<T>(IntPtr module, string name) where T : class
        {
            var symbol = GetProcAddress(module, name);
            if (symbol == IntPtr.Zero) throw new EntryPointNotFoundException(name);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(symbol, typeof(T));
        }

        static string Extract(string arch)
        {
            var assembly = Assembly.GetExecutingAssembly();
            using (var playback = assembly.GetManifestResourceStream("Desktop.VLC-" + arch + ".zip"))
            using (var audio = assembly.GetManifestResourceStream("Desktop.AudioCodec-" + arch + ".zip"))
            using (var sha = SHA256.Create())
            {
                if (playback == null || audio == null) throw new InvalidOperationException("A native playback package is missing.");
                // VLC scans its own plugins directory. A change to either archive needs a fresh cache.
                var hashes = new byte[64];
                sha.ComputeHash(playback).CopyTo(hashes, 0);
                sha.ComputeHash(audio).CopyTo(hashes, 32);
                string hash = BitConverter.ToString(sha.ComputeHash(hashes)).Replace("-", "");
                string parent = Path.Combine(DesktopBootstrap.Profile, "Runtime");
                string root = Path.Combine(parent, "VLC-" + hash);
                if (Directory.Exists(root)) return root;
                Directory.CreateDirectory(parent);
                // Keep staging paths short enough for .NET Framework on long Windows profiles.
                string temporary = Path.Combine(parent, "vlc-stage-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temporary);
                try
                {
                    playback.Position = audio.Position = 0;
                    foreach (var resource in new[] { playback, audio })
                    using (var archive = new ZipArchive(resource, ZipArchiveMode.Read))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            string path = Path.GetFullPath(Path.Combine(temporary, entry.FullName));
                            if (!path.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                                !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Invalid native video package path.");
                            Directory.CreateDirectory(Path.GetDirectoryName(path));
                            using (var input = entry.Open())
                            using (var output = File.Create(path)) input.CopyTo(output);
                        }
                    }
                    try { Directory.Move(temporary, root); }
                    catch (IOException) { if (!Directory.Exists(root)) throw; }
                }
                finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
                return root;
            }
        }

        internal IntPtr CreateInstance(params string[] flags)
        {
            var values = Array.ConvertAll(flags, NativeVideoRuntime.Utf8);
            IntPtr argv = Marshal.AllocHGlobal(values.Length * IntPtr.Size);
            try
            {
                Marshal.Copy(values, 0, argv, values.Length);
                return Create(values.Length, argv);
            }
            finally
            {
                Marshal.FreeHGlobal(argv);
                foreach (var value in values) Marshal.FreeHGlobal(value);
            }
        }

        internal static IntPtr Utf8(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value + "\0");
            var address = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, address, bytes.Length);
            return address;
        }
    }

    internal sealed class NativeVideoWindow : UserControl
    {
        readonly Uri source;
        readonly Action<string, double> completion;
        readonly double startAt;
        readonly bool advanceOnEnd, automaticSubtitles;
        readonly NativeVideoRuntime vlc;
        readonly VideoTransport controls = new VideoTransport();
        readonly Panel surface = new Panel { BackColor = Color.Black, Dock = DockStyle.Fill };
        readonly Timer activity = new Timer { Interval = 50 };
        readonly Stopwatch pointerIdle = new Stopwatch();
        readonly ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true };
        readonly bool hasVersions;
        bool subtitleDefaultApplied, wasPlaying, reportSeek;
        Func<string, string> identifyLanguage;
        string audioLanguage, spokenLanguage;
        Uri referrer;
        int lastAudioCount = -1, lastCaptionCount = -1;
        bool audioChosen, captionChosen;
        internal Action OnStopping { get; set; }
        internal Func<bool> BufferReadFailed { get; set; }
        bool hostHidden;
        internal bool IsStream { get { return identifyLanguage != null; } }
        int lastVolume = 100;
        Point lastPointer;
        Form host, pip;
        VideoPipGesture pipGesture;
        Action<bool> floatingChanged;
        VideoWindowPresentation presentation;
        Rectangle pipBounds;
        bool waitingForPipSize;
        internal bool IsFloating { get { return pip != null && pip.Visible; } }
        internal bool IsFullscreen { get { return presentation != null && presentation.Mode == VideoWindowMode.Fullscreen; } }
        readonly Timer clock = new Timer { Interval = 250 };
        IntPtr instance, player;
        DateTime deadline, nextReport;
        long position, duration;
        bool ready, stopping, startedAtPosition, endedReported;
        bool hasVideo, waitingForResume;
        string result = "closed";

        internal NativeVideoWindow(Uri source, string title, double startAt, bool advanceOnEnd, bool hasVersions,
                                   bool automaticSubtitles, Action<string, double> completion)
        {
            this.source = source;
            this.startAt = startAt;
            this.advanceOnEnd = advanceOnEnd;
            this.automaticSubtitles = automaticSubtitles;
            this.completion = completion;
            vlc = NativeVideoRuntime.Load();
            this.hasVersions = hasVersions;
            Dock = DockStyle.Fill;
            BackColor = Color.Black;
            Controls.Add(surface);
            Controls.Add(controls);
            controls.BringToFront();
            controls.Title.Text = title;
            controls.HasOptions = !source.IsFile || hasVersions;
            controls.Play.Click += delegate { TogglePlayback(); };
            controls.Back.Click += delegate { EndPlayback(); };
            controls.Previous.Click += delegate { SetPosition(position - 10000); };
            controls.Next.Click += delegate { SetPosition(position + 10000); };
            controls.Full.Click += delegate { ToggleFullscreen(); };
            controls.Pip.Click += delegate { SetFloating(!IsFloating); };
            controls.Captions.Click += delegate { ShowOptions(true); };
            controls.Options.Click += delegate { ShowOptions(false); };
            controls.Mute.Click += delegate { ToggleMute(); };
            controls.Volume.Preview += SetVolume;
            controls.Timeline.Preview += value => ShowTime(duration * value / 10000);
            controls.Timeline.Commit += value => SetPosition(duration * value / 10000);
            menu.Closed += delegate { Reveal(); };
            foreach (Control child in controls.Controls)
                child.GotFocus += delegate { Reveal(); };
            clock.Tick += delegate { Poll(); };
            activity.Tick += delegate { CheckIdle(); };
            Resize += delegate { LayoutTransport(); };
        }

        internal void ConfigureStream(Uri referer, string language, string spoken, Func<string, string> identify)
        {
            referrer = referer;
            audioLanguage = language;
            spokenLanguage = spoken;
            identifyLanguage = identify;
            controls.HasOptions = true;
            controls.Options.AccessibleName = "Audio tracks";
        }

        // Tracks may arrive after playback starts. Never override a manual selection.
        void ApplyStreamLanguages(int captions)
        {
            int audio = vlc.AudioCount(player);
            if (audio == lastAudioCount && captions == lastCaptionCount) return;
            lastAudioCount = audio;
            lastCaptionCount = captions;
            var tracks = vlc.Tracks(player, true);
            int current = vlc.Audio(player);
            if (!audioChosen && audioLanguage != null && tracks.Count > 1)
            {
                var wanted = tracks.Find(row => identifyLanguage(row.ToString()) == audioLanguage);
                if (wanted != null && current != wanted.Id && vlc.SetAudio(player, wanted.Id) == 0)
                    current = wanted.Id;
            }
            if (captionChosen || captions <= 0) return;
            var active = tracks.Find(row => row.Id == current);
            string spoken = active == null ? null : identifyLanguage(active.ToString());
            if (spoken == null && tracks.Count <= 1) spoken = spokenLanguage;
            string preferred = audioLanguage ?? "en";
            var translation = spoken == null || spoken == preferred ? null :
                vlc.Subtitles(player).Find(row => identifyLanguage(row.ToString()) == preferred);
            int selected = translation == null ? -1 : translation.Id;
            if (vlc.Subtitle(player) != selected) vlc.SetSubtitle(player, selected);
        }

        internal void PlayIn(Form parent, Action<bool> onFloating)
        {
            host = parent;
            floatingChanged = onFloating;
            presentation = new VideoWindowPresentation(host);
            host.Controls.Add(this);
            BringToFront();
            Focus();
            LayoutTransport();
            Reveal();
            activity.Start();
            Start();
        }

        internal void SetOLED(bool oled)
        {
            controls.BackColor = oled ? Color.Black : Color.FromArgb(19,23,31);
            controls.Invalidate(true);
        }

        void LayoutTransport()
        {
            int unit = Math.Max(24, Math.Min(40 * DeviceDpi / 96, ClientSize.Width / 6));
            controls.Bounds = new Rectangle(0, ClientSize.Height - unit * 19 / 10, ClientSize.Width, unit * 19 / 10);
        }

        void Reveal()
        {
            if (stopping) return;
            lastPointer = Cursor.Position;
            pointerIdle.Restart();
            controls.Visible = true;
        }

        // The renderer has its own child HWND. WinForms MouseMove alone misses the picture.
        void CheckIdle()
        {
            Point cursor = Cursor.Position;
            bool over = ClientRectangle.Contains(PointToClient(cursor));
            if (menu.Visible || controls.Timeline.Capture || controls.Volume.Capture ||
                (over && (cursor != lastPointer || MouseButtons != MouseButtons.None))) Reveal();
            else if (controls.Visible && pointerIdle.ElapsedMilliseconds >= 2000) {
                if (controls.ContainsFocus) Focus();
                controls.Visible = false;
            }
            lastPointer = cursor;
        }

        void ShowOptions(bool captions)
        {
            if (stopping || player == IntPtr.Zero) return;
            menu.Items.Clear();
            if (captions || IsStream)
            {
                int current = captions ? vlc.Subtitle(player) : vlc.Audio(player);
                var choices = vlc.Tracks(player, !captions);
                if (captions) choices.Insert(0, new NativeVideoRuntime.Track(-1, "Subtitles Off"));
                else menu.Items.Add(choices.Count == 0 ? "No audio tracks" : "Audio tracks").Enabled = false;
                foreach (var choice in choices)
                {
                    int id = choice.Id;
                    var item = new ToolStripMenuItem(choice.ToString().Replace("&", "&&")) { Checked = current == id };
                    item.Click += delegate {
                        if (stopping) return;
                        if (captions) { captionChosen = true; vlc.SetSubtitle(player, id); }
                        else { audioChosen = true; vlc.SetAudio(player, id); lastAudioCount = -1; }
                    };
                    menu.Items.Add(item);
                }
            }
            else
            {
                if (hasVersions) menu.Items.Add("Versions…", null, delegate { result = "versions"; Close(); });
                if (!source.IsFile) menu.Items.Add("Compatibility Mode", null, delegate { result = "fallback"; Close(); });
            }
            var anchor = captions ? controls.Captions : controls.Options;
            menu.Show(anchor, new Point(anchor.Width,0), ToolStripDropDownDirection.AboveLeft);
        }

        void MediaOption(IntPtr media, string value)
        {
            IntPtr option = NativeVideoRuntime.Utf8(value);
            try { vlc.AddOption(media, option); }
            finally { Marshal.FreeHGlobal(option); }
        }

        void Start()
        {
            try
            {
                string[] flags = { "--quiet", "--no-interact", "--no-plugins-cache", "--no-video-title-show" };
                instance = vlc.CreateInstance(flags);
                if (instance == IntPtr.Zero) throw new InvalidOperationException();
                player = vlc.Player(instance);
                if (player == IntPtr.Zero) throw new InvalidOperationException();
                IntPtr url = NativeVideoRuntime.Utf8(source.AbsoluteUri);
                IntPtr media;
                try { media = vlc.Media(instance, url); }
                finally { Marshal.FreeHGlobal(url); }
                if (media == IntPtr.Zero) throw new InvalidOperationException();
                try
                {
                    if (IsStream && !source.IsFile)
                        MediaOption(media, OnStopping == null ? ":network-caching=15000" : ":network-caching=3000");
                    if (audioLanguage != null) MediaOption(media, ":audio-language=" + audioLanguage);
                    if (referrer != null) MediaOption(media, ":http-referrer=" + referrer.AbsoluteUri);
                    vlc.SetMedia(player, media);
                }
                finally { vlc.ReleaseMedia(media); }
                vlc.Window(player, surface.Handle);
                if (vlc.Play(player) != 0) throw new InvalidOperationException();
                deadline = DateTime.UtcNow.AddSeconds(30);
                nextReport = DateTime.UtcNow.AddSeconds(5);
                clock.Start();
            }
            catch (Exception) { result = "failed"; Close(); }
        }

        void Poll()
        {
            int state = vlc.State(player);
            // VLC can play just the audio or end immediately when no video decoder works.
            // Report a failed attempt so the caller can try the next version or Plex.
            hasVideo = hasVideo || vlc.VideoOutputs(player) > 0;
            ready = ready || state == 3 || state == 4;
            // A truncated local HTTP response can surface as Ended in VLC.
            // Keep the last real bookmark instead of marking the movie watched.
            bool interrupted = state == 6 && BufferReadFailed != null && BufferReadFailed() &&
                (duration <= 0 || position + 1500 < duration);
            if (interrupted || state == 7 || (!hasVideo && (state == 6 || DateTime.UtcNow >= deadline ||
                (startAt < 5 && state == 3 && vlc.Time(player) > 5000))))
            {
                result = "failed";
                Close();
                return;
            }
            if (waitingForPipSize && hasVideo && IsFloating)
            {
                double aspect = vlc.DisplayAspect(player);
                if (aspect > 0)
                {
                    VideoPipLayout.Apply(pip, Screen.FromControl(pip).WorkingArea, pip.Bounds, aspect, false);
                    waitingForPipSize = false;
                }
            }
            long time = vlc.Time(player);
            if (time >= 0) position = time;
            if (waitingForResume && time >= startAt * 1000 - 2000) waitingForResume = false;
            if (endedReported && state == 3) endedReported = false;
            duration = Math.Max(0, vlc.Length(player));
            if (state == 6 && duration > 0) position = duration;
            controls.Timeline.Enabled = duration > 0 && vlc.Seekable(player) != 0;
            if (ready && state != 6)
            {
                int count = vlc.SubtitleCount(player);
                controls.Captions.Enabled = count > 0;
                if (IsStream) ApplyStreamLanguages(count);
                else if (count > 0 && !subtitleDefaultApplied)
                {
                    if (!automaticSubtitles) vlc.SetSubtitle(player, -1);
                    subtitleDefaultApplied = true;
                }
                int volume = vlc.Volume(player);
                if (volume >= 0 && !controls.Volume.Capture)
                {
                    controls.Volume.Value = volume;
                    if (volume > 0) lastVolume = Math.Min(100,volume);
                    controls.Icon(controls.Mute,volume == 0 ? "mute" : "sound",volume == 0 ? "Unmute" : "Mute");
                }
            }
            if (!startedAtPosition && ready && controls.Timeline.Enabled)
            {
                startedAtPosition = true;
                if (startAt >= 5 && startAt * 1000 < duration)
                {
                    SetPosition((long)(startAt * 1000));
                    reportSeek = false;
                    waitingForResume = true;
                }
            }
            if (state == 6 && !endedReported)
            {
                endedReported = true;
                if (advanceOnEnd)
                {
                    result = "ended";
                    Close();
                    return;
                }
                completion("ended", 0);
            }
            else if (ready && hasVideo && !waitingForResume && !endedReported &&
                ((state == 4 && (wasPlaying || reportSeek)) || (state == 3 && (reportSeek || DateTime.UtcNow >= nextReport))) && (startedAtPosition || startAt < 5))
            {
                nextReport = DateTime.UtcNow.AddSeconds(5);
                reportSeek = false;
                completion(state == 4 ? "paused" : "progress", position / 1000.0);
            }
            wasPlaying = state == 3;
            if (!controls.Timeline.Capture)
            {
                controls.Timeline.Value = duration <= 0 ? 0 : (int)Math.Min(10000, position * 10000 / duration);
                ShowTime(position);
            }
            controls.Icon(controls.Play,state == 3 ? "pause" : "play",state == 3 ? "Pause" : "Play");
            controls.Play.Enabled = ready;
            controls.Previous.Enabled = controls.Next.Enabled = controls.Timeline.Enabled;
        }

        static string Format(long milliseconds)
        {
            var value = TimeSpan.FromMilliseconds(milliseconds);
            return value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"m\:ss");
        }

        void TogglePlayback()
        {
            if (!ready) return;
            if (vlc.State(player) == 3) vlc.Pause(player);
            else vlc.Play(player);
        }

        void ShowTime(long value)
        {
            controls.Elapsed.Text = ready ? Format(value) + " / " + Format(duration) : "Opening video…";
        }

        void SetVolume(int value)
        {
            if (player == IntPtr.Zero) return;
            value = Math.Min(100,Math.Max(0,value));
            if (vlc.SetVolume(player, value) < 0) return;
            if (value > 0) lastVolume = value;
            controls.Volume.Value = value;
            controls.Icon(controls.Mute, value == 0 ? "mute" : "sound", value == 0 ? "Unmute" : "Mute");
        }

        void ToggleMute() { SetVolume(controls.Volume.Value == 0 ? lastVolume : 0); }

        void SetPosition(long value)
        {
            if (!controls.Timeline.Enabled || stopping) return;
            position = Math.Max(0, Math.Min(duration, value));
            waitingForResume = false;
            reportSeek = true;
            vlc.Seek(player, position);
        }

        internal void ToggleFullscreen()
        {
            if (IsFloating) SetFloating(false);
            presentation.SetMode(IsFullscreen ? VideoWindowMode.Inline : VideoWindowMode.Fullscreen);
            controls.Icon(controls.Full, IsFullscreen ? "exit" : "fullscreen", IsFullscreen ? "Exit fullscreen" : "Fullscreen");
            Reveal();
        }

        void SetFloating(bool enabled)
        {
            if (enabled == IsFloating || stopping) return;
            if (enabled)
            {
                if (IsFullscreen) ToggleFullscreen();
                if (pip == null)
                {
                    // An independent host keeps playback visible while the main window is hidden.
                    pip = new Form { Text = "iPlex · Picture in Picture", TopMost = true, ShowInTaskbar = false,
                        FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
                        BackColor = Color.Black };
                    pip.FormClosing += (sender,e) => {
                        if (!stopping && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; SetFloating(false); }
                    };
                }
                var area = Screen.FromControl(host).WorkingArea;
                double aspect = vlc.DisplayAspect(player);
                waitingForPipSize = aspect <= 0;
                VideoPipLayout.Apply(pip, area, pipBounds, aspect, false);
                pip.Controls.Add(this);
                pip.Show();
                hostHidden = host.Visible;
                if (hostHidden) host.Hide();
                pipGesture = new VideoPipGesture(pip, point => {
                    if (!controls.Visible) return false;
                    var child = controls.GetChildAtPoint(controls.PointToClient(point));
                    return child is VideoButton || child is VideoSlider;
                });
            }
            else
            {
                pipGesture.Dispose();
                pipGesture = null;
                pipBounds = pip.Bounds;
                host.Controls.Add(this);
                BringToFront();
                pip.Hide();
                RestoreHost();
            }
            controls.Floating = enabled;
            controls.Icon(controls.Back, enabled ? "close" : "back", enabled ? "Close video" : "Back to library");
            controls.Icon(controls.Pip, enabled ? "return" : "pip", enabled ? "Return to player" : "Picture in Picture");
            controls.PerformLayout();
            LayoutTransport();
            Focus();
            Reveal();
            if (floatingChanged != null) floatingChanged(enabled);
        }

        void RestoreHost()
        {
            if (!hostHidden) return;
            hostHidden = false;
            if (host == null || host.IsDisposed || host.Disposing) return;
            if (host.WindowState == FormWindowState.Minimized) host.WindowState = FormWindowState.Normal;
            host.Show();
            host.Activate();
        }

        internal void EndPlayback() { Close(); }

        void Close()
        {
            if (stopping) return;
            if (IsFullscreen) presentation.SetMode(VideoWindowMode.Inline);
            double seconds = ready && !waitingForResume && (startedAtPosition || startAt < 5) ? position / 1000.0 : 0;
            Dispose();
            completion(result, seconds);
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            Reveal();
            if (menu.Visible) return base.ProcessCmdKey(ref message,keyData);
            switch (keyData)
            {
                case Keys.Escape:
                    if (IsFloating) SetFloating(false);
                    else if (IsFullscreen) ToggleFullscreen();
                    else EndPlayback();
                    break;
                case Keys.Space: TogglePlayback(); break;
                case Keys.F: ToggleFullscreen(); break;
                case Keys.P: SetFloating(!IsFloating); break;
                case Keys.M: ToggleMute(); break;
                case Keys.Up: SetVolume(controls.Volume.Value + 5); break;
                case Keys.Down: SetVolume(controls.Volume.Value - 5); break;
                case Keys.Left: SetPosition(position - 10000); break;
                case Keys.Right: SetPosition(position + 10000); break;
                default: return base.ProcessCmdKey(ref message,keyData);
            }
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ReleasePlayback();
            base.Dispose(disposing);
        }

        void ReleasePlayback()
        {
            if (stopping) return;
            stopping = true;
            clock.Dispose();
            activity.Dispose();
            menu.Dispose();
            if (OnStopping != null) OnStopping();
            if (player != IntPtr.Zero)
            {
                vlc.Stop(player);
                vlc.ReleasePlayer(player);
                player = IntPtr.Zero;
            }
            if (instance != IntPtr.Zero)
            {
                vlc.ReleaseInstance(instance);
                instance = IntPtr.Zero;
            }
            if (pip != null)
            {
                if (pipGesture != null) pipGesture.Dispose();
                pip.Controls.Remove(this);
                pip.Dispose();
                pip = null;
                RestoreHost();
            }
        }
    }
}
