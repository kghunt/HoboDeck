// Pictures that fill a whole tile. The deck keeps them itself and asks for each only once. See PIC in the top of the sketch.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;

namespace HoboDeck
{
    // As an icon setting it is "f:" and a JPEG in base64, so the file can be moved, and shared pages have it.
    static class Pictures
    {
        public const int Since = 18;             // the first firmware that can show them; an older one gets a small icon
        const int Piece = 1500, Colours = 256, Most = 14000;
        // Tiles are 105 by 102 pixels, or 118 by 94 in portrait. Pictures are kept a little larger than either.
        const float Tallest = 105f / 102, Widest = 118f / 94;
        const int KeepW = 160, KeepH = 136;
        static readonly Color Behind = Color.FromArgb(43, 45, 56);   // the deck's tiles, for see-through pictures

        public static bool Is(string spec) { return spec != null && spec.StartsWith("f:"); }

        public static string FromFile(string path)
        {
            using (Image i = Image.FromFile(path))
            {
                Upright(i);
                // Only the middle that some way up would show.
                float shape = Math.Max(Tallest, Math.Min(Widest, (float)i.Width / i.Height));
                float h = Math.Min(Math.Min(i.Height, i.Width / shape), Math.Max(KeepH, KeepW / shape));
                using (Bitmap b = Cover(i, Math.Max(1, (int)Math.Round(h * shape)), Math.Max(1, (int)Math.Round(h))))
                    for (int quality = 92; ; quality -= 8)
                    {
                        byte[] jpeg = Jpeg(b, quality);
                        if (jpeg.Length <= Most || quality < 30) return "f:" + Convert.ToBase64String(jpeg);
                    }
            }
        }

        // Phones save pictures sideways, with a note of which way up they go.
        static void Upright(Image i)
        {
            const int orientation = 0x0112;
            if (Array.IndexOf(i.PropertyIdList, orientation) < 0) return;
            byte[] way = i.GetPropertyItem(orientation).Value;
            RotateFlipType[] turns = { RotateFlipType.RotateNoneFlipNone, RotateFlipType.RotateNoneFlipNone, RotateFlipType.RotateNoneFlipX, RotateFlipType.Rotate180FlipNone,
                RotateFlipType.Rotate180FlipX, RotateFlipType.Rotate90FlipX, RotateFlipType.Rotate90FlipNone, RotateFlipType.Rotate270FlipX, RotateFlipType.Rotate270FlipNone };
            if (way != null && way.Length > 0 && way[0] < turns.Length) i.RotateFlip(turns[way[0]]);
        }

        static byte[] Jpeg(Bitmap b, long quality)
        {
            using (var m = new MemoryStream())
            using (var how = new EncoderParameters(1))
            {
                how.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                b.Save(m, Array.Find(ImageCodecInfo.GetImageEncoders(), e => e.FormatID == ImageFormat.Jpeg.Guid), how);
                return m.ToArray();
            }
        }

        // The middle of a picture, as large as fills this shape.
        static Bitmap Cover(Image i, int w, int h)
        {
            var b = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            float scale = Math.Max((float)w / i.Width, (float)h / i.Height), fromW = w / scale, fromH = h / scale;
            using (Graphics g = Graphics.FromImage(b))
            using (var edges = new ImageAttributes())
            {
                g.Clear(Behind);
                edges.SetWrapMode(WrapMode.TileFlipXY);   // no pale line round the edge
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(i, new Rectangle(0, 0, w, h), (i.Width - fromW) / 2, (i.Height - fromH) / 2, fromW, fromH, GraphicsUnit.Pixel, edges);
            }
            return b;
        }

        public static Bitmap Draw(string spec, int w, int h)
        {
            using (var m = new MemoryStream(Convert.FromBase64String(spec.Substring(2))))
            using (Image i = Image.FromStream(m)) return Cover(i, w, h);
        }

        // ---- For the deck ----

        static readonly Dictionary<string, string> keys = new Dictionary<string, string>(), specs = new Dictionary<string, string>();
        static readonly Dictionary<string, byte[]> made = new Dictionary<string, byte[]>();

        // The deck asks for a picture by this. Raise the number in it if pictures are ever sent differently, as decks keep them.
        public static string Key(string spec)
        {
            lock (keys)
            {
                string key;
                if (keys.TryGetValue(spec, out key)) return key;
                byte[] all = System.Text.Encoding.ASCII.GetBytes("1" + spec);
                key = "p" + UsbUpdate.Crc32(all, all.Length).ToString("x8").Substring(1);
                try { using (Draw(spec, 8, 8)) { } }
                catch (Exception e) { Log.Write("picture: " + e.Message); key = ""; }   // spoilt, so show the label
                if (keys.Count > 400) { keys.Clear(); specs.Clear(); }
                specs[key] = spec;
                return keys[spec] = key;
            }
        }

        // 256 colours, then a byte for each pixel.
        static byte[] Made(string key, int w, int h)
        {
            lock (keys)
            {
                string spec, name = key + " " + w + " " + h;
                byte[] all;
                if (made.TryGetValue(name, out all)) return all;
                if (key == "" || !specs.TryGetValue(key, out spec)) return null;
                var px = new Color[w * h];
                using (Bitmap b = Draw(spec, w, h)) for (int i = 0; i < px.Length; i++) px[i] = b.GetPixel(i % w, i / w);
                Color[] colours = Icons.Best(px, new List<int>(Icons.Sequence(px.Length)), Colours);
                all = new byte[Colours * 2 + px.Length];
                for (int c = 0; c < colours.Length; c++)
                {
                    ushort v = Icons.Rgb565(colours[c]);
                    all[2 * c] = (byte)v;
                    all[2 * c + 1] = (byte)(v >> 8);
                }
                for (int i = 0; i < px.Length; i++) all[Colours * 2 + i] = (byte)Icons.Nearest(px[i], colours);
                if (made.Count > 24) made.Clear();
                return made[name] = all;
            }
        }

        // The answer to PIC <key> <width> <height> <offset>, or null.
        public static List<string> Answer(string[] f)
        {
            int w, h, from;
            if (!int.TryParse(f[2], out w) || !int.TryParse(f[3], out h) || !int.TryParse(f[4], out from) || w < 8 || h < 8 || w > 240 || h > 240 || from < 0) return null;
            byte[] all = Made(f[1], w, h);
            if (all == null || from >= all.Length) return null;
            var lines = new List<string> { string.Join("\t", "PIC", f[1], w.ToString(CultureInfo.InvariantCulture), h.ToString(CultureInfo.InvariantCulture), UsbUpdate.Crc32(all, all.Length).ToString("x8")) };
            for (int at = from, end = Math.Min(all.Length, from + Piece); at < end; at += 150)
                lines.Add("P\t" + f[1] + "\t" + at + "\t" + Convert.ToBase64String(all, at, Math.Min(150, end - at)));
            return lines;
        }
    }
}
