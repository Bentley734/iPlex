using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MusicRoom
{
    // Convert only the formats that need it. WebView keeps its ordinary streaming,
    // seeking, equalizer and queue, reading a seekable WAV from the playback cache.
    internal sealed class NativeAudioCodec
    {
        static readonly Dictionary<string, string> NativeTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { ".wma", "audio/x-ms-wma" }, { ".asf", "audio/x-ms-wma" }, { ".wv", "audio/x-wavpack" },
            { ".ape", "audio/x-ape" }, { ".mka", "audio/x-matroska" }, { ".webm", "audio/webm" },
            { ".ogg", "audio/ogg" }, { ".oga", "audio/ogg" }, { ".opus", "audio/opus" }, { ".spx", "audio/speex" },
            { ".mp2", "audio/mp2" }, { ".mpa", "audio/mp2" }, { ".ac3", "audio/ac3" },
            { ".eac3", "audio/eac3" }, { ".ec3", "audio/eac3" }, { ".dts", "audio/vnd.dts" },
            { ".au", "audio/basic" }, { ".snd", "audio/basic" }, { ".w64", "audio/x-w64" },
            { ".3gp", "audio/3gpp" }, { ".amr", "audio/amr" }, { ".mpc", "audio/x-musepack" }
        };

        internal static Dictionary<string, string> AudioTypes()
        {
            return new Dictionary<string, string>(NativeTypes, StringComparer.OrdinalIgnoreCase) {
                { ".mp3", "audio/mpeg" }, { ".flac", "audio/flac" }, { ".wav", "audio/wav" },
                { ".wave", "audio/wav" }, { ".aiff", "audio/aiff" }, { ".aif", "audio/aiff" },
                { ".aifc", "audio/aiff" }, { ".alac", "audio/alac" }, { ".aac", "audio/aac" },
                { ".m4a", "audio/mp4" }, { ".m4b", "audio/mp4" }, { ".mp4", "audio/mp4" }, { ".caf", "audio/x-caf" }
            };
        }

        internal static bool NeedsDecoder(string mime) { return NativeTypes.ContainsValue(mime); }

        const long Limit = 2147483600;
        // Cache downloads use an opaque .audio suffix. Restrict the demuxer by file
        // contents instead of interpreting unknown input as a playlist or URL.
        internal static string Format(FileStream source)
        {
            var bytes = new byte[16];
            if (source.Length > Limit || source.Read(bytes, 0, bytes.Length) != bytes.Length)
                throw new InvalidDataException("Invalid audio file size.");
            if (Encoding.ASCII.GetString(bytes, 0, 3) == "ID3")
            {
                int size = 0;
                for (int i = 6; i < 10; i++)
                {
                    if (bytes[i] > 127) throw new InvalidDataException("Invalid ID3 size.");
                    size = (size << 7) | bytes[i];
                }
                source.Position = 10L + size;
                if (source.Read(bytes, 0, bytes.Length) != bytes.Length)
                    throw new InvalidDataException("Missing audio after ID3 metadata.");
            }
            string magic = Encoding.ASCII.GetString(bytes);
            switch (magic.Substring(0, 4))
            {
                case "OggS": return "ogg";
                case "wvpk": return "wv";
                case "MAC ": return "ape";
                case "MPCK": return "mpc8";
                case ".snd": return "au";
                case "riff": return "w64";
                case "fLaC": return "flac";
                case "caff": return "caf";
                case "RIFF": if (magic.Substring(8, 4) == "WAVE") return "wav"; break;
                case "FORM": if (magic.Substring(8, 3) == "AIF") return "aiff"; break;
            }
            if (magic.Substring(0, 3) == "MP+") return "mpc";
            if (magic.Substring(0, 5) == "#!AMR") return "amr";
            if (magic.Substring(4, 4) == "ftyp") return "mov";
            if (new Guid(bytes) == new Guid("75B22630-668E-11CF-A6D9-00AA0062CE6C")) return "asf";
            switch (BitConverter.ToUInt32(bytes, 0))
            {
                case 0xa3df451a: return "matroska";
                case 0x0180fe7f: case 0x80017ffe: case 0x00e8ff1f: case 0xe8001fff: return "dts";
            }
            if (bytes[0] == 0x0b && bytes[1] == 0x77) return (bytes[5] >> 3) > 10 ? "eac3" : "ac3";
            if (bytes[0] == 0xff && (bytes[1] & 0xe0) == 0xe0) return (bytes[1] & 6) == 0 ? "aac" : "mp3";
            throw new InvalidDataException("Unrecognized audio container.");
        }

        internal static void DecodeFile(string input, string output, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!LocalPath(input) || !LocalPath(output)) throw new ArgumentException("Expected local audio cache paths.");
            using (var source = File.Open(input, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                string format = Format(source);
                var dest = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                try
                {
                    using (dest)
                    {
                        dest.Position = 44;
                        var decoder = new NativeAudioCodec(dest, token);
                        decoder.Decode(input, format);
                    }
                }
                catch
                {
                    File.Delete(output);
                    throw;
                }
            }
        }

        static bool LocalPath(string value)
        {
            return !String.IsNullOrEmpty(value) && value.Length >= 3 && Char.IsLetter(value[0]) &&
                value[1] == ':' && (value[2] == '\\' || value[2] == '/');
        }

        readonly Stream target;
        readonly CancellationToken token;
        readonly byte[] pcm = new byte[1024 * 1024];
        GCHandle pinned;
        volatile Exception error;
        uint sampleRate;

        NativeAudioCodec(Stream target, CancellationToken token) { this.target = target; this.token = token; }

        // VideoLAN's smem callbacks use size_t on all three Windows architectures.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void Before(IntPtr user, out IntPtr buffer, UIntPtr size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void After(IntPtr user, IntPtr buffer, uint channels, uint rate, uint frames, uint bits, UIntPtr size, long pts);

        void Reserve(IntPtr user, out IntPtr buffer, UIntPtr size)
        {
            buffer = IntPtr.Zero;
            if (error != null || token.IsCancellationRequested) return;
            if (size.ToUInt64() > (ulong)pcm.Length)
                error = new InvalidDataException("Oversized audio block.");
            else buffer = pinned.AddrOfPinnedObject();
        }

        void Write(IntPtr user, IntPtr buffer, uint channels, uint rate, uint frames, uint bits, UIntPtr size, long pts)
        {
            if (error != null || token.IsCancellationRequested) return;
            try
            {
                int bytes = checked((int)size.ToUInt64());
                if (channels != 2 || bits != 16 || rate < 1000 || rate > 768000 ||
                    (sampleRate != 0 && sampleRate != rate) || buffer != pinned.AddrOfPinnedObject() ||
                    (long)frames * 4 != bytes || target.Position + bytes > Limit)
                    throw new InvalidDataException("Unsupported audio format or playback cache limit exceeded.");
                sampleRate = rate;
                target.Write(pcm, 0, bytes);
            }
            catch (Exception ex) { error = ex; } // Never unwind into a native decoder thread.
        }

        static string Address(Delegate callback)
        {
            return Marshal.GetFunctionPointerForDelegate(callback).ToInt64().ToString(CultureInfo.InvariantCulture);
        }

        void Decode(string input, string format)
        {
            var vlc = NativeVideoRuntime.Load();
            var instance = vlc.CreateInstance("--quiet", "--ignore-config", "--no-interact", "--no-plugins-cache",
                "--no-metadata-network-access", "--no-sub-autodetect-file", "--no-video", "--no-spu",
                "--no-sout-video", "--no-sout-spu", "--aout=dummy");
            if (instance == IntPtr.Zero) throw new InvalidOperationException("Could not initialize the audio decoder.");
            IntPtr player = IntPtr.Zero, media = IntPtr.Zero;
            Before before = Reserve;
            After after = Write;
            long duration = 0;
            try
            {
                player = vlc.Player(instance);
                IntPtr path = NativeVideoRuntime.Utf8(input);
                try { media = vlc.LocalMedia(instance, path); }
                finally { Marshal.FreeHGlobal(path); }
                if (player == IntPtr.Zero || media == IntPtr.Zero) throw new InvalidDataException("Cannot open this audio file.");
                pinned = GCHandle.Alloc(pcm, GCHandleType.Pinned);
                // The output goes directly to memory, without speaker output or playback-rate pacing.
                foreach (var option in new[] {
                    format == "dts" || format == "wav" ? ":demux=" + format : ":demux=avformat",
                    ":avformat-format=" + format,
                    ":sout=#transcode{acodec=s16l,channels=2}:smem{audio-prerender-callback=" +
                        Address(before) + ",audio-postrender-callback=" + Address(after) + ",no-time-sync}"
                })
                {
                    var value = NativeVideoRuntime.Utf8(option);
                    try { vlc.AddOption(media, value); }
                    finally { Marshal.FreeHGlobal(value); }
                }
                token.ThrowIfCancellationRequested();
                vlc.SetMedia(player, media);
                if (vlc.Play(player) != 0) throw new InvalidDataException("Could not start the audio decoder.");
                var elapsed = Stopwatch.StartNew();
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (error != null) throw error;
                    int state = vlc.State(player);
                    if (state == 6) { duration = vlc.Length(player); break; }
                    if (state == 5 || state == 7) throw new InvalidDataException("Audio decoding failed.");
                    if (elapsed.Elapsed > TimeSpan.FromMinutes(15)) throw new TimeoutException("Audio decoding timed out.");
                    token.WaitHandle.WaitOne(20);
                }
            }
            finally
            {
                if (player != IntPtr.Zero) { vlc.Stop(player); vlc.ReleasePlayer(player); }
                if (media != IntPtr.Zero) vlc.ReleaseMedia(media);
                vlc.ReleaseInstance(instance);
                GC.KeepAlive(before);
                GC.KeepAlive(after);
                if (pinned.IsAllocated) pinned.Free();
            }

            token.ThrowIfCancellationRequested();
            if (error != null) throw error;
            int length = checked((int)target.Position - 44);
            if (length <= 0 || sampleRate == 0 || (duration > 0 &&
                length * 1000L / (4L * sampleRate) + Math.Max(300, duration / 20) < duration))
                throw new InvalidDataException("The decoder returned incomplete audio.");
            target.Position = 0;
            using (var writer = new BinaryWriter(target, Encoding.ASCII, true))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(length + 36);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16);
                writer.Write((short)1); writer.Write((short)2);
                writer.Write(sampleRate); writer.Write(sampleRate * 4);
                writer.Write((short)4); writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(length);
            }
        }
    }
}
