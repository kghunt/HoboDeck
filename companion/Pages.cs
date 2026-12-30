// Page files, for keeping a copy of your pages or giving one to a friend, and the programs that pages can follow.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace HoboDeck
{
    class PageFile
    {
        public string HoboDeck;   // the version that made it
        public List<TilePage> Pages;

        public const string Filter = "HoboDeck pages|*.hobodeck|All files|*.*";

        // Tiles whose settings are typed in, and so can hold passwords, tokens or private addresses.
        static bool Private(TileDef t) { return (t.Kind == "webhook" || t.Kind == "web" || t.Kind == "macro" || t.Kind == "toggle" || t.Kind == "monitor") && !string.IsNullOrWhiteSpace(t.Arg); }

        // Tiles that do something to the PC, or send something from it.
        static bool Acts(TileDef t) { return (t.Kind == "open" || t.Kind == "macro" || t.Kind == "toggle" || t.Kind == "keys" || t.Kind == "webhook" || t.Kind == "pack" || t.Kind == "monitor") && !string.IsNullOrWhiteSpace(t.Arg); }

        public static List<TileDef> PrivateTiles(List<TilePage> pages) { return All(pages, Private); }
        public static List<TileDef> ActingTiles(List<TilePage> pages) { return All(pages, Acts); }

        public static List<TileDef> SelfActing(List<TilePage> pages) { return All(pages, t => t.Kind == "smart" && t.Auto); }

        static List<TileDef> All(List<TilePage> pages, Predicate<TileDef> which)
        {
            var found = new List<TileDef>();
            foreach (TilePage p in pages) p.Has(t => { if (which(t)) found.Add(t); return false; });
            return found;
        }

        public static void Save(string path, List<TilePage> pages, bool leaveOutPrivate)
        {
            List<TilePage> copy = pages.ConvertAll(p => { TilePage c = p.Copy(); c.Normalise(); c.Profile = ""; return c; });
            if (leaveOutPrivate) foreach (TileDef t in PrivateTiles(copy)) t.Arg = "";
            File.WriteAllText(path, new JavaScriptSerializer { MaxJsonLength = 16 << 20 }.Serialize(new PageFile { HoboDeck = Updater.Version, Pages = copy }));
        }

        public static List<TilePage> Open(string path)
        {
            if (new FileInfo(path).Length > 8 << 20) throw new InvalidDataException();
            return Read(File.ReadAllText(path));
        }

        public static List<TilePage> Read(string json)
        {
            PageFile f = new JavaScriptSerializer { MaxJsonLength = 16 << 20 }.Deserialize<PageFile>(json);
            if (f == null || f.Pages == null) throw new InvalidDataException();
            f.Pages.RemoveAll(p => p == null);
            foreach (TilePage p in f.Pages) p.Normalise();
            if (f.Pages.Count == 0 || f.Pages.Count > 100) throw new InvalidDataException();
            return f.Pages;
        }

        // Puts pages after the ones there are. A name already taken gets a number, and tiles that go to that page follow.
        public static void Add(List<TilePage> to, List<TilePage> pages)
        {
            var names = new Dictionary<string, string>();
            foreach (TilePage p in pages)
            {
                string name = p.Name;
                for (int n = 2; to.Exists(x => x.Name == name) || names.ContainsValue(name); n++) name = p.Name + " " + n;
                if (!names.ContainsKey(p.Name)) names[p.Name] = name;
                p.Name = name;
                p.First = false;
            }
            foreach (TilePage p in pages)
                p.Has(t => { string now; if (t.Kind == "page" && t.Arg.StartsWith("go|") && names.TryGetValue(t.Arg.Substring(3), out now)) t.Arg = "go|" + now; return false; });
            to.AddRange(pages);
        }
    }

    static class AppWindows
    {
        public static readonly string Own = Path.GetFileName(System.Reflection.Assembly.GetExecutingAssembly().Location);

        // The program of the window in front, such as photoshop.exe, or null.
        public static string Front() { return ExeOf(GetForegroundWindow()); }

        public static IntPtr FrontWindow() { return GetForegroundWindow(); }

        // The biggest window of a program, whatever version of it (Discord.exe, DiscordPTB.exe), or zero.
        public static IntPtr Find(string start)
        {
            IntPtr best = IntPtr.Zero;
            long most = 0;
            EnumWindows((w, x) => {
                RECT r;
                if (!IsWindowVisible(w) || GetWindowTextLength(w) == 0) return true;
                string exe = ExeOf(w);
                if (exe == null || !exe.StartsWith(start, StringComparison.OrdinalIgnoreCase) || !GetWindowRect(w, out r)) return true;
                long size = Math.Max(1, (long)(r.Right - r.Left) * (r.Bottom - r.Top));
                if (size > most) { most = size; best = w; }
                return true;
            }, IntPtr.Zero);
            return best;
        }

        // Brings a window to the front. Windows only lets the program in front do that, so this joins it for a moment.
        public static bool Bring(IntPtr window)
        {
            if (window == IntPtr.Zero) return false;
            if (IsIconic(window)) ShowWindow(window, 9);
            uint pid, front = GetWindowThreadProcessId(GetForegroundWindow(), out pid), own = GetCurrentThreadId();
            bool joined = front != 0 && front != own && AttachThreadInput(own, front, true);
            BringWindowToTop(window);
            SetForegroundWindow(window);
            if (joined) AttachThreadInput(own, front, false);
            for (int i = 0; i < 20; i++)
            {
                if (GetForegroundWindow() == window) return true;
                System.Threading.Thread.Sleep(50);
            }
            return false;
        }

        // Every program with a window open now, as its name and the window's title.
        public static List<KeyValuePair<string, string>> Open()
        {
            var found = new List<KeyValuePair<string, string>>();
            EnumWindows((w, x) => {
                int cloaked;
                if (!IsWindowVisible(w) || GetWindowTextLength(w) == 0 || (DwmGetWindowAttribute(w, 14, out cloaked, 4) == 0 && cloaked != 0)) return true;
                string exe = ExeOf(w);
                if (exe == null || string.Equals(exe, Own, StringComparison.OrdinalIgnoreCase) || string.Equals(exe, "explorer.exe", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(exe, "TextInputHost.exe", StringComparison.OrdinalIgnoreCase)) return true;
                if (found.Exists(f => string.Equals(f.Key, exe, StringComparison.OrdinalIgnoreCase))) return true;
                var title = new StringBuilder(200);
                GetWindowText(w, title, title.Capacity);
                found.Add(new KeyValuePair<string, string>(exe, title.ToString()));
                return true;
            }, IntPtr.Zero);
            found.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            return found;
        }

        // The programs with a window, minimised ones and those on other desktops included. Ones only by the clock have none.
        public static HashSet<string> WithWindows()
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            EnumWindows((w, x) => {
                string exe = !IsWindowVisible(w) || GetWindowTextLength(w) == 0 ? null : ExeOf(w);
                if (exe != null) found.Add(exe);
                return true;
            }, IntPtr.Zero);
            return found;
        }

        internal static string ExeOf(IntPtr window)
        {
            if (window == IntPtr.Zero) return null;
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            string path = Games.PathOf(pid);
            if (path == null) return null;
            string exe = Path.GetFileName(path);
            if (!string.Equals(exe, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)) return exe;
            // Store apps sit inside a window of Windows' own.
            string inside = null;
            EnumChildWindows(window, (w, x) => {
                uint other;
                GetWindowThreadProcessId(w, out other);
                if (other == pid) return true;
                inside = Games.PathOf(other);
                return inside == null;
            }, IntPtr.Zero);
            return inside == null ? exe : Path.GetFileName(inside);
        }

        delegate bool Each(IntPtr window, IntPtr x);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr w, out RECT r);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr w);
        [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr w);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr w);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr w, int how);
        [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from, uint to, bool join);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
        [DllImport("user32.dll")] static extern bool EnumWindows(Each each, IntPtr x);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, Each each, IntPtr x);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr w);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr w, StringBuilder text, int max);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr w, int attribute, out int value, int size);
    }
}
