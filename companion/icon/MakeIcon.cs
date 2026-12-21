// Draws HoboDeck.ico: a rounded blue square with three white volume sliders, in every size Windows asks for.
// Build and run once:  csc /r:System.Drawing.dll MakeIcon.cs  then  MakeIcon.exe ..\HoboDeck.ico
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

static class MakeIcon
{
    static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static Bitmap Draw(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            float s = size / 256f;
            var back = new RectangleF(8 * s, 8 * s, 240 * s, 240 * s);
            using (GraphicsPath shape = Round(back, 56 * s))
            using (var fill = new LinearGradientBrush(back, Color.FromArgb(108, 121, 255), Color.FromArgb(64, 72, 196), 90f))
                g.FillPath(fill, shape);
            float[] levels = { 0.45f, 0.8f, 0.6f };   // how far up each slider is
            float top = 60 * s, bottom = 196 * s;
            for (int i = 0; i < 3; i++)
            {
                float cx = (72 + i * 56) * s;
                if (size <= 24)
                {
                    // Small sizes: solid bars read better than thin sliders.
                    float w = 32 * s, h = (bottom - top) * levels[i];
                    using (GraphicsPath bar = Round(new RectangleF(cx - w / 2, bottom - h, w, h), w / 3))
                        g.FillPath(Brushes.White, bar);
                    continue;
                }
                float track = 16 * s;
                using (GraphicsPath t = Round(new RectangleF(cx - track / 2, top, track, bottom - top), track / 2))
                using (var dim = new SolidBrush(Color.FromArgb(90, 255, 255, 255)))
                    g.FillPath(dim, t);
                float y = bottom - (bottom - top) * levels[i];
                using (GraphicsPath lit = Round(new RectangleF(cx - track / 2, y, track, bottom - y), track / 2))
                    g.FillPath(Brushes.White, lit);
                float knob = 44 * s;
                g.FillEllipse(Brushes.White, cx - knob / 2, y - knob / 2, knob, knob);
                float dot = 16 * s;
                using (var mid = new SolidBrush(Color.FromArgb(76, 86, 214)))
                    g.FillEllipse(mid, cx - dot / 2, y - dot / 2, dot, dot);
            }
        }
        return bmp;
    }

    // A classic DIB icon frame: works everywhere, including System.Drawing.Icon.
    static byte[] Dib(Bitmap b)
    {
        int n = b.Width;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(40); w.Write(n); w.Write(n * 2); w.Write((short)1); w.Write((short)32);
        w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
        for (int y = n - 1; y >= 0; y--)
            for (int x = 0; x < n; x++) { Color c = b.GetPixel(x, y); w.Write(c.B); w.Write(c.G); w.Write(c.R); w.Write(c.A); }
        int maskRow = ((n + 31) / 32) * 4;
        w.Write(new byte[maskRow * n]);
        return ms.ToArray();
    }

    static void Main(string[] args)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var frames = new List<byte[]>();
        foreach (int size in sizes)
            using (Bitmap b = Draw(size))
            {
                if (size == 256) { var ms = new MemoryStream(); b.Save(ms, ImageFormat.Png); frames.Add(ms.ToArray()); }
                else frames.Add(Dib(b));
                if (args.Length > 1) b.Save(Path.Combine(args[1], "icon" + size + ".png"), ImageFormat.Png);
            }
        using (var w = new BinaryWriter(File.Create(args[0])))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                w.Write(frames[i].Length); w.Write(offset);
                offset += frames[i].Length;
            }
            foreach (byte[] f in frames) w.Write(f);
        }
        Console.WriteLine("Wrote " + args[0]);
    }
}
