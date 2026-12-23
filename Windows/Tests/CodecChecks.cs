using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;

namespace MusicRoom
{
    // The fixture uses the application's exact VLC resources without opening
    // any windows, playing to speakers, or accessing the user's library.
    internal static class DesktopBootstrap
    {
        internal static readonly string Profile = AppDomain.CurrentDomain.BaseDirectory;
    }

    static class CodecChecks
    {
        static void Require(bool ok, string description)
        {
            if (!ok) throw new Exception(description);
        }

        static void Audio(string file)
        {
            string output = file + ".pcm.wav";
            NativeAudioCodec.DecodeFile(file, output, CancellationToken.None);
            using (var reader = new BinaryReader(File.OpenRead(output)))
            {
                var stream = reader.BaseStream;
                Require(reader.ReadUInt32() == 0x46464952 && reader.ReadInt32() == stream.Length - 8 &&
                    reader.ReadUInt32() == 0x45564157, "Invalid WAV envelope");
                stream.Position = 20;
                Require(reader.ReadInt16() == 1 && reader.ReadInt16() == 2, "Expected stereo PCM");
                int rate = reader.ReadInt32();
                Require(rate > 0 && reader.ReadInt32() == 4 * rate && reader.ReadInt16() == 4 &&
                    reader.ReadInt16() == 16 && reader.ReadUInt32() == 0x61746164, "Invalid PCM format");
                int bytes = reader.ReadInt32();
                Require(bytes == stream.Length - 44 && Math.Abs(bytes / (4.0 * rate) - 2.5) < 0.2,
                    "Dropped or time-stretched samples in " + file);
                // Seek into the middle and count cycles in half a second of the 1 kHz test signal.
                stream.Position = 44 + rate * 4;
                int previous = 0, cycles = 0;
                for (int i = 0; i < rate / 2; i++)
                {
                    int sample = reader.ReadInt16();
                    reader.ReadInt16();
                    if (sample > 100 && previous <= 100) cycles++;
                    previous = sample;
                }
                Require(Math.Abs(cycles - 500) < 12, "Wrong frequency or missing decoded audio in " + file);
            }
            File.Delete(output);
            Console.WriteLine("PASS seekable PCM: " + Path.GetFileName(file));
        }

        static void Wait(Func<bool> ready, string message)
        {
            var clock = Stopwatch.StartNew();
            while (!ready())
            {
                Require(clock.ElapsedMilliseconds < 5000, message);
                Thread.Sleep(25);
            }
        }

        static void CheckPipFit(double aspect)
        {
            var work = new Rectangle(-1600, 20, 1600, 880);
            foreach (var previous in new[] { Rectangle.Empty, new Rectangle(-517, 630, 485, 244) })
            {
                var size = VideoPipLayout.Fit(work, 96, previous, aspect, false);
                Require(work.Contains(size) && Math.Max(size.Width, size.Height) == (previous.IsEmpty ? 480 : 485),
                    "Unexpected PiP bounds " + size);
                Require(Math.Abs(size.Width / aspect - size.Height) <= 0.5 ||
                    Math.Abs(size.Height * aspect - size.Width) <= 0.5, "PiP ratio mismatch " + size);
            }
            var small = new Rectangle(0, 0, 350, 300);
            var scaled = VideoPipLayout.Fit(small, 192, Rectangle.Empty, aspect, true);
            Require(small.Contains(scaled) && scaled.Width > 0 && scaled.Height > 0, "Offscreen scaled PiP");
        }

        static void Video(string file)
        {
            var vlc = NativeVideoRuntime.Load();
            var instance = vlc.CreateInstance("--quiet", "--ignore-config", "--no-plugins-cache", "--no-interact",
                "--avcodec-hw=none", "--aout=dummy", "--vout=dummy", "--no-sub-autodetect-file");
            Require(instance != IntPtr.Zero, "No VLC instance");
            var player = vlc.Player(instance);
            var address = NativeVideoRuntime.Utf8(file);
            var media = vlc.LocalMedia(instance, address);
            System.Runtime.InteropServices.Marshal.FreeHGlobal(address);
            try
            {
                Require(media != IntPtr.Zero && player != IntPtr.Zero, "Cannot open local video");
                vlc.SetMedia(player, media);
                Require(vlc.Play(player) == 0, "Video playback failed");
                Wait(() => vlc.VideoOutputs(player) > 0 && vlc.Seekable(player) != 0 && vlc.Time(player) > 0,
                    "No seekable video output for " + file);
                double expected = 4.0 / 3;
                switch (Path.GetFileNameWithoutExtension(file))
                {
                    case "video-wide": expected = 2.4; break;
                    case "video-anamorphic": expected = 16.0 / 9; break;
                    case "video-portrait": case "video-rotated": expected = 9.0 / 16; break;
                }
                double aspect = vlc.DisplayAspect(player);
                Require(Math.Abs(aspect - expected) < .001, "Unexpected PiP ratio " + aspect + " for " + file);
                CheckPipFit(aspect);
                if (file.EndsWith(".mkv"))
                {
                    var tracks = vlc.Subtitles(player);
                    Require(tracks.Count > 0 && vlc.SetSubtitle(player, tracks[0].Id) == 0, "Embedded subtitle missing");
                    Wait(() => vlc.Subtitle(player) == tracks[0].Id, "Subtitle did not activate");
                    Require(vlc.SetSubtitle(player, -1) == 0, "Subtitle could not be disabled");
                }
                vlc.Seek(player, 3000);
                Wait(() => vlc.Time(player) >= 2800, "Video seek failed");
                Console.WriteLine("PASS video output, PiP fit and seek: " + Path.GetFileName(file));
            }
            finally
            {
                if (player != IntPtr.Zero) { vlc.Stop(player); vlc.ReleasePlayer(player); }
                if (media != IntPtr.Zero) vlc.ReleaseMedia(media);
                vlc.ReleaseInstance(instance);
            }
        }

        static int Main(string[] args)
        {
            try
            {
                foreach (var file in args)
                {
                    if (Path.GetFileName(file).StartsWith("video-")) Video(file);
                    else Audio(file);
                }
                string output = Path.Combine(DesktopBootstrap.Profile, "partial.wav");
                using (var source = new CancellationTokenSource())
                {
                    source.CancelAfter(10);
                    try
                    {
                        NativeAudioCodec.DecodeFile(args[0], output, source.Token);
                        throw new Exception("Canceled decode completed");
                    }
                    catch (OperationCanceledException) { Require(!File.Exists(output), "Canceled decode left partial PCM"); }
                }
                var rejected = Path.Combine(DesktopBootstrap.Profile, "invalid.audio");
                foreach (string contents in new[] { "#EXTM3U\nhttps://example.invalid/file.mp3", "OggS not audio at all" })
                {
                    File.WriteAllText(rejected, contents);
                    try
                    {
                        NativeAudioCodec.DecodeFile(rejected, output, CancellationToken.None);
                        throw new Exception("Non-audio input accepted");
                    }
                    catch (InvalidDataException) { Require(!File.Exists(output), "Invalid stream left partial PCM"); }
                }
                Console.WriteLine("PASS cancellation, cleanup, playlist and corrupt-file rejection");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
