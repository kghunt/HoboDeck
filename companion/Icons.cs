// Tile icons: symbols from Windows' own icon font, or pictures, turned into the small images the deck draws.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace HoboDeck
{
    // 40 by 40 pixels, two to a byte: 16 strengths of white, or 15 colours and see-through.
    class IconData
    {
        public const int Size = 40;
        public string Key;
        public bool Mask;
        public ushort[] Palette = new ushort[16];
        public byte[] Pixels = new byte[Size * Size / 2];

        public void Set(int i, int v) { Pixels[i / 2] |= (byte)(i % 2 == 0 ? v << 4 : v); }

        // The deck asks for an icon by this, so the same picture is only ever sent once.
        public IconData Finish()
        {
            var all = new byte[1 + 32 + Pixels.Length];
            all[0] = (byte)(Mask ? 1 : 0);
            Buffer.BlockCopy(Palette, 0, all, 1, 32);
            Pixels.CopyTo(all, 33);
            Key = UsbUpdate.Crc32(all, all.Length).ToString("x8");
            return this;
        }

        // As the deck's ICON and I lines. See the top of the sketch.
        public List<string> Lines()
        {
            var colours = new StringBuilder();
            foreach (ushort c in Palette) colours.Append(c.ToString("x4"));
            var lines = new List<string> { "ICON\t" + Key + "\t" + (Mask ? "M" : "P") + "\t" + colours };
            for (int at = 0; at < Pixels.Length; at += 150)
                lines.Add("I\t" + Key + "\t" + at + "\t" + Convert.ToBase64String(Pixels, at, Math.Min(150, Pixels.Length - at)));
            return lines;
        }
    }

    // A tile's icon setting is empty for none, "auto" for the usual one for what it does, "g:E720" for a symbol from
    // Windows' icon font, "s:2600" for one from Segoe UI Symbol, or "i:" and a small PNG in base64. One that fills
    // the tile is "f:" and a JPEG: see Pictures.
    static class Icons
    {
        // Codes are the same in Segoe MDL2 Assets (Windows 10) and Segoe Fluent Icons (Windows 11).
        public static readonly string[][] Symbols = {
            new[] { "E768", "Play" }, new[] { "E769", "Pause" }, new[] { "E71A", "Stop" }, new[] { "E892", "Previous" }, new[] { "E893", "Next" },
            new[] { "E767", "Volume" }, new[] { "E74F", "Mute" }, new[] { "E720", "Microphone" }, new[] { "E7F6", "Headphones" }, new[] { "EC4F", "Music" },
            new[] { "E714", "Video" }, new[] { "E722", "Camera" }, new[] { "E7C8", "Record" }, new[] { "EB9F", "Picture" }, new[] { "E8B2", "Film" },
            new[] { "E7FC", "Game" }, new[] { "E7F4", "Screen" }, new[] { "E977", "Computer" }, new[] { "E765", "Keyboard" }, new[] { "E962", "Mouse" },
            new[] { "E8B7", "Folder" }, new[] { "E8E5", "Open" }, new[] { "E8A5", "Document" }, new[] { "E80F", "Home" }, new[] { "E713", "Settings" },
            new[] { "E721", "Search" }, new[] { "E774", "Web" }, new[] { "E71B", "Link" }, new[] { "E715", "Mail" }, new[] { "E8BD", "Chat" },
            new[] { "E716", "People" }, new[] { "E77B", "Person" }, new[] { "E717", "Phone" }, new[] { "E787", "Calendar" }, new[] { "E823", "Clock" },
            new[] { "E916", "Stopwatch" }, new[] { "EA8F", "Bell" }, new[] { "E735", "Star" }, new[] { "EB52", "Heart" }, new[] { "E7C1", "Flag" },
            new[] { "E718", "Pin" }, new[] { "E72E", "Lock" }, new[] { "E785", "Unlock" }, new[] { "E7E8", "Power" }, new[] { "E72C", "Refresh" },
            new[] { "E74E", "Save" }, new[] { "E74D", "Bin" }, new[] { "E8C6", "Cut" }, new[] { "E8C8", "Copy" }, new[] { "E77F", "Paste" },
            new[] { "E7A7", "Undo" }, new[] { "E710", "Plus" }, new[] { "E73E", "Tick" }, new[] { "E711", "Cross" }, new[] { "E70F", "Pencil" },
            new[] { "EA80", "Light bulb" }, new[] { "E945", "Lightning" }, new[] { "E706", "Sun" }, new[] { "E708", "Moon" }, new[] { "E753", "Cloud" },
            new[] { "E896", "Download" }, new[] { "E898", "Upload" }, new[] { "E707", "Map" }, new[] { "E804", "Car" }, new[] { "E709", "Aeroplane" },
            new[] { "E719", "Shop" }, new[] { "E76E", "Smile" }, new[] { "E740", "Full screen" }, new[] { "E8AB", "Switch" }, new[] { "E7A8", "Crop" },
            new[] { "E701", "Wi-Fi" }, new[] { "E702", "Bluetooth" }, new[] { "E749", "Printer" }, new[] { "E790", "Palette" }, new[] { "E943", "Code" },
            new[] { "E8EF", "Calculator" }, new[] { "E90F", "Spanner" }, new[] { "E8F1", "Library" }, new[] { "E76B", "Left" }, new[] { "E76C", "Right" }
        };

        static readonly Dictionary<string, IconData> made = new Dictionary<string, IconData>();      // by setting
        static readonly Dictionary<string, IconData> keys = new Dictionary<string, IconData>();      // by key

        public static IconData Get(string spec)
        {
            if (string.IsNullOrEmpty(spec)) return null;
            lock (made)
            {
                IconData d;
                if (made.TryGetValue(spec, out d)) return d;
                try { using (Bitmap b = Draw(spec, IconData.Size, Color.White)) d = b == null ? null : Remember(spec[0] == 'i' || spec[0] == 'f' ? Colours(b) : Shades(b)); }
                catch (Exception e) { Log.Write("icon: " + e.Message); d = null; }
                if (made.Count > 200) made.Clear();
                return made[spec] = d;
            }
        }

        // Lets the deck ask for it. Album art comes and goes, so only the latest are kept.
        static readonly Queue<string> order = new Queue<string>();
        public static IconData Remember(IconData d)
        {
            lock (keys)
            {
                if (keys.ContainsKey(d.Key)) return d;
                keys[d.Key] = d;
                order.Enqueue(d.Key);
                if (order.Count > 400) keys.Remove(order.Dequeue());
                return d;
            }
        }

        public static IconData ByKey(string key) { lock (keys) { IconData d; return keys.TryGetValue(key, out d) ? d : null; } }

        // The usual icon for what a tile does.
        public static string For(TileDef t)
        {
            string arg = t.Arg ?? "";
            switch (t.Kind)
            {
                case "screenshot": return "g:E722";
                case "snip": return "g:E7A8";
                case "keys": return "g:E765";
                case "media":
                    return arg == "Next" ? "g:E893" : arg == "Previous" ? "g:E892" : arg == "Stop" ? "g:E71A" : arg.StartsWith("Volume") ? "g:E767" : "g:E768";
                case "mute": return "g:E767";
                case "mic": case "dmic": return "g:E720";
                case "open": return arg.StartsWith("http") ? "g:E774" : arg.StartsWith("steam:") || arg.StartsWith("com.epicgames.launcher:") ? "g:E7FC" : "g:E8E5";
                case "audioout": return "g:E7F6";
                case "macro": return "g:E945";
                case "toggle": return "g:E7E8";
                case "monitor": return "g:E7F4";
                case "smart": return "g:E8AB";
                case "webhook": return "g:E71B";
                case "sound": return "g:EC4F";
                case "soundstop": return "g:E71A";
                case "whisper": return "g:E767";
                case "dcall": return arg == "camera" ? "g:E714" : arg == "deafen" ? "g:E7F6" : arg == "leave" ? "g:E711" : "g:E7F4";
                case "submenu": return "g:E8B7";
                case "callmenu": return "g:E716";
                case "calllive": return "g:E717";
                case "page": return arg == "prev" ? "g:E76B" : arg == "discord" ? "g:E8BD" : arg == "" ? "g:E76C" : "g:E8AB";
                case "calendar": return "g:E787";
                case "weather": return "s:2601";
                case "obs":
                    return arg == "record" ? "g:E7C8" : arg == "pause" ? "g:E769" : arg == "replay" ? "g:E74E" : arg == "buffer" ? "g:E72C" : arg == "cam" ? "g:E722"
                         : arg.StartsWith("mute|") ? "g:E767" : arg.StartsWith("scene|") ? "g:E7F4" : "g:E714";
                case "playing": return "g:EC4F";
                case "steam": return Steam.IconFor(arg);
                case "epic": return Epic.IconFor(arg);
                case "server": case "fps": case "gamedata": case "obshealth": case "script": return "";   // all figures
                case "light": return "g:EA80";
                case "pack": return Packs.IconFor(arg);
                case "ha":
                    return arg.StartsWith("light.") ? "g:EA80" : arg.StartsWith("lock.") ? "g:E72E" : arg.StartsWith("scene.") || arg.StartsWith("script.") ? "g:E945" : arg.Contains("sensor.") ? "" : "g:E7E8";
                case "twitch": return arg == "clip" ? "g:E8B2" : arg == "marker" ? "g:E7C1" : arg.StartsWith("say|") ? "g:E8BD" : "";
                default: return "";
            }
        }

        // The icon of a tile that mutes, while what it mutes is muted. Null for tiles that do something else.
        public static string Muted(TileDef t)
        {
            if (t.Kind == "mic" || t.Kind == "dmic") return "g:F781";
            return t.Kind == "mute" || (t.Kind == "obs" && (t.Arg ?? "").StartsWith("mute|")) ? "g:E74F" : null;
        }

        public static string Resolve(TileDef t) { return t.Icon == "auto" ? For(t) : t.Icon ?? ""; }

        // A picture of the setting at any size, for the deck or the window. Null when there is nothing to draw.
        public static Bitmap Draw(string spec, int size, Color ink)
        {
            if (string.IsNullOrEmpty(spec) || spec.Length < 3) return null;
            if (Pictures.Is(spec)) return Pictures.Draw(spec, size, size);
            string rest = spec.Substring(2);
            if (spec.StartsWith("i:"))
                using (var m = new MemoryStream(Convert.FromBase64String(rest)))
                using (Image i = Image.FromStream(m)) return Fit(i, size);
            var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            string text = char.ConvertFromUtf32(int.Parse(rest, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            using (Graphics g = Graphics.FromImage(b))
            using (var path = new GraphicsPath())
            using (FontFamily font = Family(spec[0] == 's'))
            using (var brush = new SolidBrush(ink))
            {
                path.AddString(text, font, 0, 100, PointF.Empty, StringFormat.GenericTypographic);
                RectangleF r = path.GetBounds();
                if (r.Width <= 0 || r.Height <= 0) return b;
                // As large as fits with a small margin, in the middle.
                float scale = size * 0.86f / Math.Max(r.Width, r.Height);
                using (var move = new Matrix())
                {
                    move.Translate(size / 2f, size / 2f);
                    move.Scale(scale, scale);
                    move.Translate(-r.X - r.Width / 2, -r.Y - r.Height / 2);
                    path.Transform(move);
                }
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.FillPath(brush, path);
            }
            return b;
        }

        // For the app's own window, kept so that redrawing is quick.
        static readonly Dictionary<string, Bitmap> small = new Dictionary<string, Bitmap>();
        public static Bitmap Small(string spec, bool white)
        {
            if (string.IsNullOrEmpty(spec)) return null;
            string key = (white ? "w" : "b") + spec;
            Bitmap b;
            if (small.TryGetValue(key, out b)) return b;
            try { b = Draw(spec, white ? 26 : 16, white ? Color.White : Theme.Ink); }
            catch (Exception e) { Log.Write("icon: " + e.Message); b = null; }
            return small[key] = b;
        }

        // A picture that fills a square of the window.
        static readonly Dictionary<string, Bitmap> large = new Dictionary<string, Bitmap>();
        public static Bitmap Full(string spec, int w, int h)
        {
            string key = w + " " + h + spec;
            Bitmap b;
            if (large.TryGetValue(key, out b)) return b;
            try { b = Pictures.Draw(spec, w, h); }
            catch (Exception e) { Log.Write("picture: " + e.Message); b = null; }
            return large[key] = b;
        }

        static FontFamily Family(bool symbol)
        {
            foreach (string n in symbol ? new[] { "Segoe UI Symbol" } : new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
                try { return new FontFamily(n); } catch (ArgumentException) { }   // not on this Windows
            return new FontFamily(GenericFontFamilies.SansSerif);
        }

        public static Bitmap Fit(Image i, int size)
        {
            var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            float scale = Math.Min((float)size / i.Width, (float)size / i.Height);
            float w = i.Width * scale, h = i.Height * scale;
            using (Graphics g = Graphics.FromImage(b))
            using (var edges = new ImageAttributes())
            {
                edges.SetWrapMode(WrapMode.TileFlipXY);   // no pale line round the edge
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(i, new Rectangle((int)Math.Round((size - w) / 2), (int)Math.Round((size - h) / 2), (int)Math.Round(w), (int)Math.Round(h)), 0, 0, i.Width, i.Height, GraphicsUnit.Pixel, edges);
            }
            return b;
        }

        // A picture file as a setting. It is kept in the settings, so the file can be moved, and shared pages have it.
        public static string FromFile(string path)
        {
            using (Image i = Image.FromFile(path))
            using (Bitmap b = Fit(i, IconData.Size))
            using (var m = new MemoryStream())
            {
                b.Save(m, ImageFormat.Png);
                return "i:" + Convert.ToBase64String(m.ToArray());
            }
        }

        // A program's own icon, as a setting. Null when it has none.
        public static string FromProgram(string path)
        {
            using (Icon i = Icon.ExtractAssociatedIcon(path))
            {
                if (i == null) return null;
                using (Bitmap whole = i.ToBitmap())
                using (Bitmap b = Fit(whole, IconData.Size))
                using (var m = new MemoryStream())
                {
                    b.Save(m, ImageFormat.Png);
                    return "i:" + Convert.ToBase64String(m.ToArray());
                }
            }
        }

        static IconData Shades(Bitmap b)
        {
            var d = new IconData { Mask = true };
            for (int i = 0; i < IconData.Size * IconData.Size; i++) d.Set(i, b.GetPixel(i % IconData.Size, i / IconData.Size).A * 15 / 255);
            return d.Finish();
        }

        // The best 15 colours for the picture: the widest group is split in two until there are enough.
        public static IconData Colours(Bitmap b)
        {
            const int n = IconData.Size * IconData.Size;
            var d = new IconData();
            var px = new Color[n];
            var first = new List<int>();
            for (int i = 0; i < n; i++)
            {
                px[i] = b.GetPixel(i % IconData.Size, i / IconData.Size);
                if (px[i].A >= 128) first.Add(i);
            }
            Color[] colours = Best(px, first, 15);
            for (int g = 0; g < colours.Length; g++) d.Palette[g + 1] = Rgb565(colours[g]);
            foreach (int i in first) d.Set(i, Nearest(px[i], colours) + 1);
            return d.Finish();
        }

        public static ushort Rgb565(Color c) { return (ushort)(c.R >> 3 << 11 | c.G >> 2 << 5 | c.B >> 3); }

        public static int Nearest(Color c, Color[] colours)
        {
            int best = 0, near = int.MaxValue;
            for (int g = 0; g < colours.Length; g++)
            {
                int r = c.R - colours[g].R, gr = c.G - colours[g].G, bl = c.B - colours[g].B, far = 2 * r * r + 4 * gr * gr + 3 * bl * bl;
                if (far < near) { near = far; best = g; }
            }
            return best;
        }

        // At most this many colours to stand for those of the pixels listed.
        public static Color[] Best(Color[] px, List<int> first, int most)
        {
            var groups = new List<List<int>>();
            var sides = new List<int[]>();   // each group's widest colour, and how wide
            if (first.Count > 0) { groups.Add(first); sides.Add(Widest(px, first)); }
            while (groups.Count < most)
            {
                int best = -1, widest = 0;
                for (int g = 0; g < groups.Count; g++) if (sides[g][1] > widest) { widest = sides[g][1]; best = g; }
                if (best < 0) break;   // no more colours than this
                var all = new List<int>(groups[best]);
                int by = sides[best][0];
                all.Sort((x, y) => Part(px[x], by).CompareTo(Part(px[y], by)));
                int half = all.Count / 2;
                // Do not part pixels of the same value.
                while (half < all.Count && half > 0 && Part(px[all[half]], by) == Part(px[all[half - 1]], by)) half++;
                if (half >= all.Count) { half = all.Count / 2; while (half > 0 && Part(px[all[half]], by) == Part(px[all[half - 1]], by)) half--; }
                if (half <= 0) break;
                groups.Add(all.GetRange(half, all.Count - half));
                groups[best] = all.GetRange(0, half);
                sides.Add(Widest(px, groups[groups.Count - 1]));
                sides[best] = Widest(px, groups[best]);
            }
            var colours = new Color[groups.Count];
            for (int g = 0; g < groups.Count; g++)
            {
                long r = 0, gr = 0, bl = 0;
                foreach (int i in groups[g]) { r += px[i].R; gr += px[i].G; bl += px[i].B; }
                int k = groups[g].Count;
                colours[g] = Color.FromArgb((int)(r / k), (int)(gr / k), (int)(bl / k));
            }
            return colours;
        }

        static int[] Widest(Color[] px, List<int> group)
        {
            int[] found = { 0, 0 };
            for (int c = 0; c < 3; c++)
            {
                int lo = 255, hi = 0;
                foreach (int i in group) { int v = Part(px[i], c); lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
                int width = (hi - lo) * (c == 1 ? 3 : 2);   // eyes notice green most
                if (width > found[1]) found = new[] { c, width };
            }
            return found;
        }

        static int Part(Color c, int side) { return side == 0 ? c.R : side == 1 ? c.G : c.B; }
        public static int[] Sequence(int n) { var a = new int[n]; for (int i = 0; i < n; i++) a[i] = i; return a; }
    }

    // Chooses a tile's icon.
    class IconPicker : Form
    {
        public string Chosen;

        public IconPicker(string current)
        {
            Text = "HoboDeck - Icon";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9f);
            const int across = 10, cell = 46;
            int rows = (Icons.Symbols.Length + across - 1) / across;
            ClientSize = new Size(across * cell + 28, rows * cell + 72);
            var tip = new ToolTip();
            for (int i = 0; i < Icons.Symbols.Length; i++)
            {
                string spec = "g:" + Icons.Symbols[i][0];
                var b = new Button { Bounds = new Rectangle(14 + i % across * cell, 14 + i / across * cell, cell - 4, cell - 4), Image = Icons.Draw(spec, 24, Theme.Ink), AccessibleName = Icons.Symbols[i][1] };
                if (spec == current) { b.FlatStyle = FlatStyle.Flat; b.BackColor = Color.FromArgb(222, 226, 255); b.FlatAppearance.BorderColor = Theme.Accent; b.FlatAppearance.BorderSize = 2; }
                tip.SetToolTip(b, Icons.Symbols[i][1]);
                b.Click += delegate { Choose(spec); };
                Controls.Add(b);
            }
            int y = rows * cell + 26;
            Option("Usual icon", 14, y, 96, () => Choose("auto"));
            Option("No icon", 116, y, 80, () => Choose(""));
            Action<Func<string, string>> file = read => {
                using (var d = new OpenFileDialog { Title = "Choose a picture", Filter = "Pictures|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.ico|All files|*.*" })
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    try { Choose(read(d.FileName)); }
                    catch (Exception e) { Log.Write("picture: " + e.Message); MessageBox.Show(this, "That file could not be read as a picture.", "HoboDeck"); }
                }
            };
            tip.SetToolTip(Option("Picture...", 202, y, 84, () => file(Icons.FromFile)), "A small picture above the label");
            tip.SetToolTip(Option("Fill the tile...", 292, y, 100, () => file(Pictures.FromFile)), "A picture that covers the whole tile, with no label");
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(ClientSize.Width - 94, y, 80, 30) };
            Controls.Add(cancel);
            CancelButton = cancel;
            Theme.Apply(this, "Icon", null);
        }

        Button Option(string text, int x, int y, int w, Action action)
        {
            var b = new Button { Text = text, Bounds = new Rectangle(x, y, w, 30) };
            b.Click += delegate { action(); };
            Controls.Add(b);
            return b;
        }

        void Choose(string spec)
        {
            Chosen = spec;
            DialogResult = DialogResult.OK;
        }
    }
}
