using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MusicRoom
{
    internal sealed partial class MusicWindow : Form
    {
        const string Page = "https://musicroom.invalid/index.html";
        readonly WebView2 view = new WebView2();
        readonly WindowsMediaService media;
        readonly VideoWindowPresentation webVideo;
        readonly Dictionary<string, byte[]> assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        Icon dockIcon;
        ToolDriveOffline.ArchiveWindow toolDrive;
        Rectangle? toolDriveBounds;
        long pendingToolDriveRecording;
        int toolDriveEntry, presentedToolDriveEntry = -1;
        object toolDriveMotion;
        Dictionary<string, object> toolDriveEqualizer;
        bool preparingToolDrive;
        bool closing;
        string updateAcknowledgment;
        CancellationTokenSource checkUpdate;
        AppUpdater.Release appRelease;
        byte[] appUpdate;
        bool installingUpdate;
        bool oledTheme;

        public MusicWindow(string updateAcknowledgment = null)
        {
            this.updateAcknowledgment = updateAcknowledgment;
            webVideo = new VideoWindowPresentation(this);
            Text = "iPlex";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1120, 750);
            MinimumSize = new Size(780, 530);
            BackColor = view.DefaultBackgroundColor = Color.Black;
            view.Bounds = ClientRectangle;
            Controls.Add(view);
            ClientSizeChanged += (sender, args) => FitLibraryWebView();
            using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("Desktop.site.zip"))
            using (var zip = new ZipArchive(source, ZipArchiveMode.Read))
            foreach (var entry in zip.Entries)
            {
                if (entry.Name.Length == 0) continue;
                using (var data = entry.Open())
                using (var buffer = new MemoryStream())
                {
                    data.CopyTo(buffer);
                    assets.Add("/" + entry.FullName, buffer.ToArray());
                }
            }
            UseIcon();
            media = new WindowsMediaService(DesktopBootstrap.Profile, Emit);
            media.GetLosslessDecoder = () =>
            {
                bool arm = String.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"), "ARM64", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432"), "ARM64", StringComparison.OrdinalIgnoreCase);
                string arch = Environment.Is64BitOperatingSystem && !arm ? "x64" : "x86";
                return DesktopBootstrap.Materialize("Lossless-" + arch + ".exe", "Lossless.exe");
            };
            Shown += async delegate { await StartWebView(); };
            FormClosing += (sender, args) =>
            {
                if (args.CloseReason == CloseReason.UserClosing && nativeVideo != null && nativeVideo.IsFullscreen)
                {
                    args.Cancel = true;
                    nativeVideo.ToggleFullscreen();
                    return;
                }
                if (args.CloseReason == CloseReason.UserClosing && webVideo.Mode != VideoWindowMode.Inline)
                {
                    args.Cancel = true;
                    SetWebVideoMode(VideoWindowMode.Inline);
                    return;
                }
                if (args.CloseReason == CloseReason.UserClosing && floatingPlayer)
                {
                    args.Cancel = true;
                    SetFloatingPlayer(false);
                    Emit("closeFloatingPlayer", null);
                    return;
                }
                closing = true;
                if (toolDrive != null) toolDrive.Close();
                if (nativeVideo != null) nativeVideo.EndPlayback();
                if (streamPanel != null) streamPanel.Dispose();
                if (checkUpdate != null) checkUpdate.Cancel();
                media.Dispose();
            };
            FormClosed += delegate { if (dockIcon != null) dockIcon.Dispose(); };
        }

        static double WebVideoAspect(Dictionary<string, object> request)
        {
            long width = WindowsMediaService.Num(request, "width"), height = WindowsMediaService.Num(request, "height");
            return width > 0 && height > 0 ? (double)width / height : 0;
        }

        void SetWebVideoMode(VideoWindowMode mode, double aspect = 0)
        {
            if (closing || floatingPlayer || nativeVideo != null) return;
            webVideo.SetMode(mode, aspect);
            FitLibraryWebView();
            Emit("plexVideoDisplay", mode.ToString().ToLowerInvariant());
        }

        protected override void WndProc(ref Message message)
        {
            if (webVideo != null && webVideo.HandleSystemCommand(message, () => SetWebVideoMode(VideoWindowMode.Inline))) return;
            base.WndProc(ref message);
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            if (keyData == Keys.Escape && webVideo.Mode != VideoWindowMode.Inline)
            {
                SetWebVideoMode(VideoWindowMode.Inline);
                return true;
            }
            return base.ProcessCmdKey(ref message, keyData);
        }

        void FitLibraryWebView()
        {
            if (!floatingPlayer && view.Bounds != ClientRectangle)
                view.Bounds = ClientRectangle;
        }

        void UseIcon()
        {
            byte[] file;
            if (!assets.TryGetValue("/prismatic-note-dark.ico", out file)) return;
            using (var stream = new MemoryStream(file)) using (var icon = new Icon(stream))
            {
                var old = dockIcon;
                Icon = dockIcon = (Icon)icon.Clone();
                if (old != null) old.Dispose();
            }
        }

        async Task StartWebView()
        {
            try
            {
                var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(DesktopBootstrap.Profile, "WebView"), null);
                if (closing) return;
                await view.EnsureCoreWebView2Async(environment);
                if (closing) return;
                var core = view.CoreWebView2;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.NavigationStarting += (sender, args) => { args.Cancel = args.Uri != Page; };
                core.FrameNavigationStarting += (sender, args) => { args.Cancel = true; };
                core.NewWindowRequested += (sender, args) => { args.Handled = true; };
                core.PermissionRequested += (sender, args) => { args.State = CoreWebView2PermissionState.Deny; };
                core.DownloadStarting += (sender, args) => { args.Cancel = true; };
                core.WebMessageReceived += MessageReceived;
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += Resource;
                core.Navigate(Page);
            }
            catch (Exception)
            {
                if (!closing) MessageBox.Show(this, "Install or repair Microsoft Edge WebView2 Runtime and reopen iPlex.",
                                              Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        NativeVideoWindow nativeVideo;

        void SetAppearanceTheme(bool oled)
        {
            oledTheme = oled;
            BackColor = view.DefaultBackgroundColor = oled ? Color.Black : Color.FromArgb(19, 19, 23);
            if (nativeVideo != null && !nativeVideo.IsDisposed) nativeVideo.SetOLED(oled);
            if (streamPanel != null && !streamPanel.IsDisposed) streamPanel.SetOLED(oled);
        }

        void OpenNativeVideo(Dictionary<string, object> request)
        {
            long id = WindowsMediaService.Num(request, "id");
            var url = media.NativeVideoSource(WindowsMediaService.Str(request, "url"));
            if (nativeVideo != null || url == null) { Emit("plexNativeVideo", new { id, result = "failed" }); return; }
            try
            {
                var title = WindowsMediaService.Str(request, "title");
                if (title.Length > 200) title = title.Substring(0, 200);
                double resume;
                if (!Double.TryParse(WindowsMediaService.Str(request, "resume"),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out resume)) resume = 0;
                if (Double.IsNaN(resume) || resume < 0 || resume > 2592000) resume = 0;
                bool advance = Object.Equals(request.ContainsKey("advance") ? request["advance"] : null, true);
                bool versions = Object.Equals(request.ContainsKey("versions") ? request["versions"] : null, true);
                bool automaticSubtitles = WindowsMediaService.Str(request, "subtitles") == "automatic";
                nativeVideo = new NativeVideoWindow(url, title, resume, advance, versions, automaticSubtitles, (result, seconds) => {
                    if (result != "progress" && result != "paused" && (result != "ended" || advance)) nativeVideo = null;
                    Emit("plexNativeVideo", new { id, result, seconds });
                });
                nativeVideo.SetOLED(oledTheme);
                nativeVideo.PlayIn(this, value => Emit("plexNativeFloating", value));
            }
            catch (Exception)
            {
                if (nativeVideo != null) { nativeVideo.Dispose(); nativeVideo = null; }
                Emit("plexNativeVideo", new { id, result = "failed" });
            }
        }

        async void MessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (closing || args.Source != Page || args.WebMessageAsJson.Length > 16000) return;
            try
            {
                var request = WindowsMediaService.Map(WindowsMediaService.Json().DeserializeObject(args.WebMessageAsJson));
                // The shared Windows player sends only seek/begin/release using the existing envelope.
                object body;
                if (request.TryGetValue("body", out body))
                    request = WindowsMediaService.Map(body);
                string action = WindowsMediaService.Str(request, "action");
                if (action == "status" && updateAcknowledgment != null)
                {
                    AppUpdater.Confirm(updateAcknowledgment);
                    updateAcknowledgment = null;
                }
                if (action == "appearanceTheme")
                {
                    object oled;
                    SetAppearanceTheme(request.TryGetValue("oled", out oled) && Object.Equals(oled, true));
                }
                else if (action == "openFloatingPlayer" || action == "closeFloatingPlayer")
                    BeginInvoke(new Action(() => { if (!closing) SetFloatingPlayer(action == "openFloatingPlayer"); }));
                else if (action == "dragFloatingPlayer")
                    BeginInvoke(new Action(() => { if (!closing && floatingPlayer) DragFloatingPlayer(); }));
                else if (action == "updateApp") await UpdateApp();
                else if (action == "iStreamPanel") UpdateStreamPanel(request);
                else if (action == "toolDrivePanel") UpdateToolDrivePanel(request);
                else if (action == "refreshToolDrivePlex") {
                    if (toolDrive != null) toolDrive.RefreshPlex();
                }
                else if (action == "toolDriveTransport") {
                    var command = WindowsMediaService.Map(request["command"]);
                    // Settings load before the archive WebView is created. Only replay EQ, never transport commands.
                    if (WindowsMediaService.Str(command, "action") == "eq") toolDriveEqualizer = command;
                    if (toolDrive != null && !toolDrive.IsDisposed) toolDrive.TransportAction(command);
                }
                else if (action == "openToolDriveRecording")
                {
                    pendingToolDriveRecording = WindowsMediaService.Num(request, "recording");
                    if (toolDrive != null && toolDrive.IsPageReady && pendingToolDriveRecording > 0)
                    {
                        toolDrive.OpenRecording(pendingToolDriveRecording);
                        pendingToolDriveRecording = 0;
                    }
                }
                else if (action == "offlineVideo") OpenOfflineVideo(WindowsMediaService.Str(request, "media"),
                    WindowsMediaService.Str(request, "title"));
                else if (action == "videoDisplay")
                {
                    string mode = WindowsMediaService.Str(request, "mode");
                    if (mode == "fullscreen" || mode == "floating" || mode == "inline")
                    {
                        var display = mode == "fullscreen" ? VideoWindowMode.Fullscreen :
                            mode == "floating" ? VideoWindowMode.Floating : VideoWindowMode.Inline;
                        double aspect = WebVideoAspect(request);
                        BeginInvoke(new Action(() => SetWebVideoMode(display, aspect)));
                    }
                }
                else if (action == "videoPipSize" && !closing && nativeVideo == null)
                {
                    webVideo.UpdateFloatingSize(WebVideoAspect(request));
                }
                else if (action == "videoNative")
                {
                    if (webVideo.Mode != VideoWindowMode.Inline) SetWebVideoMode(VideoWindowMode.Inline);
                    OpenNativeVideo(request);
                }
                else if (action == "videoClose" || action == "videoPlay")
                {
                    if (action == "videoClose" && webVideo.Mode != VideoWindowMode.Inline)
                        SetWebVideoMode(VideoWindowMode.Inline);
                    if (nativeVideo != null && (action == "videoPlay" || !nativeVideo.IsStream)) nativeVideo.EndPlayback();
                    await media.Handle(request);
                }
                else await media.Handle(request);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }

        void OpenOfflineVideo(string id, string title)
        {
            if (nativeVideo != null) nativeVideo.EndPlayback();
            var uri = media.OfflineVideo(id);
            if (uri == null) return;
            try
            {
                bool finished = false;
                nativeVideo = new NativeVideoWindow(uri, title.Length <= 200 ? title : title.Substring(0, 200),
                    media.OfflinePosition(id), false, false, false, (result, seconds) => {
                        if (result == "ended")
                        {
                            finished = true;
                            media.RememberOfflinePosition(id, 0, true);
                        }
                        else if (result == "progress" || result == "paused")
                        {
                            finished = false;
                            media.RememberOfflinePosition(id, seconds, false, result == "paused" ? "paused" : "playing");
                        }
                        else
                        {
                            if (!finished && result != "failed" && seconds >= 5)
                                media.RememberOfflinePosition(id, seconds, false, "stopped");
                            nativeVideo = null;
                            media.RefreshOffline();
                        }
                        if (result == "failed") Emit("offlineError", "This download could not be opened.");
                    });
                nativeVideo.SetOLED(oledTheme);
                nativeVideo.PlayIn(this, null);
            }
            catch (Exception)
            {
                if (nativeVideo != null) { nativeVideo.Dispose(); nativeVideo = null; }
                Emit("offlineError", "This download could not be opened.");
            }
        }

        Rectangle PanelBounds(Dictionary<string, object> request)
        {
            int left = (int)Math.Max(0, Math.Min(10000, WindowsMediaService.Num(request, "left")));
            int top = (int)Math.Max(0, Math.Min(10000, WindowsMediaService.Num(request, "top")));
            int width = (int)Math.Max(0, Math.Min(10000 - left, WindowsMediaService.Num(request, "width")));
            int height = (int)Math.Max(0, Math.Min(10000 - top, WindowsMediaService.Num(request, "height")));
            if (width == 0 || height == 0) return Rectangle.Empty;
            return new Rectangle(view.Left + view.Width * left / 10000,
                view.Top + view.Height * top / 10000, view.Width * width / 10000, view.Height * height / 10000);
        }

        void UpdateToolDrivePanel(Dictionary<string, object> request)
        {
            object visible;
            if (!request.TryGetValue("visible", out visible) || !Object.Equals(visible, true))
            {
                toolDriveBounds = null;
                if (toolDrive != null)
                {
                    if (toolDrive.IsPageReady) toolDrive.Hide();
                    object paused;
                    if (request.TryGetValue("pause", out paused) && Object.Equals(paused, true)) toolDrive.PausePlayback();
                }
                return;
            }
            var bounds = PanelBounds(request);
            if (bounds.IsEmpty) return;
            toolDriveBounds = bounds;
            toolDriveEntry = (int)WindowsMediaService.Num(request, "entry");
            request.TryGetValue("motion", out toolDriveMotion);

            if (toolDrive == null || toolDrive.IsDisposed)
            {
                string warning;
                var catalog = ToolDriveOffline.CatalogCache.Load(out warning);
                toolDrive = new ToolDriveOffline.ArchiveWindow(catalog, warning);
                toolDrive.OpenPlexSettings = () => Emit("openToolDrivePlexSettings", null);
                toolDrive.TransportChanged = state => Emit("toolDriveTransport", state);
                toolDrive.VisualizerChanged = levels => Emit("toolDriveVisualizer", levels);
                toolDrive.PageReady = () => {
                    if (toolDriveEqualizer != null) toolDrive.TransportAction(toolDriveEqualizer);
                    if (toolDriveBounds.HasValue) PresentToolDrive();
                    else toolDrive.Hide();
                };
                presentedToolDriveEntry = -1;
                Controls.Add(toolDrive);
            }
            object appearance;
            if (request.TryGetValue("appearance", out appearance)) toolDrive.SetAppearance(appearance);
            if (toolDrive.IsPageReady)
            {
                PresentToolDrive();
            }
            else if (!toolDrive.Visible)
            {
                Emit("toolDrivePageReady", false);
                // Start WebView2 beyond the clipped client area while the main page shows progress.
                var size = toolDriveBounds.Value.Size;
                toolDrive.Bounds = new Rectangle(new Point(ClientSize.Width, ClientSize.Height), size);
                toolDrive.Show();
            }
        }

        async void PresentToolDrive()
        {
            if (closing || preparingToolDrive || toolDrive == null || !toolDrive.IsPageReady || !toolDriveBounds.HasValue) return;
            if (presentedToolDriveEntry != toolDriveEntry)
            {
                preparingToolDrive = true;
                int entry = toolDriveEntry;
                await toolDrive.PreparePageTransition(toolDriveMotion);
                preparingToolDrive = false;
                if (entry != toolDriveEntry)
                {
                    PresentToolDrive();
                    return;
                }
                presentedToolDriveEntry = entry;
            }
            if (closing || !toolDriveBounds.HasValue || toolDrive.IsDisposed) return;
            toolDrive.Bounds = toolDriveBounds.Value;
            if (nativeVideo == null || nativeVideo.IsFloating) toolDrive.BringToFront();
            else nativeVideo.BringToFront();
            toolDrive.Show();
            if (pendingToolDriveRecording > 0)
            {
                toolDrive.OpenRecording(pendingToolDriveRecording);
                pendingToolDriveRecording = 0;
            }
            Emit("toolDrivePageReady", true);
        }

        async Task UpdateApp()
        {
            if (installingUpdate) return;
            if (checkUpdate != null) { checkUpdate.Cancel(); return; }
            if (appUpdate != null)
            {
                installingUpdate = true;
                Emit("musicAppUpdate", new { status = "Preparing the update…", action = "Restart to Update", disabled = true });
                try
                {
                    await Task.Run(() => AppUpdater.Begin(appRelease, appUpdate));
                    Close();
                }
                catch (Exception error)
                {
                    Emit("musicAppUpdate", new { status = error.Message, action = "Restart to Update", disabled = false });
                }
                finally { installingUpdate = false; }
                return;
            }
            using (var cancellation = new CancellationTokenSource())
            {
                checkUpdate = cancellation;
                const string Check = "Check for Updates";
                Emit("musicAppUpdate", new { status = "Checking GitHub…", action = "Cancel" });
                try
                {
                    appRelease = await AppUpdater.Check(cancellation.Token);
                    if (appRelease == null)
                        Emit("musicAppUpdate", new { status = "iPlex is up to date.", action = Check });
                    else
                    {
                        Emit("musicAppUpdate", new { status = "Downloading iPlex " + appRelease.Version.ToString(3) + "…", action = "Cancel" });
                        var bytes = await AppUpdater.Download(appRelease, cancellation.Token);
                        cancellation.Token.ThrowIfCancellationRequested();
                        appUpdate = bytes;
                        Emit("musicAppUpdate", new { status = "The update is ready to install.", action = "Restart to Update" });
                    }
                }
                catch (Exception error)
                {
                    Emit("musicAppUpdate", new { status = cancellation.IsCancellationRequested ? "Update canceled." : error.Message, action = Check });
                }
                finally { checkUpdate = null; }
            }
        }

        static string Type(string path)
        {
            switch (Path.GetExtension(path))
            {
                case ".html": return "text/html; charset=utf-8";
                case ".js": return "text/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".png": return "image/png";
                case ".jpg": return "image/jpeg";
                case ".ico": return "image/x-icon";
                default: return "application/octet-stream";
            }
        }

        async void Resource(object sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            var pending = args.GetDeferral();
            var environment = view.CoreWebView2.Environment;
            try
            {
                var uri = new Uri(args.Request.Uri);
                var path = uri.AbsolutePath;
                var method = args.Request.Method;
                if (uri.Scheme == "https" && (method == "GET" || method == "HEAD") &&
                    args.ResourceContext == CoreWebView2WebResourceContext.Image &&
                    view.Source != null && view.Source.AbsoluteUri == Page &&
                    WindowsMediaService.RemoteCreditPhoto(uri.AbsoluteUri) == uri.AbsoluteUri)
                    return;

                if (uri.Scheme == "https" && uri.IsDefaultPort && uri.Host == "musicroom.invalid" && uri.Query.Length == 0)
                {
                    byte[] data;
                    if ((method == "GET" || method == "HEAD") && assets.TryGetValue(path, out data))
                    {
                        args.Response = environment.CreateWebResourceResponse(method == "HEAD" ? null : new MemoryStream(data, false),
                            200, "OK", "Content-Type: " + Type(path) + "\r\nX-Content-Type-Options: nosniff");
                        return;
                    }
                    if (path.StartsWith("/art/", StringComparison.Ordinal) && view.Source != null && view.Source.AbsoluteUri == Page)
                    {
                        var cover = await media.Artwork(path.Substring(5), method);
                        if (!closing) args.Response = environment.CreateWebResourceResponse(cover.Content, cover.Status, cover.Reason, cover.Headers);
                        else cover.Content.Dispose();
                        return;
                    }
                }
                if (uri.Host == "media.musicroom.invalid" && view.Source != null && view.Source.AbsoluteUri == Page)
                {
                    string range = args.Request.Headers.Contains("Range") ? args.Request.Headers.GetHeader("Range") : null;
                    var track = await media.OpenAsync(uri, method, range);
                    if (!closing) args.Response = environment.CreateWebResourceResponse(track.Content, track.Status, track.Reason, track.Headers);
                    else track.Content.Dispose();
                    return;
                }
                args.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            }
            catch (Exception)
            {
                if (!closing) args.Response = environment.CreateWebResourceResponse(null, 503, "Unavailable", "");
            }
            finally
            {
                try { pending.Complete(); }
                catch (InvalidOperationException) { if (!closing) throw; }
                catch (System.Runtime.InteropServices.COMException) { if (!closing) throw; }
            }
        }

        async void Emit(string callback, object data)
        {
            if (closing || callback.IndexOfAny(new[] { '\'', '"', '\\' }) >= 0) return;
            var json = WindowsMediaService.Json();
            try { await view.CoreWebView2.ExecuteScriptAsync("window[" + json.Serialize(callback) + "]?.(" +
                         json.Serialize(data).Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029") + ")"); }
            catch (Exception) { }
        }
    }
}
