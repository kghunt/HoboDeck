// The look of the Settings, Call audio and Connections tabs: titled white cards of rows. Rows and cards that are not
// needed are left out, and the rest close up.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace HoboDeck
{
    class CardPage : Panel
    {
        public const int First = 0, Second = 1, Across = 2;   // where a card goes
        const int Margins = 14, Widest = 458, Inside = 14, Gap = 10;
        int Column = Widest;

        // A title with an explanation under it, and controls at the right-hand end; or one control the width of the card.
        public class Row
        {
            internal Label Title, Under;
            internal Control Full;
            internal Control[] Ends;
            internal bool Shown = true;
            internal int Height;

            internal IEnumerable<Control> All()
            {
                if (Title != null) yield return Title;
                if (Full != null) yield return Full;
                if (Ends != null) foreach (Control c in Ends) yield return c;
                if (Under != null) yield return Under;
            }
        }

        public class Card
        {
            internal Label Heading;
            internal int Where;
            internal bool Shown = true;
            internal Rectangle Box;
            internal readonly List<Row> Rows = new List<Row>();
            internal CardPage Page;

            public Row Add(string title, string under, params Control[] ends)
            {
                return Put(new Row { Title = title == null ? null : Page.Words(title, Theme.Ink), Under = under == null ? null : Page.Words(under, Theme.Muted), Ends = ends });
            }

            // A switch, which has its own words, or anything else that fills the row.
            public Row Fill(Control full, string under = null)
            {
                return Put(new Row { Full = full, Under = under == null ? null : Page.Words(under, Theme.Muted) });
            }

            Row Put(Row r)
            {
                foreach (Control c in r.All())
                {
                    if (c is TrackBar || c is LinkLabel) c.BackColor = Color.White;
                    if (c.Parent == null) Page.Controls.Add(c);
                }
                Rows.Add(r);
                return r;
            }
        }

        readonly List<Card> cards = new List<Card>();
        bool dirty = true;

        public CardPage()
        {
            DoubleBuffered = true;
            AutoScroll = true;   // for when the cards are taller than the window
            Font = new Font("Segoe UI", 9f);   // as the window's, so text measures the same before it is on screen
        }

        Label Words(string text, Color colour) { return new Label { Text = text, ForeColor = colour, BackColor = Color.White, UseMnemonic = false }; }

        protected Card Group(int where, string title)
        {
            var c = new Card { Where = where, Page = this, Heading = title == null ? null : new Label { Text = title, AutoSize = true, Font = new Font("Segoe UI Semibold", 10f) } };
            if (c.Heading != null) Controls.Add(c.Heading);
            cards.Add(c);
            return c;
        }

        protected void Show(bool on, params Row[] rows) { foreach (Row r in rows) if (r.Shown != on) { r.Shown = on; dirty = true; } }
        protected void Show(bool on, params Card[] which) { foreach (Card c in which) if (c.Shown != on) { c.Shown = on; dirty = true; } }

        // Changes the explanation under a row's title.
        protected void Say(Row r, string text)
        {
            if (r.Under.Text == text) return;
            r.Under.Text = text;
            dirty = true;
        }

        static int High(Label l, int width)
        {
            l.Width = width;
            l.Height = TextRenderer.MeasureText(l.Text, l.Font, new Size(width - 10, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 2;
            return l.Height;
        }

        // Puts everything in its place, if anything has changed since last time.
        protected void Arrange()
        {
            if (!dirty) return;
            dirty = false;
            SuspendLayout();
            Point was = AutoScrollPosition;
            AutoScrollPosition = Point.Empty;   // controls are placed as if at the top
            Column = Widest;
            if (Place() > Height) { Column = Widest - 10; Place(); }   // room for the scroll bar
            ResumeLayout();
            if (was.Y != 0) AutoScrollPosition = new Point(0, -was.Y);
            Invalidate();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (cards.Count == 0) return;
            dirty = true;
            Arrange();
        }

        protected override void OnScroll(ScrollEventArgs e) { base.OnScroll(e); Invalidate(); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(); }

        // Returns how far down the cards go.
        int Place()
        {
            var y = new[] { 12, 12 };
            foreach (Card c in cards)
            {
                bool on = c.Shown && c.Rows.Exists(r => r.Shown), both = c.Where == Across;
                if (c.Heading != null) c.Heading.Visible = on;
                foreach (Row r in c.Rows) foreach (Control x in r.All()) x.Visible = on && r.Shown;
                c.Box = Rectangle.Empty;
                if (!on) continue;
                int left = c.Where == Second ? Margins + Column + 16 : Margins, wide = both ? Column * 2 + 16 : Column;
                int top = both ? Math.Max(y[0], y[1]) : y[c.Where];
                if (c.Heading != null) { c.Heading.Location = new Point(left - 2, top); top += 25; }
                int at = top;
                foreach (Row r in c.Rows)
                {
                    if (!r.Shown) continue;
                    Lay(r, left + Inside, at, wide - Inside * 2);
                    at += r.Height;
                }
                c.Box = new Rectangle(left, top, wide, at - top);
                at += 14;
                if (both) y[0] = y[1] = at; else y[c.Where] = at;
            }
            return Math.Max(y[0], y[1]) - 13;
        }

        static void Lay(Row r, int x, int y, int wide)
        {
            const int pad = 8;
            if (r.Full != null)
            {
                r.Full.SetBounds(x, y + pad, wide, r.Full.Height);
                int low = r.Full.Bottom;
                if (r.Under != null) { High(r.Under, r.Full is Switch ? wide - 50 : wide); r.Under.Location = new Point(x - 3, low + (r.Full is Switch ? 1 : 5)); low = r.Under.Bottom; }
                r.Height = low + pad - y;
                return;
            }
            int ends = 0, tallest = 0;
            foreach (Control c in r.Ends) { ends += c.Width + Gap; tallest = Math.Max(tallest, c.Height); }
            int room = wide - ends, words = 0;
            if (r.Title != null) words += High(r.Title, room);
            if (r.Under != null) words += High(r.Under, room);
            int inner = Math.Max(24, Math.Max(words, tallest)), from = y + pad + (inner - words) / 2;
            if (r.Title != null) { r.Title.Location = new Point(x - 3, from); from += r.Title.Height; }
            if (r.Under != null) r.Under.Location = new Point(x - 3, from);
            int right = x + wide;
            for (int i = r.Ends.Length - 1; i >= 0; i--)
            {
                Control c = r.Ends[i];
                c.Location = new Point(right - c.Width, y + pad + (inner - c.Height) / 2);
                right -= c.Width + Gap;
            }
            r.Height = inner + pad * 2;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            Point by = AutoScrollPosition;
            Rectangle clip = e.ClipRectangle;
            clip.Offset(-by.X, -by.Y);
            g.TranslateTransform(by.X, by.Y);
            using (var line = new Pen(Theme.Border))
                foreach (Card c in cards)
                {
                    if (c.Box.IsEmpty || !c.Box.IntersectsWith(clip)) continue;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (GraphicsPath p = Theme.Round(c.Box, 8)) { g.FillPath(Brushes.White, p); g.DrawPath(line, p); }
                    g.SmoothingMode = SmoothingMode.Default;
                    int y = c.Box.Top;
                    foreach (Row r in c.Rows)
                    {
                        if (!r.Shown) continue;
                        if (y > c.Box.Top) g.DrawLine(line, c.Box.Left + 1, y, c.Box.Right - 1, y);
                        y += r.Height;
                    }
                }
        }

        // The parts most rows end with.
        protected static ComboBox List(int width) { return new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = width }; }
        protected static Switch Flip(string text, bool auto = true) { return new Switch { Text = text, AutoCheck = auto, Height = 24 }; }
        protected static Label Value(int width) { return new Label { Size = new Size(width, 18), BackColor = Color.White, TextAlign = ContentAlignment.MiddleRight, AutoEllipsis = true, UseMnemonic = false }; }
        protected static Button Press(string text, int width, Action action)
        {
            var b = new Button { Text = text, Size = new Size(width, 28) };
            b.Click += delegate { action(); };
            return b;
        }
        protected static TrackBar Slide(int min, int max, int width, string name)
        {
            return new TrackBar { Minimum = min, Maximum = max, TickStyle = TickStyle.None, AutoSize = false, Size = new Size(width, 26), AccessibleName = name };
        }
    }
}
