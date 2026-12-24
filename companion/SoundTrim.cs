// The shape of a sound tile's file, with a handle at each end to cut off the start or the finish.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;

namespace HoboDeck
{
    class SoundTrim : Control
    {
        const int Pad = 7, Words = 18;   // room for the handles, and the line of text under the shape
        const double Least = 0.05;       // seconds that are always left
        public double From { get; private set; }   // seconds into the file
        public double To { get; private set; }     // 0 is the end of it
        public Action Changed = delegate { };      // by the user

        const string Unreadable = "Cannot read this file";
        string file, message = "";
        float[] shape;
        double length;
        int asked, dragging, chosen = 1;   // 1 is the start, 2 the end

        public SoundTrim()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Color.White;
            TabStop = true;
            AccessibleName = "Start and end of the sound";
        }

        public bool Ready { get { return shape != null; } }
        double End { get { return To > 0 && To < length ? To : length; } }

        // Reading the file can take a moment, so it is done elsewhere.
        public void Set(string path, double from, double to)
        {
            From = from;
            To = to;
            if (path != file || message == Unreadable)   // it may be there by now
            {
                file = path;
                shape = null;
                message = path == "" ? "" : "Reading the sound...";
                int mine = ++asked;
                if (path != "")
                    ThreadPool.QueueUserWorkItem(delegate {
                        // Not for each letter while a path is being typed.
                        Thread.Sleep(150);
                        if (mine != asked) return;
                        float[] got = null;
                        double seconds = 0;
                        try { got = SoundBoard.Shape(path, 240, out seconds); }
                        catch (Exception e) { Log.Write("sound shape: " + e.GetType().Name); }
                        ready = () => { if (mine == asked) Show(got, seconds); };
                        try { BeginInvoke(ready); }
                        catch (InvalidOperationException) { }   // not on screen yet, or closed
                    });
            }
            Invalidate();
        }

        volatile Action ready;
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (ready != null) ready();
        }

        void Show(float[] got, double seconds)
        {
            shape = got;
            length = seconds;
            message = got == null ? Unreadable : "";
            Invalidate();
        }

        float X(double seconds) { return Pad + (float)(Math.Min(seconds, length) / length * (Width - 2 * Pad)); }
        double At(int x) { return Math.Max(0, Math.Min(length, (x - Pad) * length / (Width - 2 * Pad))); }

        void MoveHandle(int handle, double to)
        {
            double from = Math.Min(From, length), end = End, least = Math.Min(Least, length);
            if (handle == 1) from = Math.Max(0, Math.Min(end - least, to));
            else end = Math.Min(length, Math.Max(from + least, to));
            From = Math.Round(Math.Max(0, from), 2);
            To = end >= length - 0.005 ? 0 : Math.Round(end, 2);
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (!Ready || e.Button != MouseButtons.Left) return;
            float a = X(From), b = X(End);
            dragging = chosen = Math.Abs(a - b) < 1 ? (e.X < a ? 1 : 2) : Math.Abs(e.X - a) <= Math.Abs(e.X - b) ? 1 : 2;
            MoveHandle(dragging, At(e.X));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Cursor = Ready ? Cursors.SizeWE : Cursors.Default;
            if (dragging != 0) MoveHandle(dragging, At(e.X));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragging == 0) return;
            dragging = 0;
            Changed();   // once, not at every step on the way
        }

        // The arrows move the handle used last, and Up and Down choose the other one.
        protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!Ready) return;
            if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down) { chosen = 3 - chosen; Invalidate(); }
            else if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right)
            {
                MoveHandle(chosen, (chosen == 1 ? From : End) + (e.KeyCode == Keys.Left ? -0.05 : 0.05));
                Changed();
            }
        }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        static string Say(double seconds) { return seconds.ToString(seconds < 100 ? "0.00" : "0", CultureInfo.CurrentCulture) + " s"; }

        // What the line under the shape says.
        public string Summary
        {
            get
            {
                if (!Ready) return message;
                if (From >= length) return "The start is after the end of this sound";
                return From <= 0 && To <= 0 ? "Plays all " + Say(length) + ". Drag an end to cut it." : "Plays " + Say(From) + " to " + Say(End) + " of " + Say(length);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            var box = new Rectangle(0, 0, Width - 1, Height - Words - 1);
            using (var back = new SolidBrush(Theme.Back)) g.FillRectangle(back, box);
            using (var edge = new Pen(Theme.Border)) g.DrawRectangle(edge, box);
            TextRenderer.DrawText(g, Summary, Font, new Rectangle(0, Height - Words + 1, Width, Words), Theme.Muted, TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            if (!Ready) return;
            float a = X(From), b = X(End), middle = box.Height / 2f, tall = middle - 3;
            using (var on = new SolidBrush(Theme.Accent))
            using (var off = new SolidBrush(Theme.Border))
            {
                int wide = Width - 2 * Pad;
                for (int x = 0; x < wide; x += 2)
                {
                    float up = Math.Max(0.5f, shape[Math.Min(shape.Length - 1, x * shape.Length / wide)] * tall);
                    g.FillRectangle(Pad + x >= a && Pad + x < b ? on : off, Pad + x, middle - up, 1.4f, up * 2);
                }
                g.SmoothingMode = SmoothingMode.AntiAlias;
                for (int h = 1; h <= 2; h++)
                {
                    float at = h == 1 ? a : b;
                    using (var ink = new SolidBrush(Focused && h == chosen ? Theme.AccentDark : Theme.Ink))
                    {
                        g.FillRectangle(ink, at - 1, 1, 2, box.Height - 1);
                        g.FillRectangle(ink, h == 1 ? at - 6 : at, middle - 8, 6, 16);   // the part to take hold of
                    }
                }
            }
        }
    }
}
