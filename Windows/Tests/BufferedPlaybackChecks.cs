using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Test the packaged player with a silent, generated VOD playlist on loopback.
static class BufferedPlaybackChecks
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    static object Field(object subject, string name) { return subject.GetType().GetField(name, Flags).GetValue(subject); }
    static void Call(object subject, string method, params object[] args)
    {
        subject.GetType().GetMethod(method, Flags).Invoke(subject, args);
    }
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    static async Task Serve(TcpListener server)
    {
        while (true)
        {
            TcpClient peer;
            try { peer = await server.AcceptTcpClientAsync(); }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            using (peer)
            using (var stream = peer.GetStream())
            using (var input = new StreamReader(stream))
            {
                string path = (await input.ReadLineAsync()).Split(' ')[1].TrimStart('/');
                Check(path == "sample.m3u8" || System.Text.RegularExpressions.Regex.IsMatch(path, @"^sample[0-9]+\.ts$"),
                      "Unexpected playlist request");
                while (!String.IsNullOrEmpty(await input.ReadLineAsync())) { }
                byte[] data = File.ReadAllBytes(path);
                string mime = path.EndsWith(".ts") ? "video/mp2t" : "application/vnd.apple.mpegurl";
                byte[] headers = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: " + mime +
                    "\r\nContent-Length: " + data.Length + "\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, 0, headers.Length);
                await stream.WriteAsync(data, 0, data.Length);
            }
        }
    }

    static async Task Run(Form host, Assembly app)
    {
        var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var serving = Serve(origin);
        var source = app.GetType("IStream.Windows.PlaybackSource");
        var buffer = app.GetType("IStream.Windows.StreamBuffer");
        var player = app.GetType("MusicRoom.NativeVideoWindow");
        var item = Activator.CreateInstance(source, true);
        source.GetField("Url", Flags).SetValue(item,
            new Uri("http://127.0.0.1:" + ((IPEndPoint)origin.LocalEndpoint).Port + "/sample.m3u8"));
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        try
        {
            var opening = (Task)buffer.GetMethod("Open", Flags).Invoke(null, new object[] { item, 0d, deadline.Token });
            await opening;
            using (var cache = (IDisposable)opening.GetType().GetProperty("Result").GetValue(opening))
            {
                Check(cache != null, "Prebuffering fell back to network playback");
                var url = (Uri)buffer.GetProperty("Address", Flags).GetValue(cache);
                var complete = (Task)Field(cache, "playlist").GetType().GetProperty("Completion", Flags)
                    .GetValue(Field(cache, "playlist"));
                await complete;
                // Terminate the origin before playback so every seek has to use buffered segments.
                origin.Stop();
                await serving;
                string result = null;
                using (var video = (Control)Activator.CreateInstance(player, Flags, null, new object[] {
                    url, "Buffered sample", 0d, true, false, false,
                    new Action<string, double>((state, seconds) => result = state) }, null))
                {
                    player.GetProperty("OnStopping", Flags).SetValue(video, new Action(cache.Dispose));
                    Call(video, "ConfigureStream", null, null, null, new Func<string, string>(s => s));
                    Call(video, "PlayIn", host, null);
                    await WaitForFrame(video, 1200);
                    Call(video, "SetFloating", true);
                    var pip = (Form)Field(video, "pip");
                    pip.Opacity = 0;
                    Check(!host.Visible && pip.Visible && video.Parent == pip, "Main window stayed visible in PiP");
                    pip.Close();
                    Check(host.Visible && !pip.Visible && video.Parent == host, "PiP close failed to restore inline playback");
                    Call(video, "SetPosition", 30000L);
                    await WaitForFrame(video, 31000);
                    Call(video, "ToggleFullscreen");
                    Call(video, "SetFloating", true);
                    Check(!host.Visible && pip.Visible, "Fullscreen host stayed visible in PiP");
                    Call(video, "EndPlayback");
                    Check(host.Visible && pip.IsDisposed && result == "closed", "Ending video in PiP lost the main window");
                }
                var cleanup = (Task<bool>)buffer.GetProperty("Cleanup", Flags).GetValue(cache);
                Check(await cleanup, "Temporary video removal failed");
                Console.WriteLine("PASS buffered HLS playback, offline seek, PiP hide, exit, fullscreen and cleanup");
            }
        }
        finally { origin.Stop(); }
    }

    static async Task WaitForFrame(Control video, long target)
    {
        var elapsed = Stopwatch.StartNew();
        while (!video.IsDisposed && elapsed.ElapsedMilliseconds < 18000)
        {
            if ((bool)Field(video, "hasVideo") && (long)Field(video, "position") >= target) return;
            await Task.Delay(100);
        }
        throw new Exception("Buffered playback failed to reach " + target + " ms at " + Field(video, "position"));
    }

    [STAThread] static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        var app = Assembly.LoadFrom(args[0]);
        app.GetType("MusicRoom.DesktopBootstrap").GetField("Profile", Flags).SetValue(null, Path.GetFullPath("profile"));
        using (var host = new Form { ClientSize = new Size(960, 540), ShowInTaskbar = false, Opacity = 0 })
        {
            host.Shown += async delegate
            {
                try { await Run(host, app); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                finally { host.Close(); }
            };
            Application.Run(host);
        }
    }
}
