using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MusicRoom
{
    // Painted controls remain sharp at fractional display scales and expose standard button semantics.
    internal sealed class VideoButton : Button
    {
        internal string Glyph;
        bool hot;
        internal VideoButton(string glyph, string label)
        {
            Glyph = glyph;
            AccessibleName = label;
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float size = Math.Min(Width, Height);
            g.TranslateTransform(Width/2f, Height/2f);
            g.ScaleTransform(size/40, size/40);
            bool play = Glyph == "play" || Glyph == "pause";
            var white = Enabled ? Color.WhiteSmoke : Color.DimGray;
            var color = play ? Parent.BackColor : white;
            using (var fill = new SolidBrush(color))
            using (var pen = new Pen(color, 1.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                if (play || hot || (Focused && ShowFocusCues))
                {
                    var bg = play ? (hot ? VideoTransport.Accent : white) : Color.FromArgb(49,57,72);
                    using (var brush = new SolidBrush(bg)) g.FillEllipse(brush, -18,-18,36,36);
                }
                if (Focused && ShowFocusCues)
                    using (var focus = new Pen(VideoTransport.Accent,1.4f)) g.DrawEllipse(focus,-19,-19,38,38);
                switch (Glyph)
                {
                    case "pause": g.FillRectangle(fill,-6,-7,4,14); g.FillRectangle(fill,2,-7,4,14); break;
                    case "play": g.FillPolygon(fill,new[] {new Point(-5,-8), new Point(8,0), new Point(-5,8)}); break;
                    case "close": g.DrawLine(pen,-6,-6,6,6); g.DrawLine(pen,6,-6,-6,6); break;
                    case "back": g.DrawLines(pen, new[] { new Point(3,-7), new Point(-4,0), new Point(3,7) }); break;
                    case "rewind": case "forward":
                        bool back = Glyph == "rewind";
                        if (back) g.ScaleTransform(-1,1);
                        g.DrawArc(pen,-10,-9,20,20,-26,300);
                        g.DrawLines(pen, new[] { new Point(1,-13), new Point(5,-9), new Point(1,-6) });
                        if (back) g.ScaleTransform(-1,1);
                        using (var f = new Font("Segoe UI",10,FontStyle.Bold,GraphicsUnit.Pixel))
                        using (var center = new StringFormat {Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center})
                            g.DrawString("10",f,fill,0,1,center);
                        break;
                    case "mute": case "sound":
                        g.FillPolygon(fill,new[] {new Point(-10,-3),new Point(-6,-3),new Point(0,-8),new Point(0,8),new Point(-6,3),new Point(-10,3)});
                        if (Glyph == "mute") { g.DrawLine(pen,4,-3,10,3); g.DrawLine(pen,4,3,10,-3); }
                        else { g.DrawArc(pen,-4,-5,10,10,-48,96); g.DrawArc(pen,-8,-9,18,18,-48,96); }
                        break;
                    case "more":
                        for (int i=-1;i<=1;i++) g.FillEllipse(fill,i*7-2,-2,4,4);
                        break;
                    case "cc": case "pip": case "return":
                        g.DrawRectangle(pen,-10,-7,20,14);
                        if (Glyph == "cc") {
                            g.DrawLine(pen,-6,0,-3,0); g.DrawLine(pen,1,0,6,0);
                            g.DrawLine(pen,-6,3,1,3); g.DrawLine(pen,5,3,6,3);
                        } else if (Glyph == "pip") g.FillRectangle(fill,0,0,8,5);
                        else g.DrawLines(pen,new[] {new Point(-5,2),new Point(0,-3),new Point(5,2)});
                        break;
                    case "fullscreen": case "exit":
                        for (int i=0;i<4;i++) {
                            if (Glyph == "fullscreen") g.DrawLines(pen,new[] {new Point(3,-9),new Point(9,-9),new Point(9,-3)});
                            else g.DrawLines(pen,new[] {new Point(9,-4),new Point(4,-4),new Point(4,-9)});
                            g.RotateTransform(90);
                        }
                        break;
                }
            }
        }
    }

    internal sealed class VideoSlider : Control
    {
        readonly int maximum;
        int value;
        internal int Value
        {
            get { return value; }
            set {
                int target = Math.Min(maximum, Math.Max(0,value));
                if (target == this.value) return;
                this.value = target;
                AccessibleDescription = Math.Round(100.0 * target / maximum) + "%";
                Invalidate();
            }
        }
        internal event Action<int> Commit, Preview;
        internal VideoSlider(string name, int max)
        {
            maximum = max;
            AccessibleName = name;
            AccessibleRole = AccessibleRole.Slider;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            TabStop = true;
            SetStyle(ControlStyles.Selectable | ControlStyles.ResizeRedraw,true);
        }
        int Pad { get { return Math.Max(5,Height/4); } }
        void Slide(int x)
        {
            Value = (int)Math.Round(maximum * (x - Pad) / (double)Math.Max(1,Width - 2 * Pad));
            if (Preview != null) Preview(Value);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { Focus(); Capture = true; Slide(e.X); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Capture && e.Button == MouseButtons.Left) Slide(e.X);
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { Slide(e.X); Capture = false; if (Commit != null) Commit(Value); }
            base.OnMouseUp(e);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int y = Height/2, p = Pad;
            float x = p + (Width-2*p) * Value / (float)maximum;
            using (var pen = new Pen(Color.FromArgb(78,85,98),Math.Max(3,p*.65f)) { StartCap=LineCap.Round, EndCap=LineCap.Round })
            {
                g.DrawLine(pen,p,y,Width-p,y);
                if (Enabled) {
                    pen.Color = VideoTransport.Accent;
                    g.DrawLine(pen,p,y,x,y);
                    var radius = Capture || Focused ? p : p * .8f;
                    g.FillEllipse(Brushes.WhiteSmoke,x-radius,y-radius,2*radius,2*radius);
                }
            }
        }
    }

    internal sealed class VideoTransport : Panel
    {
        internal static readonly Color Accent = Color.FromArgb(113,206,255);
        internal readonly VideoButton Back = new VideoButton("back","Back to library"),
            Previous = new VideoButton("rewind","Back 10 seconds"), Play = new VideoButton("pause","Pause"),
            Next = new VideoButton("forward","Forward 10 seconds"), Mute = new VideoButton("sound","Mute"),
            Captions = new VideoButton("cc","Subtitles"), Options = new VideoButton("more","More options"),
            Pip = new VideoButton("pip","Picture in Picture"), Full = new VideoButton("fullscreen","Fullscreen");
        internal readonly VideoSlider Timeline = new VideoSlider("Playback position",10000) { Enabled = false },
            Volume = new VideoSlider("Volume",100) { Value = 100 };
        internal readonly Label Elapsed = new Label { Text = "Opening video…", TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.Gainsboro };
        internal readonly Label Title = new Label { AutoEllipsis=true, TextAlign=ContentAlignment.MiddleCenter, UseMnemonic=false, ForeColor=Color.WhiteSmoke };
        readonly ToolTip hints = new ToolTip { InitialDelay = 450, ReshowDelay = 100, AutoPopDelay = 1500 };
        internal bool Floating, HasOptions;
        internal VideoTransport()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(19,23,31);
            Font = new Font("Segoe UI",10);
            Controls.AddRange(new Control[] {Timeline,Back,Previous,Play,Next,Elapsed,Title,Mute,Volume,Captions,Options,Pip,Full});
            foreach (Control c in Controls) if (c is VideoButton) hints.SetToolTip(c,c.AccessibleName);
        }
        internal void Icon(VideoButton button, string glyph, string label)
        {
            if (button.Glyph == glyph) return;
            button.Glyph = glyph;
            button.AccessibleName = label;
            hints.SetToolTip(button, label);
            button.Invalidate();
        }
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (Parent == null || Width < 2 || Title == null) return;
            // Compact layout keeps essential controls accessible at the minimum PiP size.
            int unit = Math.Max(24,Math.Min(Height * 10 / 19, Width / (Floating ? 7 : 8)));
            int inset = unit / 3, y = Height - unit - unit / 5;
            Timeline.SetBounds(inset, 2, Width - 2*inset, Math.Max(16,y-3));
            int x = inset;
            bool compact = Width < unit * 16;
            foreach (var button in new [] {Back,Previous,Play,Next})
            {
                bool show = button != Back || !Floating || Width >= unit * 7;
                button.Visible = show;
                if (!show) continue;
                button.SetBounds(x,y,unit,unit);
                x += unit;
            }
            int right = Width - inset;
            foreach (var button in new [] { Full,Pip,Options,Captions,Mute })
            {
                bool show = button == Pip || button == Mute || (button == Full && !Floating) ||
                    (button == Options && HasOptions && !compact) || (button == Captions && !compact);
                button.Visible = show;
                if (!show) continue;
                if (button == Mute && !compact)
                {
                    int volumeWidth = unit * 2;
                    right -= volumeWidth;
                    Volume.SetBounds(right,y + unit / 5, volumeWidth, unit * 3 / 5);
                    right -= unit / 4;
                }
                button.SetBounds(right-=unit,y,unit,unit);
            }
            Volume.Visible = !compact;
            int gap = right - x;
            int timeWidth = unit * 4;
            Elapsed.Visible = gap >= timeWidth;
            Elapsed.SetBounds(x + unit/4,y,Math.Max(0,Math.Min(gap,timeWidth)),unit);
            Title.Visible = gap > timeWidth + unit * 3;
            Title.SetBounds(x + timeWidth + unit/4,y,Math.Max(0,gap - timeWidth - unit/2),unit);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) hints.Dispose();
            base.Dispose(disposing);
        }
    }
}
