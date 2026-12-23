using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MusicRoom
{
    // VLC renders in a separate native child HWND and WebView2 owns its own input.
    // Sample only while PiP is visible, and only begin a gesture on this window.
    internal sealed class VideoPipGesture : IDisposable
    {
        readonly Form window;
        readonly Timer timer = new Timer { Interval = 15 };
        readonly Func<Point,bool> interactive;
        Point start;
        Rectangle original;
        bool pressed, tracking;
        int horizontal, vertical;

        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point pt);
        [DllImport("user32.dll")] static extern bool IsChild(IntPtr parent, IntPtr child);

        internal VideoPipGesture(Form form, Func<Point,bool> isInteractive)
        {
            window = form;
            interactive = isInteractive;
            pressed = (Control.MouseButtons & MouseButtons.Left) != 0;
            timer.Tick += Tick;
            window.Disposed += Closed;
            timer.Start();
        }

        void Tick(object sender, EventArgs args)
        {
            if (window.IsDisposed || !window.Visible) return;
            var point = Cursor.Position;
            bool down = (Control.MouseButtons & MouseButtons.Left) != 0;
            if (!down && !pressed) return;
            if (down && !pressed)
            {
                var child = WindowFromPoint(point);
                if ((child == window.Handle || IsChild(window.Handle,child)) && window.Bounds.Contains(point))
                    Begin(point);
            }
            if (tracking) MoveTo(point);
            if (!down) tracking = false;
            pressed = down;
        }

        void Begin(Point point)
        {
            original = window.Bounds;
            start = point;
            int edge = Math.Max(5, 6 * window.DeviceDpi / 96);
            horizontal = point.X < original.Left + edge ? -1 : point.X >= original.Right - edge ? 1 : 0;
            vertical = point.Y < original.Top + edge ? -1 : point.Y >= original.Bottom - edge ? 1 : 0;
            tracking = horizontal != 0 || vertical != 0 || !interactive(point);
        }

        void MoveTo(Point point)
        {
            if (!tracking) return;
            int dx = point.X - start.X, dy = point.Y - start.Y;
            Rectangle bounds;
            if (horizontal == 0 && vertical == 0)
            {
                bounds = original;
                bounds.Offset(dx,dy);
            }
            else
            {
                int width = Math.Max(window.MinimumSize.Width,original.Width + horizontal * dx);
                int height = Math.Max(window.MinimumSize.Height,original.Height + vertical * dy);
                bounds = new Rectangle(horizontal < 0 ? original.Right - width : original.Left,
                    vertical < 0 ? original.Bottom - height : original.Top,width,height);
            }
            if (window.Bounds != bounds) window.Bounds = bounds;
        }

        void Closed(object sender, EventArgs args) { Dispose(); }
        public void Dispose()
        {
            timer.Dispose();
            window.Disposed -= Closed;
        }
    }
}
