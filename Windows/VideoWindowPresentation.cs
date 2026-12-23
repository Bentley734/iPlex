using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MusicRoom
{
    internal enum VideoWindowMode { Inline, Fullscreen, Floating }

    // Share the same initial fit between the borderless VLC and WebView2 windows.
    // A previous manual resize supplies the preferred length, never the next video's aspect.
    internal static class VideoPipLayout
    {
        internal static Rectangle Fit(Rectangle area, int dpi, Rectangle previous, double aspect, bool top)
        {
            if (!(aspect > 0) || Double.IsInfinity(aspect)) aspect = 16.0 / 9; // Metadata still loading.
            double scale = dpi / 96.0;
            int inset = Math.Min((int)Math.Round(16 * scale), Math.Min(area.Width, area.Height) / 4);
            bool restore = !previous.IsEmpty && area.IntersectsWith(previous);
            var available = restore ? area : Rectangle.Inflate(area, -inset, -inset);
            double length = restore ? Math.Max(previous.Width,previous.Height) : 480 * scale;
            double w = Math.Min(available.Width, length * Math.Min(1,aspect));
            double h = Math.Min(available.Height, w / aspect);
            int width = Math.Max(1,(int)Math.Round(h * aspect));
            int height = Math.Max(1,(int)Math.Round(h));
            int x = restore ? previous.Left : available.Right - width;
            int y = restore ? previous.Top : top ? available.Top : available.Bottom - height;
            return new Rectangle(Math.Max(available.Left, Math.Min(x,available.Right - width)),
                Math.Max(available.Top, Math.Min(y,available.Bottom - height)), width, height);
        }

        internal static void Apply(Form window, Rectangle area, Rectangle previous, double aspect, bool top)
        {
            var bounds = Fit(area, window.DeviceDpi, previous, aspect, top);
            // The landscape minimum would otherwise add bars to very tall or very wide video.
            int minWidth = bounds.Width < bounds.Height ? 170 : 260;
            window.MinimumSize = new Size(Math.Min(bounds.Width, minWidth * window.DeviceDpi / 96),
                Math.Min(bounds.Height, 170 * window.DeviceDpi / 96));
            window.Bounds = bounds;
        }
    }

    internal sealed class VideoWindowPresentation
    {
        const int StyleIndex = -16;
        const int WindowFrame = 0x00CF0000;
        const int SystemCommand = 0x0112;
        const int ReturnToPlayer = 0x10A0;
        const int ToggleOnTop = 0x10B0;

        readonly Form window;
        FormWindowState normalState;
        Rectangle normalBounds, floatingBounds;
        Size normalMinimum;
        bool normalTopMost;
        int normalStyle;
        string normalTitle;
        bool keepOnTop = true;
        VideoPipGesture pipGesture;

        internal VideoWindowMode Mode { get; private set; }

        internal VideoWindowPresentation(Form window) { this.window = window; }

        internal void UpdateFloatingSize(double aspect)
        {
            if (Mode != VideoWindowMode.Floating || !(aspect > 0)) return;
            VideoPipLayout.Apply(window, Screen.FromControl(window).WorkingArea, window.Bounds, aspect, true);
        }

        internal void SetMode(VideoWindowMode mode, double aspect = 0)
        {
            if (Mode == mode) return;
            var display = Screen.FromControl(window);
            window.SuspendLayout();
            try
            {
                if (Mode == VideoWindowMode.Inline)
                {
                    normalState = window.WindowState;
                    normalBounds = normalState == FormWindowState.Normal ? window.Bounds : window.RestoreBounds;
                    normalMinimum = window.MinimumSize;
                    normalTopMost = window.TopMost;
                    normalTitle = window.Text;
                    window.WindowState = FormWindowState.Normal;
                    normalStyle = GetWindowLong(window.Handle, StyleIndex);
                }
                if (Mode == VideoWindowMode.Floating)
                {
                    if (pipGesture != null) { pipGesture.Dispose(); pipGesture = null; }
                    floatingBounds = window.WindowState == FormWindowState.Normal ? window.Bounds : window.RestoreBounds;
                    var menu = GetSystemMenu(window.Handle, false);
                    DeleteMenu(menu, ReturnToPlayer, 0);
                    DeleteMenu(menu, ToggleOnTop, 0);
                }

                Mode = mode;
                window.WindowState = FormWindowState.Normal;
                window.MinimumSize = Size.Empty;
                if (mode == VideoWindowMode.Fullscreen)
                {
                    ApplyStyle(normalStyle & ~WindowFrame);
                    window.TopMost = true;
                    window.Bounds = display.Bounds;
                }
                else if (mode == VideoWindowMode.Floating)
                {
                    ApplyStyle(normalStyle & ~WindowFrame);
                    VideoPipLayout.Apply(window, display.WorkingArea, floatingBounds, aspect, true);
                    window.TopMost = keepOnTop;
                    window.Text = "iPlex · Picture in Picture";
                    pipGesture = new VideoPipGesture(window, point => false);
                    var menu = GetSystemMenu(window.Handle, false);
                    AppendMenu(menu, 0, ReturnToPlayer, "Return to Player");
                    AppendMenu(menu, keepOnTop ? 8u : 0u, ToggleOnTop, "Keep on Top");
                }
                else
                {
                    ApplyStyle(normalStyle);
                    window.MinimumSize = normalMinimum;
                    window.Bounds = normalBounds;
                    window.WindowState = normalState;
                    window.TopMost = normalTopMost;
                    window.Text = normalTitle;
                }
            }
            finally { window.ResumeLayout(); }
        }

        internal bool HandleSystemCommand(Message message, Action restore)
        {
            if (message.Msg != SystemCommand || Mode != VideoWindowMode.Floating) return false;
            int command = message.WParam.ToInt32() & 0xFFF0;
            if (command == ReturnToPlayer) restore();
            else if (command == ToggleOnTop)
            {
                keepOnTop = !keepOnTop;
                window.TopMost = keepOnTop;
                CheckMenuItem(GetSystemMenu(window.Handle, false), ToggleOnTop, keepOnTop ? 8u : 0u);
            }
            else return false;
            return true;
        }

        // Preserve the HWND used by the video surface when removing the window frame.
        void ApplyStyle(int style)
        {
            var handle = window.Handle;
            SetWindowLong(handle, StyleIndex, style);
            SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, 0x0037);
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        static extern int GetWindowLong(IntPtr handle, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        static extern int SetWindowLong(IntPtr handle, int index, int value);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")]
        static extern IntPtr GetSystemMenu(IntPtr handle, bool revert);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool AppendMenu(IntPtr menu, uint flags, int id, string title);
        [DllImport("user32.dll")]
        static extern bool DeleteMenu(IntPtr menu, int id, uint flags);
        [DllImport("user32.dll")]
        static extern uint CheckMenuItem(IntPtr menu, int id, uint flags);
    }
}
