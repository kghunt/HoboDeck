// One look for every HoboDeck window: the app icon, a dark header band, flat buttons and the deck's blue.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace HoboDeck
{
    // A tick box drawn as a sliding on/off switch, with its words on the left and the switch at the right-hand end.
    class Switch : CheckBox
    {
        public Switch()
        {
            SetStyle(ControlStyles.Opaque, false);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            AutoSize = false;
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            const int w = 38, h = 20;
            Graphics g = e.Graphics;
            var track = new Rectangle(Width - w - 1, (Height - h) / 2, w, h);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, track.Left - 6, Height), Enabled ? Theme.Ink : Theme.Muted,
                                  TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Theme.Round(track, h / 2))
            using (var fill = new SolidBrush(!Enabled ? Color.FromArgb(226, 228, 235) : Checked ? Theme.Accent : Color.FromArgb(188, 192, 206))) g.FillPath(fill, p);
            g.FillEllipse(Brushes.White, Checked ? track.Right - h + 3 : track.Left + 3, track.Top + 3, h - 6, h - 6);
            if (!Focused || !ShowFocusCues) return;
            track.Inflate(2, 2);
            using (GraphicsPath p = Theme.Round(track, h / 2 + 2)) using (var pen = new Pen(Theme.AccentDark)) g.DrawPath(pen, p);
        }
    }

    static class Theme
    {
        public static readonly Color Accent = Color.FromArgb(88, 101, 242);
        public static readonly Color AccentDark = Color.FromArgb(71, 82, 196);
        public static readonly Color Header = Color.FromArgb(30, 31, 38);
        public static readonly Color Back = Color.FromArgb(246, 247, 250);
        public static readonly Color Border = Color.FromArgb(208, 211, 222);
        public static readonly Color Muted = Color.FromArgb(105, 110, 128);
        public static readonly Color Ink = Color.FromArgb(32, 34, 42);

        public static GraphicsPath Round(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2;
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // The background of one line of a list in a side pane, rounded.
        public static void ListRow(DrawItemEventArgs e, Color colour)
        {
            e.Graphics.FillRectangle(Brushes.White, e.Bounds);
            Rectangle r = e.Bounds;
            r.Inflate(-2, -1);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var fill = new SolidBrush(colour)) using (GraphicsPath p = Round(r, 6)) e.Graphics.FillPath(fill, p);
        }

        // A small button that is only a symbol, for the row under a list.
        public static Button Symbol(string code, string says, ToolTip tip)
        {
            var b = new Button { FlatStyle = FlatStyle.Flat, Image = Icons.Draw("g:" + code, 15, Ink), AccessibleName = says, Cursor = Cursors.Hand, BackColor = Color.White };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(236, 238, 255);
            b.FlatAppearance.MouseDownBackColor = Color.FromArgb(222, 226, 255);
            tip.SetToolTip(b, says);
            return b;
        }

        static Icon icon;

        // The icon built into the exe, with every size in it.
        public static Icon AppIcon
        {
            get
            {
                if (icon == null)
                    using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("HoboDeck.ico"))
                        icon = s == null ? SystemIcons.Application : new Icon(s);
                return icon;
            }
        }

        // The size the tray wants, picked from the icon rather than shrunk from a big one.
        public static Icon TrayIcon { get { return new Icon(AppIcon, SystemInformation.SmallIconSize); } }

        // Call at the end of a window's setup, once its controls are in place.
        public static void Apply(Form form, string title, string subtitle)
        {
            form.Icon = AppIcon;
            form.BackColor = Back;
            form.ForeColor = Ink;
            if (form.Font.Name != "Segoe UI") form.Font = new Font("Segoe UI", 9f);

            // Make room for the header by moving everything down.
            int height = subtitle == null ? 46 : 58;
            form.SuspendLayout();
            foreach (Control c in form.Controls) c.Top += height;
            form.ClientSize = new Size(form.ClientSize.Width, form.ClientSize.Height + height);
            var header = new HeaderBand(title, subtitle) { Dock = DockStyle.Top, Height = height };
            form.Controls.Add(header);
            foreach (Control c in form.Controls) Style(c, form);
            CaptionsBehind(form);
            form.ResumeLayout();
            form.HandleCreated += delegate { DarkCaption(form.Handle); };
        }

        static void Style(Control c, Form form)
        {
            var button = c as Button;
            if (button != null && button.FlatStyle == FlatStyle.Standard)
            {
                // The button that does the window's job stands out; Close, Later and the rest do not.
                string t = button.Text;
                Button(button, t == "Connect" || t == "Install" || t == "Update now" || t == "OK");
            }
            var link = c as LinkLabel;
            if (link != null) { link.LinkColor = Accent; link.ActiveLinkColor = AccentDark; link.LinkBehavior = LinkBehavior.HoverUnderline; }
            else if (c is Label && c.ForeColor == SystemColors.GrayText) c.ForeColor = Muted;
            var box = c as TextBox;
            if (box != null && box.ScrollBars == ScrollBars.None) box.BorderStyle = BorderStyle.FixedSingle;
            else if (box != null) Frame(box);
            var list = c as ListBox;
            if (list != null && list.BorderStyle != BorderStyle.None) list.BorderStyle = BorderStyle.FixedSingle;
            if (c is CheckBox && !(c is Switch)) c.BackColor = Back;
            foreach (Control child in c.Controls) Style(child, form);
            CaptionsBehind(c);
        }

        // Windows' own thin border leaves a scroll bar outside it, so draw one round both, on whatever the box sits on.
        static void Frame(TextBox box)
        {
            box.BorderStyle = BorderStyle.None;
            box.SetBounds(box.Left + 1, box.Top + 1, box.Width - 2, box.Height - 2);
            box.Parent.Paint += (o, e) => {
                if (!box.Visible) return;
                using (var pen = new Pen(Color.FromArgb(100, 100, 100)))
                    e.Graphics.DrawRectangle(pen, box.Left - 1, box.Top - 1, box.Width + 1, box.Height + 1);
            };
            box.VisibleChanged += delegate { if (box.Parent != null) box.Parent.Invalidate(); };
        }

        // Captions are taller than their text, so keep them behind: they must never cover the edge of a box below.
        static void CaptionsBehind(Control parent)
        {
            var captions = new System.Collections.Generic.List<Control>();
            foreach (Control c in parent.Controls) if (c.GetType() == typeof(Label)) captions.Add(c);
            foreach (Control c in captions) c.SendToBack();
        }

        public static void Button(Button b, bool primary)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.UseVisualStyleBackColor = false;
            b.Cursor = Cursors.Hand;
            b.FlatAppearance.BorderSize = 1;
            if (primary)
            {
                b.BackColor = Accent;
                b.ForeColor = Color.White;
                b.FlatAppearance.BorderColor = Accent;
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(104, 116, 255);
                b.FlatAppearance.MouseDownBackColor = AccentDark;
            }
            else
            {
                b.BackColor = Color.White;
                b.ForeColor = Ink;
                b.FlatAppearance.BorderColor = Border;
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(236, 238, 255);
                b.FlatAppearance.MouseDownBackColor = Color.FromArgb(222, 226, 255);
            }
            // A disabled flat button keeps its colours, so dim it by hand.
            b.EnabledChanged += delegate {
                b.BackColor = !b.Enabled ? Color.FromArgb(232, 233, 238) : primary ? Accent : Color.White;
                b.FlatAppearance.BorderColor = !b.Enabled ? Border : primary ? Accent : Border;
            };
        }

        // The tray menu, in the same colours.
        public static void Menu(ToolStrip menu)
        {
            menu.Renderer = new ToolStripProfessionalRenderer(new MenuColours()) { RoundedEdges = false };
            menu.Font = new Font("Segoe UI", 9f);
        }

        class MenuColours : ProfessionalColorTable
        {
            public override Color MenuItemSelected { get { return Color.FromArgb(236, 238, 255); } }
            public override Color MenuItemBorder { get { return Color.FromArgb(200, 205, 255); } }
            public override Color MenuBorder { get { return Border; } }
            public override Color ToolStripDropDownBackground { get { return Color.White; } }
            public override Color ImageMarginGradientBegin { get { return Color.White; } }
            public override Color ImageMarginGradientMiddle { get { return Color.White; } }
            public override Color ImageMarginGradientEnd { get { return Color.White; } }
            public override Color SeparatorDark { get { return Color.FromArgb(226, 228, 235); } }
            public override Color SeparatorLight { get { return Color.White; } }
            public override Color CheckBackground { get { return Color.FromArgb(220, 224, 255); } }
            public override Color CheckSelectedBackground { get { return Color.FromArgb(200, 205, 255); } }
        }

        // Windows 11 can colour the title bar to match the header; older Windows ignores this.
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        static void DarkCaption(IntPtr hwnd)
        {
            try
            {
                int on = 1, caption = Header.R | Header.G << 8 | Header.B << 16, text = 0xFFFFFF;
                DwmSetWindowAttribute(hwnd, 20, ref on, 4);        // dark title bar
                DwmSetWindowAttribute(hwnd, 35, ref caption, 4);   // its colour
                DwmSetWindowAttribute(hwnd, 36, ref text, 4);      // its text
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        class HeaderBand : Control
        {
            readonly string title, subtitle;

            public HeaderBand(string title, string subtitle)
            {
                this.title = title;
                this.subtitle = subtitle;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                BackColor = Header;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.Clear(Header);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                int size = Math.Min(32, Height - 14);
                using (var art = new Icon(AppIcon, new Size(size * 2, size * 2)))
                using (Bitmap bmp = art.ToBitmap())
                    g.DrawImage(bmp, new Rectangle(14, (Height - size) / 2, size, size));
                int x = 14 + size + 12;
                using (var big = new Font("Segoe UI Semibold", 11.5f))
                using (var small = new Font("Segoe UI", 8.5f))
                {
                    if (subtitle == null)
                        TextRenderer.DrawText(g, title, big, new Rectangle(x, 0, Width - x - 10, Height), Color.White,
                                              TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    else
                    {
                        TextRenderer.DrawText(g, title, big, new Point(x, Height / 2 - 21), Color.White);
                        TextRenderer.DrawText(g, subtitle, small, new Rectangle(x, Height / 2 + 1, Width - x - 10, 20), Color.FromArgb(160, 165, 182),
                                              TextFormatFlags.EndEllipsis);
                    }
                }
                using (var line = new Pen(Accent, 2)) g.DrawLine(line, 0, Height - 1, Width, Height - 1);
            }
        }
    }
}
