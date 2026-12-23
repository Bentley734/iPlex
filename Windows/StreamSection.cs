using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using StreamApp = IStream.Windows;

namespace MusicRoom
{
    internal sealed partial class MusicWindow
    {
        StreamApp.StreamPanel streamPanel;
        static string StreamFolder { get { return Path.Combine(DesktopBootstrap.Profile, "iStream"); } }

        // WebView2 owns the sidebar and dialogs. Keep the native section within its page slot.
        void UpdateStreamPanel(Dictionary<string, object> request)
        {
            if (closing) return;
            object visible;
            var bounds = PanelBounds(request);
            if (bounds.IsEmpty || !request.TryGetValue("visible", out visible) || !Object.Equals(visible, true))
            {
                if (streamPanel != null) streamPanel.Hide();
                return;
            }
            try
            {
                bool refresh = media.SetStreamLibraries(WindowsMediaService.Str(request, "movie"),
                    WindowsMediaService.Str(request, "show"));
                if (streamPanel == null)
                {
                    var library = new StreamApp.LocalLibrary(StreamFolder);
                    var network = new StreamApp.Network();
                    try { streamPanel = new StreamApp.StreamPanel(library, network, media); }
                    catch { network.Dispose(); throw; }
                    streamPanel.PlayVideo = PlayStreamVideo;
                    streamPanel.OpenPlexSettings = () => Emit("openPlexSettings", null);
                    streamPanel.Visible = false;
                    streamPanel.SetOLED(oledTheme);
                    Controls.Add(streamPanel);
                }
                streamPanel.Bounds = bounds;
                streamPanel.Show();
                if (nativeVideo == null || nativeVideo.IsFloating) streamPanel.BringToFront();
                else nativeVideo.BringToFront();
                streamPanel.ServerName = media.StreamServerName;
                if (refresh) streamPanel.RefreshPlex();
                streamPanel.ActivatePanel();
            }
            catch (Exception)
            {
                if (streamPanel != null) { streamPanel.Dispose(); streamPanel = null; }
                Emit("iStreamError", "iStream couldn’t open. Check that your iPlex profile is writable.");
            }
        }

        static bool ValidStreamSource(Uri url)
        {
            if (url == null || !url.IsAbsoluteUri) return false;
            if (!url.IsFile) return StreamApp.Network.WebUri(url.AbsoluteUri) != null;
            if (url.IsUnc || url.Query.Length != 0 || url.Fragment.Length != 0) return false;
            string file = Path.GetFullPath(url.LocalPath);
            string directory = Path.Combine(StreamFolder, "Downloads");
            return String.Equals(Path.GetDirectoryName(file), directory, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(file) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0 &&
                (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0;
        }

        async Task<bool> PlayStreamVideo(StreamApp.PlaybackSource source, string title, string language, double resume,
                                   Action<double, bool> record, CancellationToken token)
        {
            if (closing || streamPanel == null || !streamPanel.Visible) return true;
            if (source == null || !ValidStreamSource(source.Url) || (source.IsPlex && !media.CurrentPlexPart(source.Url)))
                return false;
            if (nativeVideo != null) nativeVideo.EndPlayback();
            Emit("iStreamPlaying", null);
            StreamApp.StreamBuffer buffer = null;
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var watch = media.StartStreamWatch(source, ref resume);
                if (!source.Url.IsFile)
                {
                    using (var preparing = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        streamPanel.ShowBuffering(preparing);
                        try { buffer = await StreamApp.StreamBuffer.Open(source, resume, preparing.Token); }
                        catch (OperationCanceledException) { return true; }
                        finally { streamPanel.ShowBuffering(null); }
                        if (preparing.IsCancellationRequested || closing || !streamPanel.Visible || nativeVideo != null ||
                            (source.IsPlex && !media.CurrentPlexPart(source.Url))) return true;
                    }
                }
                var address = buffer == null ? source.Url : buffer.Address;
                nativeVideo = new NativeVideoWindow(address, title, resume, true, false, false, (result, seconds) => {
                    if (result != "failed" && (seconds >= 5 || result == "ended"))
                    {
                        try
                        {
                            if (watch != null) watch(result, seconds);
                            record(seconds, result == "ended");
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    if (result == "progress" || result == "paused") return;
                    nativeVideo = null;
                    finished.TrySetResult(result != "failed");
                });
                if (buffer != null)
                {
                    nativeVideo.OnStopping = buffer.Dispose;
                    nativeVideo.BufferReadFailed = () => buffer.ReadFailed;
                }
                var referer = source.Url.IsFile || buffer != null ? null : StreamApp.Network.WebUri(source.Referer);
                var spoken = source.Languages.Length == 1 ? source.Languages[0] : null;
                nativeVideo.ConfigureStream(referer, StreamApp.AudioPreferences.TrackLanguage(language), spoken,
                    StreamApp.AudioPreferences.TrackLanguage);
                nativeVideo.SetOLED(oledTheme);
                nativeVideo.PlayIn(this, null);
                return await finished.Task;
            }
            catch (Exception)
            {
                if (nativeVideo != null) { nativeVideo.Dispose(); nativeVideo = null; }
                return false;
            }
            finally { if (buffer != null) buffer.Dispose(); }
        }
    }
}
