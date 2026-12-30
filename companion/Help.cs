// The Help tab. It shows the README, which is built into the exe, one topic at a time, so the two never disagree.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace HoboDeck
{
    class HelpTopic
    {
        public string Title, Slug;
        public bool Under;        // part of the topic above it
        public string Body = "";  // Markdown
    }

    static class Help
    {
        const string Repo = "https://github.com/kghunt/HoboDeck";
        static readonly string[] LeftOut = { "Building from source" };   // of no use inside the app

        static List<HelpTopic> topics;
        public static List<HelpTopic> Topics { get { return topics ?? (topics = Read(Readme())); } }

        static string Readme()
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("README.md"))
            {
                if (s == null) return "";
                using (var r = new StreamReader(s, Encoding.UTF8)) return r.ReadToEnd();
            }
        }

        // As GitHub makes them, for links such as #call-audio.
        public static string Slug(string title) { return Regex.Replace(title.ToLowerInvariant(), "[^a-z0-9 -]", "").Replace(' ', '-'); }

        public static List<HelpTopic> Read(string text)
        {
            text = Regex.Replace(text.Replace("\r", ""), "<p>.*?</p>", "", RegexOptions.Singleline);
            text = Regex.Replace(text, @"^!\[.*\)$", "", RegexOptions.Multiline);   // pictures
            var all = new List<HelpTopic> { new HelpTopic { Title = "Welcome", Slug = "welcome" } };
            foreach (string line in text.Split('\n'))
            {
                Match m = Regex.Match(line, "^(#{1,3}) (.+)$");
                if (m.Success && m.Groups[1].Length == 1) continue;
                if (m.Success) all.Add(new HelpTopic { Title = m.Groups[2].Value.Trim(), Slug = Slug(m.Groups[2].Value.Trim()), Under = m.Groups[1].Length == 3 });
                else all[all.Count - 1].Body += line + "\n";
            }
            all.RemoveAll(t => Array.IndexOf(LeftOut, t.Title) >= 0);
            return all;
        }

        // Where each kind of tile is explained.
        public static string For(string kind)
        {
            switch (kind)
            {
                case "": return "your-own-tiles";
                case "ctemp": case "fan": return "cpu-temperature-and-fans";
                case "cpu": case "ram": case "gpu": case "vram": case "gtemp": case "ping": case "clock": case "date": case "net": case "web": case "weather": return "readings";
                case "calendar": return "calendar";
                case "light": return "lights";
                case "pack": return "tile-packs";
                case "script": return "tiles-from-scripts";
                case "ha": return "home-assistant";
                case "twitch": return "twitch";
                case "steam": return "steam";
                case "epic": return "epic-games";
                case "server": return "game-servers";
                case "fps": return "frame-rate";
                case "gamedata": return "game-data";
                case "obs": case "obshealth": return "obs";
                case "sound": case "soundstop": return "sounds";
                case "calllive": case "callmic": case "callsnd": return "call-audio";
                case "whisper": case "dmic": case "dcall": return "the-discord-page";
                case "smart": return "smart-tiles";
                case "monitor": return "second-screen";
                case "submenu": case "callmenu": case "page": return "your-own-tiles";
                default: return "buttons";
            }
        }

        // Where a link leads: #topic inside the app, otherwise a web address.
        public static string Address(string link)
        {
            if (link.StartsWith("#") || link.StartsWith("http")) return link;
            if (link.StartsWith("../../")) return Repo + "/" + link.Substring(6);
            return Repo + "/tree/main/" + link;
        }
    }

    // Draws the parts of Markdown the README uses into a text box.
    class HelpText : RichTextBox
    {
        class Run { public int At, Length; public Font Font; public Color Colour; }
        class Go { public int At, Length; public string To; }
        class Part { public int At, Length, Indent, Hang, After; }

        public Action<string> Follow = delegate { };   // a #topic was clicked
        readonly List<Go> links = new List<Go>();
        readonly Font plain = new Font("Segoe UI", 9.5f), bold = new Font("Segoe UI Semibold", 9.5f), code = new Font("Consolas", 9.5f), big = new Font("Segoe UI Semibold", 15f);

        StringBuilder text;
        List<Run> runs;
        List<Part> parts;

        public HelpText()
        {
            ReadOnly = true;
            BorderStyle = BorderStyle.None;
            BackColor = Color.White;
            DetectUrls = false;
            ScrollBars = RichTextBoxScrollBars.Vertical;
            Cursor = Cursors.Default;
            MouseMove += (s, e) => { Cursor want = At(e.Location) == null ? Cursors.IBeam : Cursors.Hand; if (Cursor != want) Cursor = want; };
            MouseUp += (s, e) => {
                Go g = e.Button == MouseButtons.Left && SelectionLength == 0 ? At(e.Location) : null;
                if (g == null) return;
                if (g.To.StartsWith("#")) Follow(g.To.Substring(1)); else SetupForm.OpenPage(g.To);
            };
        }

        Go At(Point p)
        {
            int i = GetCharIndexFromPosition(p);
            Point c = GetPositionFromCharIndex(i);
            // The nearest letter can be far away, past the end of a line.
            if (Math.Abs(p.X - c.X) > 20 || p.Y < c.Y || p.Y > c.Y + 22) return null;
            return links.Find(g => i >= g.At && i < g.At + g.Length);
        }

        public void Show(HelpTopic topic, string[] words)
        {
            text = new StringBuilder();
            runs = new List<Run>();
            parts = new List<Part>();
            links.Clear();
            int from = text.Length;
            Write(topic.Title, big, Theme.Ink);
            End(from, 0, 0, 8);
            Blocks(topic.Body);

            SuspendLayout();
            Visible = false;
            Text = text.ToString();
            SelectAll();
            SelectionFont = plain;
            SelectionColor = Theme.Ink;
            foreach (Run r in runs) { Select(r.At, r.Length); SelectionFont = r.Font; SelectionColor = r.Colour; }
            foreach (Part p in parts)
            {
                Select(p.At, p.Length);
                SelectionIndent = p.Indent;
                SelectionHangingIndent = p.Hang;
                if (p.Hang > 0) SelectionTabs = new[] { p.Hang };
                Space(p.After);
            }
            // What was searched for stands out.
            string lower = text.ToString().ToLowerInvariant();
            foreach (string w in words)
                for (int i = lower.IndexOf(w, StringComparison.Ordinal); i >= 0; i = lower.IndexOf(w, i + w.Length, StringComparison.Ordinal)) { Select(i, w.Length); SelectionBackColor = Color.FromArgb(255, 236, 150); }
            Select(0, 0);
            Visible = true;
            ResumeLayout();
            ScrollToCaret();
        }

        void Blocks(string body)
        {
            var open = new List<string>();   // the lines of the paragraph or item so far
            string mark = null;              // "-", or "1." and so on
            Action flush = () => {
                if (open.Count > 0) Paragraph(string.Join(" ", open), mark);
                open.Clear();
                mark = null;
            };
            bool heading = false;            // in a table, whose first row names the columns
            foreach (string raw in body.Split('\n'))
            {
                string line = raw.Trim();
                if (line == "") { flush(); heading = false; continue; }
                if (line.StartsWith("|"))
                {
                    flush();
                    if (!heading) { heading = true; continue; }
                    if (Regex.IsMatch(line, @"^\|[ |:-]+\|$")) continue;
                    string[] cells = line.Trim('|').Split(new[] { " | " }, 2, StringSplitOptions.None);
                    Paragraph(cells[0].Trim(), null, 0);
                    if (cells.Length > 1) Paragraph(cells[1].Trim(), "");
                    continue;
                }
                Match item = Regex.Match(line, @"^(-|\d+\.) +(.*)$");
                if (item.Success && (!raw.StartsWith("   ") || open.Count == 0)) { flush(); mark = item.Groups[1].Value; open.Add(item.Groups[2].Value); }
                else open.Add(line);
            }
            flush();
        }

        void Paragraph(string s, string mark, int after = 7)
        {
            text.Append('\n');
            int from = text.Length;
            if (!string.IsNullOrEmpty(mark)) text.Append(mark == "-" ? "\u2022" : mark).Append('\t');
            Inline(s, plain, Theme.Ink);
            // A mark sits in the margin, with the text lined up beside it.
            End(from, mark == "" ? 14 : 0, string.IsNullOrEmpty(mark) ? 0 : 20, after);
        }

        void Inline(string s, Font font, Color colour)
        {
            int at = 0;
            foreach (Match m in Regex.Matches(s, @"\*\*(.+?)\*\*|`([^`]+)`|\[([^\]]+)\]\(([^)]+)\)"))
            {
                Write(s.Substring(at, m.Index - at), font, colour);
                at = m.Index + m.Length;
                if (m.Groups[1].Success) Inline(m.Groups[1].Value, bold, colour);
                else if (m.Groups[2].Success) Write(m.Groups[2].Value, code, Color.FromArgb(150, 50, 90));
                else
                {
                    int from = text.Length;
                    Inline(m.Groups[3].Value, font, Theme.Accent);
                    links.Add(new Go { At = from, Length = text.Length - from, To = Help.Address(m.Groups[4].Value) });
                }
            }
            Write(s.Substring(at), font, colour);
        }

        void Write(string s, Font font, Color colour)
        {
            if (s == "") return;
            if (font != plain || colour != Theme.Ink) runs.Add(new Run { At = text.Length, Length = s.Length, Font = font, Colour = colour });
            text.Append(s);
        }

        void End(int from, int indent, int hang, int after) { parts.Add(new Part { At = from, Length = text.Length - from, Indent = indent, Hang = hang, After = after }); }

        // The gap below a paragraph, which .NET has no property for.
        void Space(int points)
        {
            var f = new PARAFORMAT2 { Mask = 0x80, After = points * 20, Tabs = new int[32] };
            f.Size = System.Runtime.InteropServices.Marshal.SizeOf(f);
            SendMessage(Handle, 0x447, IntPtr.Zero, ref f);
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct PARAFORMAT2
        {
            public int Size; public uint Mask; public short Numbering, Effects; public int Start, Right, Offset; public short Align, TabCount;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValArray, SizeConst = 32)] public int[] Tabs;
            public int Before, After, Line; public short Style; public byte Rule, Outline; public short ShadeWeight, ShadeStyle, NumStart, NumStyle, NumTab, BorderSpace, BorderWidth, Borders;
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr w, int message, IntPtr a, ref PARAFORMAT2 b);
    }

    class HelpPage : Panel
    {
        readonly TextBox search = new TextBox { AccessibleName = "Search help" };
        readonly ListBox list = new ListBox { IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 26, BorderStyle = BorderStyle.None };
        readonly HelpText page = new HelpText();
        readonly Label none = new Label { Text = "Nothing found. Try another word.", ForeColor = SystemColors.GrayText, Visible = false };
        List<HelpTopic> shown = new List<HelpTopic>();
        bool filling;

        public HelpPage()
        {
            BackColor = Color.White;
            Controls.Add(new Label { Text = "Search", AutoSize = true, Location = new Point(11, 15) });
            search.SetBounds(62, 12, 176, 24);
            search.TextChanged += delegate { Fill(null); };
            Controls.Add(search);
            list.SetBounds(6, 46, 240, 508);
            list.DrawItem += (s, e) => {
                if (e.Index < 0) return;
                HelpTopic t = shown[e.Index];
                Theme.ListRow(e, (e.State & DrawItemState.Selected) != 0 ? Color.FromArgb(228, 231, 255) : Color.White);
                TextRenderer.DrawText(e.Graphics, t.Title, e.Font, new Rectangle(e.Bounds.X + (t.Under ? 24 : 8), e.Bounds.Y, e.Bounds.Width - (t.Under ? 28 : 12), e.Bounds.Height), Theme.Ink,
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            };
            list.SelectedIndexChanged += delegate { if (!filling) ShowPage(); };
            Controls.Add(list);
            var frame = new Panel { Bounds = new Rectangle(253, 0, 707, 560), BackColor = Color.White };
            page.SetBounds(20, 14, 684, 534);
            page.Follow = Open;
            frame.Controls.Add(page);
            none.SetBounds(20, 16, 500, 24);
            frame.Controls.Add(none);
            Controls.Add(frame);
            Paint += (s, e) => { using (var line = new Pen(Theme.Border)) e.Graphics.DrawLine(line, 252, 0, 252, Height); };
            VisibleChanged += delegate { if (Visible && list.Items.Count == 0 && search.Text == "") Fill("welcome"); };
        }

        string[] Words { get { return search.Text.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries); } }

        // Shows a topic by its slug.
        public void Open(string slug)
        {
            if (Help.Topics.Find(t => t.Slug == slug) == null) slug = "welcome";
            filling = true;
            search.Text = "";
            filling = false;
            Fill(slug);
        }

        void Fill(string slug)
        {
            if (filling) return;
            string[] words = Words;
            HelpTopic was = list.SelectedIndex >= 0 && list.SelectedIndex < shown.Count ? shown[list.SelectedIndex] : null;
            shown = Help.Topics.FindAll(t => { string all = (t.Title + " " + t.Body).ToLowerInvariant(); return Array.TrueForAll(words, all.Contains); });
            // The topics that say most about what was typed come first.
            if (words.Length > 0) shown = shown.OrderByDescending(t => Score(t, words)).ToList();
            filling = true;
            list.Items.Clear();
            foreach (HelpTopic t in shown) list.Items.Add(t.Title);
            int at = slug != null ? shown.FindIndex(t => t.Slug == slug) : words.Length > 0 ? 0 : shown.IndexOf(was);
            if (shown.Count > 0) list.SelectedIndex = Math.Max(0, at);
            filling = false;
            ShowPage();
        }

        static int Score(HelpTopic t, string[] words)
        {
            string title = t.Title.ToLowerInvariant(), body = t.Body.ToLowerInvariant(), phrase = string.Join(" ", words);
            // A row of a table named after it explains it, best of all one whose name begins with it.
            bool row = Regex.IsMatch(body, @"^\| \*\*[^|]*(?<!\w)" + Regex.Escape(phrase), RegexOptions.Multiline), first = Regex.IsMatch(body, @"^\| \*\*" + Regex.Escape(phrase), RegexOptions.Multiline);
            return (row ? 15 : 0) + (first ? 10 : 0) + words.Count(title.Contains) * 20 + (title == phrase ? 100 : 0) + Regex.Matches(body, @"(?<!\w)" + Regex.Escape(phrase)).Count * 3;
        }

        void ShowPage()
        {
            bool any = list.SelectedIndex >= 0;
            none.Visible = !any;
            if (any) page.Show(shown[list.SelectedIndex], Words); else page.Visible = false;
        }
    }
}
