// Second screen tiles: each tap shows the next of a list of apps, pictures and web pages on another monitor, without taking the
// focus from the game.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace HoboDeck
{
    // A tile's setting: one thing to a line, as an app, file or address, or "Name = " and one. A line "back" goes the other way,
    // and one such as "screen 3" picks the monitor.
    class ScreenList
    {
        public class Item { public string Name, Target; }

        public readonly List<Item> Items = new List<Item>();
        public bool Back;
        public int Screen;   // as the screenshot tile numbers them, or 0 for the first that is not the main one

        public ScreenList(string arg)
        {
            foreach (string l in (arg ?? "").Replace("\r", "").Split('\n'))
            {
                string line = l.Trim();
                Match m = Regex.Match(line, @"^screen\s*([1-9])$", RegexOptions.IgnoreCase);
                if (line == "") continue;
                if (m.Success) { Screen = m.Groups[1].Value[0] - '0'; continue; }
                if (line.Equals("back", StringComparison.OrdinalIgnoreCase)) { Back = true; continue; }
                int at = line.IndexOf(" = ", StringComparison.Ordinal);   // addresses have = too, but no spaces
                string target = at > 0 ? line.Substring(at + 3).Trim() : line;
                if (target != "") Items.Add(new Item { Name = at > 0 ? line.Substring(0, at).Trim() : Short(target), Target = target });
            }
        }

        // The same for a tile and its hold when they list the same things, whichever way each goes.
        public string Key { get { return string.Join("\n", Items.ConvertAll(i => i.Target)); } }

        static string Short(string target)
        {
            Uri u;
            if (IsWeb(target)) return Uri.TryCreate(target, UriKind.Absolute, out u) ? u.Host.Replace("www.", "") : target;
            string path, options;
            TileActions.SplitOpen(target, out path, out options);
            try { string name = Path.GetFileNameWithoutExtension(path.TrimEnd('\\')); return name == "" ? path : name; }
            catch (ArgumentException) { return target; }
        }

        public static bool IsWeb(string target) { return Regex.IsMatch(target, "^https?://", RegexOptions.IgnoreCase); }
        public static bool IsPicture(string target) { return Regex.IsMatch(target.Trim('"'), @"\.(png|jpe?g|bmp|gif|tiff?)$", RegexOptions.IgnoreCase) && !IsWeb(target); }
    }

    static class SecondScreen
    {
        public static Control Ui;   // whose thread the picture's window lives on

        static readonly object gate = new object();
        static readonly Dictionary<string, int> places = new Dictionary<string, int>();   // where each list has got to
        static readonly Dictionary<string, IntPtr> opened = new Dictionary<string, IntPtr>();   // the windows of pages and files it opened
        static ScreenList last;
        static int taps;

        // Which one to show: the next, or the one before. Null when there are none.
        internal static ScreenList.Item Step(ScreenList list, out ScreenList all)
        {
            lock (gate)
            {
                all = list.Items.Count > 0 ? list : last;   // "back" alone goes back through whatever was shown last
                if (all == null) return null;
                int at, n = all.Items.Count;
                if (!places.TryGetValue(all.Key, out at)) at = list.Back ? 0 : -1;
                at = (at + (list.Back ? n - 1 : 1)) % n;
                places[all.Key] = at;
                last = all;
                return all.Items[at];
            }
        }

        // The name of what was shown last, or how many there are.
        public static string Detail(string arg)
        {
            var list = new ScreenList(arg);
            lock (gate)
            {
                ScreenList all = list.Items.Count > 0 ? list : last;
                if (all == null) return list.Back ? "" : "Nothing listed";
                int at;
                if (last != null && last.Key == all.Key && places.TryGetValue(all.Key, out at)) return all.Items[at].Name;
                return all.Items.Count == 1 ? all.Items[0].Name : all.Items.Count + " things";
            }
        }

        public static string Tap(string arg)
        {
            var list = new ScreenList(arg);
            if (list.Items.Count == 0 && !list.Back) return "Nothing listed";
            TileActions.Monitor on = Pick(TileActions.Monitors(), list.Screen);
            if (on == null) return list.Screen > 0 ? "No screen " + list.Screen : "No second screen";
            ScreenList all;
            ScreenList.Item item = Step(list, out all);
            if (item == null) return "Nothing to go back to";
            if (list.Items.Count == 0 && list.Screen == 0) on = Pick(TileActions.Monitors(), all.Screen) ?? on;
            int tap = Interlocked.Increment(ref taps);
            string problem = Show(item, on, tap);
            Log.Write("second screen: " + (problem ?? "shown"));
            return problem;
        }

        internal static TileActions.Monitor Pick(List<TileActions.Monitor> all, int number)
        {
            return number > 0 ? (number <= all.Count ? all[number - 1] : null) : all.Find(m => !m.Primary);
        }

        static string Show(ScreenList.Item item, TileActions.Monitor on, int tap)
        {
            string path, options;
            TileActions.SplitOpen(Environment.ExpandEnvironmentVariables(item.Target), out path, out options);
            if (ScreenList.IsPicture(path)) return Picture.Put(path, on);
            string exe = null, start = path;
            if (!ScreenList.IsWeb(path))
            {
                if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) Shortcut(ref path, ref options);
                exe = ExeName(path, options);
                start = exe == null ? path : Newest(path);
            }
            IntPtr now = exe != null ? Biggest(exe) : Known(item.Target);
            if (now != IntPtr.Zero)
            {
                if (!Place(now, on)) return "Cannot move it";
                Picture.Away();
                return null;
            }
            // Not open yet, so open it and move its window over once there is one.
            IntPtr front = AppWindows.FrontWindow();
            bool covers = false;   // giving the focus back to one on that same monitor would hide what was just opened
            TileActions.WithRealPixels(() => covers = front != IntPtr.Zero && On(front, on));
            if (covers) front = IntPtr.Zero;
            List<IntPtr> before = Windows(null);
            string browser = null;
            try
            {
                if (ScreenList.IsWeb(path)) browser = OpenPage(path);
                else
                {
                    var p = new ProcessStartInfo(start, options) { UseShellExecute = true };
                    if (Path.IsPathRooted(start) && File.Exists(start)) p.WorkingDirectory = Path.GetDirectoryName(start);
                    using (Process.Start(p)) { }
                }
            }
            catch (Exception e)
            {
                Log.Write("second screen: could not open it: " + e.Message);
                return exe != null && path.IndexOf('\\') < 0 ? "Not open" : "Not found";
            }
            ThreadPool.QueueUserWorkItem(delegate {
                try { Follow(item.Target, exe, browser, before, front, on, tap); }
                catch (Exception e) { Log.Write("second screen: " + e.Message); }
            });
            return "Opening";
        }

        // Moves the window once it appears, and the one after it, as some apps show a small one first. Another tap ends this.
        static void Follow(string target, string exe, string browser, List<IntPtr> before, IntPtr front, TileActions.Monitor on, int tap)
        {
            IntPtr placed = IntPtr.Zero;
            var since = Stopwatch.StartNew();
            var ever = Stopwatch.StartNew();
            while (ever.ElapsedMilliseconds < 30000 && tap == Volatile.Read(ref taps))
            {
                IntPtr w = exe != null ? Biggest(exe) : Windows(browser).Find(x => !before.Contains(x));
                if (w != IntPtr.Zero && w != placed && (placed == IntPtr.Zero || exe != null) && Place(w, on))
                {
                    if (placed == IntPtr.Zero) Picture.Away();
                    placed = w;
                    since.Restart();
                    if (exe == null) lock (gate) opened[target] = w;
                }
                if (placed != IntPtr.Zero)
                {
                    // Opening it took the focus from the game: give it back.
                    if (since.ElapsedMilliseconds < 2000 && front != IntPtr.Zero && front != placed && AppWindows.FrontWindow() == placed) AppWindows.Bring(front);
                    if (since.ElapsedMilliseconds > (exe != null ? 8000 : 2500)) return;
                }
                Thread.Sleep(100);
            }
            if (placed == IntPtr.Zero && tap == Volatile.Read(ref taps)) Log.Write("second screen: no window appeared");
        }

        // The program whose window to look for, or null for a folder, document or link.
        internal static string ExeName(string path, string options)
        {
            Match m = Regex.Match(options ?? "", "--processStart[ =]\"?([^\" ]+\\.exe)", RegexOptions.IgnoreCase);   // how Discord and others start
            if (m.Success) return m.Groups[1].Value;
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return path.Substring(path.LastIndexOf('\\') + 1);
            return path.IndexOfAny(new[] { '\\', '/', ':', '.' }) < 0 ? path + ".exe" : null;
        }

        // Apps such as Discord live in a folder with their version in its name, which changes with each update.
        internal static string Newest(string path)
        {
            Match m = Regex.Match(path, @"^(.+)\\app-[^\\]+\\([^\\]+\.exe)$", RegexOptions.IgnoreCase);
            if (!m.Success || File.Exists(path) || !Directory.Exists(m.Groups[1].Value)) return path;
            string best = path;
            DateTime newest = DateTime.MinValue;
            foreach (string d in Directory.GetDirectories(m.Groups[1].Value, "app-*"))
            {
                string there = Path.Combine(d, m.Groups[2].Value);
                if (!File.Exists(there) || Directory.GetCreationTimeUtc(d) <= newest) continue;
                newest = Directory.GetCreationTimeUtc(d);
                best = there;
            }
            return best;
        }

        static void Shortcut(ref string path, ref string options)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(t);
                const System.Reflection.BindingFlags Get = System.Reflection.BindingFlags.GetProperty;
                object link = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path });
                string to = (string)link.GetType().InvokeMember("TargetPath", Get, null, link, null);
                if (string.IsNullOrEmpty(to)) return;   // a Store app's has none
                options = (string)link.GetType().InvokeMember("Arguments", Get, null, link, null);
                path = to;
            }
            catch (Exception e) { Log.Write("second screen: shortcut: " + e.Message); }
        }

        // In a window of its own, so that coming round again does not open another tab. Returns the browser's program, if known.
        static string OpenPage(string address)
        {
            var path = new StringBuilder(1000);
            uint size = 1000;
            string browser = AssocQueryString(0, 2, "https", "open", path, ref size) == 0 ? path.ToString() : "";
            string exe = browser == "" ? "" : Path.GetFileName(browser).ToLowerInvariant();
            string how = Array.IndexOf(new[] { "chrome.exe", "msedge.exe", "brave.exe", "vivaldi.exe", "chromium.exe" }, exe) >= 0 ? "--app=" : exe == "firefox.exe" ? "-new-window " : null;
            string safe = address.Replace("\"", "%22").Replace(" ", "%20");
            using (Process.Start(how == null ? new ProcessStartInfo(safe) { UseShellExecute = true } : new ProcessStartInfo(browser, how + safe) { UseShellExecute = true })) { }
            return how == null ? null : exe;
        }

        static IntPtr Known(string target)
        {
            lock (gate)
            {
                IntPtr w;
                if (!opened.TryGetValue(target, out w)) return IntPtr.Zero;
                if (IsWindow(w) && IsWindowVisible(w)) return w;
                opened.Remove(target);
                return IntPtr.Zero;
            }
        }

        // Ordinary windows, front ones first: of one program, or of all but HoboDeck and the desktop.
        static List<IntPtr> Windows(string exe)
        {
            var found = new List<IntPtr>();
            EnumWindows((w, x) => {
                int cloaked;
                if (!IsWindowVisible(w) || GetWindowTextLength(w) == 0 || GetWindow(w, 4) != IntPtr.Zero || (GetWindowLong(w, -20) & 0x80) != 0) return true;
                if (DwmGetWindowAttribute(w, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                string its = AppWindows.ExeOf(w);
                if (its == null || (exe != null ? !its.Equals(exe, StringComparison.OrdinalIgnoreCase)
                    : its.Equals(AppWindows.Own, StringComparison.OrdinalIgnoreCase) || its.Equals("TextInputHost.exe", StringComparison.OrdinalIgnoreCase))) return true;
                found.Add(w);
                return true;
            }, IntPtr.Zero);
            return found;
        }

        static IntPtr Biggest(string exe)
        {
            List<IntPtr> pages;
            lock (gate) pages = new List<IntPtr>(opened.Values);   // a browser's own windows, not the pages this opened
            IntPtr best = IntPtr.Zero;
            long most = -1;
            foreach (IntPtr w in Windows(exe))
            {
                RECT r;
                if (pages.Contains(w) || !GetWindowRect(w, out r)) continue;
                long size = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (size > most) { most = size; best = w; }
            }
            return best;
        }

        // What the editor offers: each open app's name, title and what to put in the list.
        public static List<string[]> OpenApps()
        {
            var list = new List<string[]>();
            foreach (IntPtr w in Windows(null))
            {
                string exe = AppWindows.ExeOf(w);
                if (list.Exists(l => l[0].Equals(exe, StringComparison.OrdinalIgnoreCase)) || exe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) continue;
                uint pid;
                GetWindowThreadProcessId(w, out pid);
                string path = Games.PathOf(pid);
                // Store apps cannot be started by their path, so those only work while they are open.
                bool plain = path != null && path.EndsWith("\\" + exe, StringComparison.OrdinalIgnoreCase) && path.IndexOf("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase) < 0;
                var title = new StringBuilder(200);
                GetWindowText(w, title, title.Capacity);
                list.Add(new[] { exe, title.ToString(), plain ? path : exe });
            }
            list.Sort((a, b) => string.Compare(a[0], b[0], StringComparison.OrdinalIgnoreCase));
            return list;
        }

        // Shows a window over the others on a monitor, without giving it the focus. One already there keeps its size.
        internal static bool Place(IntPtr w, TileActions.Monitor on)
        {
            if (IsHungAppWindow(w)) return false;
            bool there = false;
            TileActions.WithRealPixels(() => {
                bool away = !On(w, on);
                if (IsIconic(w) || (away && IsZoomed(w))) { ShowWindow(w, 4); away = !On(w, on); }
                if (away && IsZoomed(w)) { ShowWindow(w, 4); away = !On(w, on); }   // it was full size before it was minimised
                if (away) Move(w, Room(on));
                Raise(w);
                there = On(w, on);
            });
            return there;
        }

        static bool On(IntPtr w, TileActions.Monitor on)
        {
            RECT r;
            GetWindowRect(w, out r);
            return !IsIconic(w) && on.Bounds.Contains((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
        }

        static void Move(IntPtr w, Rectangle to)
        {
            RECT r, seen;
            GetWindowRect(w, out r);
            const uint Quiet = 0x14;   // no focus, and leave the order alone
            if ((GetWindowLong(w, -16) & 0x40000) == 0)   // a size that cannot be changed: put it in the middle
            {
                SetWindowPos(w, IntPtr.Zero, to.X + (to.Width - (r.Right - r.Left)) / 2, to.Y + (to.Height - (r.Bottom - r.Top)) / 2, 0, 0, Quiet | 1);
                return;
            }
            SetWindowPos(w, IntPtr.Zero, to.X, to.Y, to.Width, to.Height, Quiet);
            // Twice, as moving between monitors of different scale resizes some; and windows have an edge that cannot be seen.
            GetWindowRect(w, out r);
            if (DwmGetWindowAttribute(w, 9, out seen, 16) != 0) seen = r;
            int left = seen.Left - r.Left, top = seen.Top - r.Top, right = r.Right - seen.Right, bottom = r.Bottom - seen.Bottom;
            SetWindowPos(w, IntPtr.Zero, to.X - left, to.Y - top, to.Width + left + right, to.Height + top + bottom, Quiet);
        }

        // Windows does not let a program behind the game put a window on top, except as one always on top: so that, for a moment.
        internal static void Raise(IntPtr w)
        {
            const uint Still = 0x13;   // keep the place, the size and the focus
            if ((GetWindowLong(w, -20) & 8) != 0) { SetWindowPos(w, new IntPtr(-1), 0, 0, 0, 0, Still); return; }
            SetWindowPos(w, new IntPtr(-1), 0, 0, 0, 0, Still);
            SetWindowPos(w, new IntPtr(-2), 0, 0, 0, 0, Still);
        }

        // The monitor less its taskbar, in real pixels. Call it inside WithRealPixels.
        internal static Rectangle Room(TileActions.Monitor on)
        {
            var info = new INFO { Size = 40 };
            var middle = new POINT { X = on.Bounds.X + on.Bounds.Width / 2, Y = on.Bounds.Y + on.Bounds.Height / 2 };
            return GetMonitorInfo(MonitorFromPoint(middle, 2), ref info) ? Rectangle.FromLTRB(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom) : on.Bounds;
        }

        // HoboDeck's own window for pictures. Clicking it puts it away.
        internal class Picture : Form
        {
            static Picture shown;
            Image image;

            Picture()
            {
                Text = "HoboDeck picture";
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                AutoScaleMode = AutoScaleMode.None;
                ShowInTaskbar = false;
                BackColor = Color.Black;
                DoubleBuffered = true;
                Click += delegate { Hide(); };
            }

            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams { get { CreateParams p = base.CreateParams; p.ExStyle |= 0x08000080; return p; } }   // never takes the focus, nor a place in Alt+Tab

            protected override void OnPaint(PaintEventArgs e)
            {
                if (image == null) return;
                Size room = ClientSize;
                double by = Math.Min((double)room.Width / image.Width, (double)room.Height / image.Height);
                int w = (int)Math.Round(image.Width * by), h = (int)Math.Round(image.Height * by);
                e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                e.Graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                e.Graphics.DrawImage(image, new Rectangle((room.Width - w) / 2, (room.Height - h) / 2, w, h));
            }

            public static string Put(string path, TileActions.Monitor on)
            {
                Image got;
                try { using (var from = new MemoryStream(File.ReadAllBytes(path))) using (Image i = Image.FromStream(from)) got = new Bitmap(i); }   // so the file is not kept open
                catch (Exception e)
                {
                    Log.Write("second screen: picture: " + e.GetType().Name);
                    return e is IOException || e is UnauthorizedAccessException ? "Picture not found" : "Cannot show it";
                }
                OnUi(() => TileActions.WithRealPixels(() => {
                    if (shown == null) shown = new Picture();
                    if (shown.image != null) shown.image.Dispose();
                    shown.image = got;
                    IntPtr w = shown.Handle;
                    Rectangle to = Room(on);
                    if (!shown.Visible) shown.Show();
                    SetWindowPos(w, IntPtr.Zero, to.X, to.Y, to.Width, to.Height, 0x14);
                    shown.Invalidate();
                    Raise(w);
                }));
                return null;
            }

            public static void Away() { OnUi(() => { if (shown != null) shown.Hide(); }); }

            static void OnUi(Action what)
            {
                if (Ui == null || !Ui.IsHandleCreated) return;
                if (Ui.InvokeRequired) Ui.Invoke(what); else what();
            }
        }

        delegate bool Each(IntPtr window, IntPtr x);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct INFO { public int Size; public RECT All, Work; public uint Flags; }
        [DllImport("user32.dll")] static extern bool EnumWindows(Each each, IntPtr x);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr w);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr w);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr w);
        [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr w);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr w);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr w, StringBuilder text, int max);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr w, uint which);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr w, int what);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr w, out RECT r);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr w, int how);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr w, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT p, uint flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr m, ref INFO info);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr w, int attribute, out int value, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr w, int attribute, out RECT value, int size);
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int AssocQueryString(int flags, int what, string of, string extra, StringBuilder to, ref uint size);
    }
}
