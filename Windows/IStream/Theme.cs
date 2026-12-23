using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace IStream.Windows
{
    internal enum NavigationIcon { None, Brand, Movies, Television, Anime, Watchlist, History, Downloads, Settings }

    internal static class Theme
    {
        internal static bool OLED { get; set; }
        internal static Color Background { get { return OLED ? Color.Black : Color.FromArgb(11, 20, 37); } }
        internal static Color Surface { get { return OLED ? Color.FromArgb(22, 22, 23) : Color.FromArgb(27, 42, 69); } }
        internal static readonly Color Ink = Color.FromArgb(242, 247, 255);
        internal static readonly Color Muted = Color.FromArgb(186, 203, 224);
        internal static readonly Color Accent = Color.FromArgb(171, 227, 255);
        internal static readonly Color Selection = Color.FromArgb(49, 81, 108);
        internal static readonly Font Body = new Font("Segoe UI", 10);
        internal static readonly Font Heading = new Font("Segoe UI Semibold", 16);
        internal static readonly Font Tab = new Font("Segoe UI Semibold", 9.5f);
        internal static readonly Font CardTitle = new Font("Segoe UI Semibold", 10);
        internal static readonly Font Small = new Font("Segoe UI", 9);

        internal static Button Button(string text, Action action)
        {
            var button = new GlassButton { Text = text, Size = Size.Empty, AutoSize = true, MinimumSize = new Size(0, 33),
                ForeColor = Ink, Padding = new Padding(7, 2, 7, 2), Margin = new Padding(2) };
            button.Click += delegate { action(); };
            return button;
        }

        internal static Label Text(string text, Font font = null)
        {
            return new Label { Text = text, AutoSize = true, ForeColor = Ink, Font = font ?? Body, UseMnemonic = false };
        }

        internal static ComboBox Combo(string name, int width = 180)
        {
            var box = new ComboBox { AccessibleName = name, Width = width, DropDownStyle = ComboBoxStyle.DropDownList,
                DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = Body.Height + 3, FlatStyle = FlatStyle.Flat,
                BackColor = Surface, ForeColor = Ink };
            box.DrawItem += delegate(object sender, DrawItemEventArgs args)
            {
                var selected = (args.State & DrawItemState.Selected) != 0;
                using (var fill = new SolidBrush(selected ? Selection : Surface))
                    args.Graphics.FillRectangle(fill, args.Bounds);
                if (args.Index < 0 || args.Index >= box.Items.Count) return;
                TextRenderer.DrawText(args.Graphics, box.GetItemText(box.Items[args.Index]), Body, args.Bounds,
                    box.Enabled ? Ink : Muted, TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                args.DrawFocusRectangle();
            };
            return box;
        }

        internal static FlowLayoutPanel Tools()
        {
            return new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
                WrapContents = true, Margin = Padding.Empty, Padding = new Padding(0, 4, 0, 4) };
        }

        internal static GraphicsPath Rounded(Rectangle area, int radius)
        {
            var path = new GraphicsPath();
            int size = Math.Min(radius * 2, Math.Min(area.Width, area.Height));
            if (size <= 0) return path;
            path.AddArc(area.Left, area.Top, size, size, 180, 90);
            path.AddArc(area.Right - size, area.Top, size, size, 270, 90);
            path.AddArc(area.Right - size, area.Bottom - size, size, size, 0, 90);
            path.AddArc(area.Left, area.Bottom - size, size, size, 90, 90);
            path.CloseFigure();
            return path;
        }

        internal static void DrawCover(Graphics graphics, Image art, Rectangle area, int radius)
        {
            if (area.Width < 1 || area.Height < 1) return;
            using (var path = Rounded(area, radius))
            using (var placeholder = new LinearGradientBrush(area, Color.FromArgb(49, 82, 104), Background, 55f))
            {
                graphics.FillPath(placeholder, path);
                if (art == null) return;
                float scale = Math.Max((float)area.Width / art.Width, (float)area.Height / art.Height);
                float width = area.Width / scale, height = area.Height / scale;
                var state = graphics.Save();
                graphics.SetClip(path, CombineMode.Intersect);
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(art, area, (art.Width - width) / 2, (art.Height - height) / 2, width, height, GraphicsUnit.Pixel);
                graphics.Restore(state);
            }
        }

        internal static void DrawIcon(Graphics graphics, NavigationIcon icon, Point origin, Color color, int size = 16)
        {
            var state = graphics.Save();
            graphics.TranslateTransform(origin.X, origin.Y);
            graphics.ScaleTransform(size / 16f, size / 16f);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(color, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var brush = new SolidBrush(color))
            {
                switch (icon)
                {
                    case NavigationIcon.Brand:
                        graphics.FillRectangle(brush, 0, 2, 16, 12);
                        using (var cutout = new SolidBrush(Background))
                            graphics.FillPolygon(cutout, new[] { new Point(6, 5), new Point(11, 8), new Point(6, 11) });
                        break;
                    case NavigationIcon.Movies:
                        graphics.DrawRectangle(pen, 1, 2, 14, 12);
                        graphics.DrawLine(pen, 4, 2, 4, 14);
                        graphics.DrawLine(pen, 12, 2, 12, 14);
                        graphics.DrawLine(pen, 1, 8, 4, 8);
                        graphics.DrawLine(pen, 12, 8, 15, 8);
                        break;
                    case NavigationIcon.Television:
                        graphics.DrawRectangle(pen, 1, 2, 14, 10);
                        graphics.DrawLine(pen, 5, 15, 11, 15);
                        break;
                    case NavigationIcon.Anime:
                        graphics.FillPolygon(brush, new[] { new Point(8, 0), new Point(10, 6), new Point(16, 8), new Point(10, 10),
                            new Point(8, 16), new Point(6, 10), new Point(0, 8), new Point(6, 6) });
                        break;
                    case NavigationIcon.Watchlist:
                        graphics.DrawPolygon(pen, new[] { new Point(4, 1), new Point(12, 1), new Point(12, 15), new Point(8, 12), new Point(4, 15) });
                        break;
                    case NavigationIcon.History:
                        graphics.DrawEllipse(pen, 1, 1, 14, 14);
                        graphics.DrawLines(pen, new[] { new Point(8, 4), new Point(8, 8), new Point(11, 9) });
                        break;
                    case NavigationIcon.Downloads:
                        graphics.DrawLine(pen, 8, 1, 8, 10);
                        graphics.DrawLines(pen, new[] { new Point(4, 7), new Point(8, 11), new Point(12, 7) });
                        graphics.DrawLines(pen, new[] { new Point(1, 11), new Point(1, 14), new Point(15, 14), new Point(15, 11) });
                        break;
                    case NavigationIcon.Settings:
                        graphics.DrawEllipse(pen, 2, 2, 12, 12);
                        graphics.DrawEllipse(pen, 6, 6, 4, 4);
                        graphics.DrawLine(pen, 8, 0, 8, 2);
                        graphics.DrawLine(pen, 0, 8, 2, 8);
                        graphics.DrawLine(pen, 14, 8, 16, 8);
                        graphics.DrawLine(pen, 8, 14, 8, 16);
                        break;
                }
            }
            graphics.Restore(state);
        }

        internal static ListBox List(string name)
        {
            var list = new ListBox { AccessibleName = name, Dock = DockStyle.Fill, BackColor = Background,
                ForeColor = Ink, BorderStyle = BorderStyle.None,
                IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = Body.Height * 2 + 9 };
            list.DrawItem += (_, args) =>
            {
                if (args.Index < 0 || args.Index >= list.Items.Count) return;
                bool selected = (args.State & DrawItemState.Selected) != 0;
                using (var brush = new SolidBrush(selected ? Selection :
                    args.Index % 2 == 0 ? Surface : Background))
                    args.Graphics.FillRectangle(brush, args.Bounds);
                var text = Rectangle.Inflate(args.Bounds, -8, -3);
                TextRenderer.DrawText(args.Graphics, list.Items[args.Index].ToString(), Body, text, selected ? Accent : Ink,
                    TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
                args.DrawFocusRectangle();
            };
            return list;
        }
    }

    // Keep the child’s native scroll range, focus handling and mouse wheel.
    // Its client area fills this viewport, placing only the scrollbars outside it.
    internal sealed class ScrollViewport : Panel
    {
        internal ScrollViewport(Control content)
        {
            Margin = content.Margin;
            if (content.Dock == DockStyle.Fill) Dock = DockStyle.Fill;
            else Size = content.Size;
            content.Dock = DockStyle.None;
            content.Location = Point.Empty;
            int gutter = SystemInformation.VerticalScrollBarWidth;
            var list = content as ListBox;
            if (list != null)
            {
                list.BorderStyle = BorderStyle.None;
                list.IntegralHeight = false;
                list.ScrollAlwaysVisible = true;
            }
            else
            {
                // Even when there is no scrollbar, wrapping must stay inside the viewport.
                content.Padding += new Padding(0, 0, gutter, 0);
            }
            int bottom = list != null && list.HorizontalScrollbar ? SystemInformation.HorizontalScrollBarHeight : 0;
            Controls.Add(content);
            Action fit = () => content.Size = new Size(ClientSize.Width + gutter, ClientSize.Height + bottom);
            SizeChanged += delegate { fit(); };
            fit();
        }
    }

    internal class GlassButton : Button
    {
        bool hovered, down, selected;
        internal bool IsNavigation { get; set; }
        internal NavigationIcon Icon { get; set; }
        internal bool Selected
        {
            get { return selected; }
            set { selected = value; Invalidate(); }
        }

        internal GlassButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Theme.Surface;
            Cursor = Cursors.Hand;
            UseVisualStyleBackColor = false;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = down = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); down = true; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); down = false; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 2 || Height < 2) return;
            e.Graphics.Clear(Theme.Background);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var area = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var shape = Theme.Rounded(area, 9))
            using (var fill = new SolidBrush(selected || down ? Theme.Selection : hovered ? Color.FromArgb(43, 57, 86) :
                IsNavigation ? Theme.Background : Theme.Surface))
            using (var edge = new Pen(Focused && ShowFocusCues ? Theme.Accent : hovered || selected ?
                Color.FromArgb(140, Theme.Accent) : Color.FromArgb(IsNavigation ? 0 : 32, Theme.Ink)))
            {
                e.Graphics.FillPath(fill, shape);
                e.Graphics.DrawPath(edge, shape);
            }
            DrawContent(e.Graphics, area);
        }

        protected virtual void DrawContent(Graphics graphics, Rectangle area)
        {
            area.Inflate(-Padding.Horizontal / 2, 0);
            var ink = !Enabled ? Theme.Muted : selected && IsNavigation ? Theme.Accent : ForeColor;
            if (Icon != NavigationIcon.None)
            {
                Theme.DrawIcon(graphics, Icon, new Point(area.X + 1, (area.Height - 16) / 2), ink);
                area.X += 22;
                area.Width -= 22;
            }
            TextRenderer.DrawText(graphics, Text, Font, area, ink,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
                (UseMnemonic ? TextFormatFlags.Default : TextFormatFlags.NoPrefix) |
                (TextAlign == ContentAlignment.MiddleLeft ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter));
        }
    }

    internal sealed class PosterButton : GlassButton
    {
        readonly string year;
        readonly string title;
        Image art;
        internal PosterButton(Title item, Action open)
        {
            Size = new Size(136, 248);
            UseMnemonic = false;
            Margin = new Padding(1, 2, 8, 13);
            title = item.Name;
            year = item.Year ?? "";
            Text = title;
            AccessibleName = String.IsNullOrEmpty(year) ? title : title + ", " + year;
            Click += delegate { open(); };
        }

        internal void SetArt(Image image) { art = image; Invalidate(); }

        protected override void DrawContent(Graphics graphics, Rectangle area)
        {
            var image = new Rectangle(6, 6, Width - 12, Height - 73);
            Theme.DrawCover(graphics, art, image, 8);
            if (art == null)
                Theme.DrawIcon(graphics, NavigationIcon.Brand, new Point(image.Left + (image.Width - 28) / 2,
                    image.Top + (image.Height - 28) / 2), Theme.Muted, 28);
            var name = new Rectangle(8, image.Bottom + 6, Width - 16, 39);
            TextRenderer.DrawText(graphics, title, Theme.CardTitle, name, Theme.Ink,
                TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(graphics, year, Theme.Small,
                new Rectangle(8, Height - 20, Width - 16, 17), Theme.Muted, TextFormatFlags.NoPrefix);
        }
    }
}
