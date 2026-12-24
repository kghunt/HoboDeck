// Epic Games tiles. Everything comes from the files Epic's launcher keeps on this PC about installed games, so there is
// nothing to sign in to. The launcher does not say which game is running or when one was last played, so HoboDeck looks
// for the game's programs and remembers the last ones itself.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace HoboDeck
{
    class EpicGame
    {
        public string Id, Name, Folder, Program;   // Program is its .exe, for the icon
        public string Link;                        // how the launcher's links name it
        public bool Ready;                         // not still being installed
    }

    // Closes a game by its folder, for Steam and Epic tiles.
    // Holding a tile is deliberate, so it closes the game at once. A tap could be a slip, so it needs a second one.
    class GameCloser
    {
        public const int AskFor = 30;    // seconds to tap again in
        public const int ForceFor = 90;  // seconds in which the next try forces a game that did not go when asked
        readonly string log;
        string askedBy;                // the tile waiting for a second tap
        DateTime askedUntil;
        readonly HashSet<int> told = new HashSet<int>();   // programs already asked to close
        DateTime toldAt = DateTime.MinValue;

        public GameCloser(string log) { this.log = log; }

        // Would this tap only ask for a second one?
        public bool Asks(string tile, bool held) { return !held && !StillOpen() && (askedBy != tile || DateTime.UtcNow > askedUntil); }

        // Is a game that was asked to close a moment ago still here?
        public bool StillOpen()
        {
            int[] ids;
            lock (told)
            {
                if (DateTime.UtcNow - toldAt > TimeSpan.FromSeconds(ForceFor)) return false;
                ids = new int[told.Count];
                told.CopyTo(ids);
            }
            return Array.Exists(ids, id => {
                try { using (Process p = Process.GetProcessById(id)) return !p.HasExited; }
                catch (ArgumentException) { return false; }                              // gone
                catch (System.ComponentModel.Win32Exception) { return true; }            // there, but not ours to look at
                catch (InvalidOperationException) { return false; }
            });
        }

        // Asks the game to close, as its X would. One that has not gone by the next time is made to.
        public string Close(string tile, string folder, bool held)
        {
            if (folder == null) { Log.Write(log + ": the game's folder is not known"); return "Cannot close it"; }
            List<Process> open = InFolder(folder);
            try
            {
                if (open.Count == 0) { Log.Write(log + ": found none of the game's programs"); return "Cannot find it"; }
                bool force = StillOpen();
                if (Asks(tile, held))
                {
                    askedBy = tile;
                    askedUntil = DateTime.UtcNow.AddSeconds(AskFor);
                    return "Tap again to close";
                }
                askedBy = null;
                int sent = 0;
                lock (told) told.Clear();
                foreach (Process p in open)
                    try
                    {
                        if (force) { p.Kill(); lock (told) told.Add(p.Id); sent++; }
                        else if (p.CloseMainWindow()) { lock (told) told.Add(p.Id); sent++; }
                    }
                    catch (InvalidOperationException) { }          // it has just gone
                    catch (System.ComponentModel.Win32Exception e) { Log.Write(log + ": " + e.Message); }
                lock (told) toldAt = DateTime.UtcNow;
                Log.Write(log + ": " + (force ? "forced " : "asked ") + sent + " of " + open.Count + " programs to close");
                return sent > 0 ? "Closing" : force ? "It will not close" : "No window to close";
            }
            finally { foreach (Process p in open) p.Dispose(); }
        }

        static List<Process> InFolder(string folder)
        {
            var found = new List<Process>();
            foreach (Process p in Process.GetProcesses())
            {
                string path = p.Id <= 4 ? null : Games.PathOf((uint)p.Id);
                if (path != null && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) found.Add(p);
                else p.Dispose();
            }
            return found;
        }
    }

    // A tile's setting is one of Actions, then |id|name for those about one game.
    class Epic
    {
        public static readonly string[] Actions = { "game", "recent|1", "recent|2", "recent|3", "close", "open|library", "open|store" };
        public static readonly string[] ActionNames = { "Play a game", "Last game played", "The one before that", "Third last game played", "Close a game", "Open the library", "Open the store" };

        public static bool OneGame(string arg) { string w = What(arg); return w == "game" || w == "close"; }

        // The part of a setting that is in Actions.
        public static string What(string arg)
        {
            string[] p = (arg ?? "").Split('|');
            return p[0] == "game" || p[0] == "close" || p.Length < 2 ? p[0] : p[0] + "|" + p[1];
        }

        // Ids go into links, so nothing but these characters.
        static bool IsId(string id) { return id != null && Regex.IsMatch(id, @"\A[A-Za-z0-9_.\-]{1,64}\z"); }

        // The game a setting is about, or null.
        public static string IdIn(string arg)
        {
            string[] p = (arg ?? "").Split('|');
            return OneGame(arg) && p.Length > 1 && IsId(p[1]) ? p[1] : null;
        }

        static string NameIn(string arg) { string[] p = (arg ?? "").Split(new[] { '|' }, 3); return p.Length > 2 ? p[2] : ""; }

        public static string Setting(string what, EpicGame g) { return g == null ? what : what + "|" + g.Id + "|" + g.Name; }

        public static string DefaultLabel(string arg)
        {
            string what = What(arg), name = NameIn(arg);
            switch (what)
            {
                case "game": return name == "" ? "Epic game" : name;
                case "close": return name == "" ? "Close game" : "Close " + name;
                case "open|library": return "Epic library";
                case "open|store": return "Epic store";
                default: return what == "recent|1" ? "Last game" : "Recent game";
            }
        }

        public static string IconFor(string arg)
        {
            string what = What(arg), id = IdIn(arg);
            if (what == "game" && id != null)
            {
                EpicGame g = Lately().Find(x => x.Id == id);
                string picture = g == null ? null : Picture(g);
                if (picture != null) return picture;
            }
            return what == "close" ? "g:E711" : what == "open|library" ? "g:E8F1" : what == "open|store" ? "g:E719" : "g:E7FC";
        }

        // ---- What the launcher keeps on this PC ----

        public static string Root = FindRoot();   // the folder with a file about each game, or null

        static string FindRoot()
        {
            try
            {
                string data = null;
                using (RegistryKey all = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
                using (RegistryKey k = all.OpenSubKey(@"SOFTWARE\Epic Games\EpicGamesLauncher")) data = k == null ? null : k.GetValue("AppDataPath") as string;
                if (string.IsNullOrEmpty(data)) data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data");
                string found = Path.Combine(data, "Manifests");
                return Directory.Exists(found) ? found : null;
            }
            catch (Exception e) { Log.Write("epic: " + e.GetType().Name); return null; }
        }

        static string Clean(string name) { return Regex.Replace(Regex.Replace(name, "[\u2122\u00AE\u00A9]", ""), @"[|\s]+", " ").Trim(); }

        static string Text(Dictionary<string, object> d, string name) { object v; return d.TryGetValue(name, out v) ? v as string ?? "" : ""; }

        // Everything in this folder may be closed, so it must be one that only a game has.
        static string GameFolder(string path)
        {
            try
            {
                if (path.Length < 4 || !Regex.IsMatch(path, @"\A[A-Za-z]:[\\/]")) return null;
                string full = Path.GetFullPath(path).TrimEnd('\\') + "\\";
                if (full.Length < 4 || full.Equals(Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase)) return null;
                foreach (Environment.SpecialFolder f in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.CommonApplicationData })
                    if ((Environment.GetFolderPath(f).TrimEnd('\\') + "\\").StartsWith(full, StringComparison.OrdinalIgnoreCase)) return null;
                string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
                if (full.StartsWith(windows, StringComparison.OrdinalIgnoreCase) || AppDomain.CurrentDomain.BaseDirectory.StartsWith(full, StringComparison.OrdinalIgnoreCase)) return null;
                return full;
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        // Every installed game, by name.
        public static List<EpicGame> Read()
        {
            var all = new List<EpicGame>();
            if (Root == null || !Directory.Exists(Root)) return all;
            foreach (string file in Directory.GetFiles(Root, "*.item"))
            {
                try
                {
                    var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object>;
                    if (d == null) continue;
                    string main = Text(d, "MainGameAppName"), program = Text(d, "LaunchExecutable");
                    var g = new EpicGame { Id = Text(d, "AppName"), Name = Clean(Text(d, "DisplayName")), Folder = GameFolder(Text(d, "InstallLocation")) };
                    // Extra content and Unreal Engine are listed the same way.
                    if (!IsId(g.Id) || g.Name == "" || program == "" || (main != "" && main != g.Id) || NotAGame(d) || all.Exists(x => x.Id == g.Id)) continue;
                    object part;
                    g.Ready = !(d.TryGetValue("bIsIncompleteInstall", out part) && part is bool && (bool)part);
                    string space = Text(d, "CatalogNamespace"), item = Text(d, "CatalogItemId");
                    g.Link = IsId(space) && IsId(item) ? space + "%3A" + item + "%3A" + g.Id : g.Id;
                    if (g.Folder != null && program.IndexOfAny(Path.GetInvalidPathChars()) < 0)
                        g.Program = Path.Combine(g.Folder, program.Replace('/', '\\').TrimStart('\\'));
                    all.Add(g);
                }
                catch (IOException) { }                      // being written just now
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }                // not JSON
                catch (InvalidOperationException) { }
            }
            all.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            return all;
        }

        // For icons, which are asked for each time a tile is drawn.
        static readonly object lately = new object();
        static List<EpicGame> last;
        static DateTime lastAt;
        static List<EpicGame> Lately()
        {
            lock (lately)
            {
                if (last == null || DateTime.UtcNow - lastAt > TimeSpan.FromSeconds(10)) { last = Read(); lastAt = DateTime.UtcNow; }
                return last;
            }
        }

        static bool NotAGame(Dictionary<string, object> d)
        {
            object v;
            var kinds = d.TryGetValue("AppCategories", out v) ? v as object[] : null;
            return kinds != null && Array.Exists(kinds, k => k as string == "engines" || k as string == "plugins" || k as string == "addons" || k as string == "digitalextras");
        }

        static readonly Dictionary<string, string> pictures = new Dictionary<string, string>();

        // The game's own icon, from its program, as a tile's icon setting, or null.
        static string Picture(EpicGame g)
        {
            if (g.Program == null) return null;
            lock (pictures)
            {
                string found;
                if (pictures.TryGetValue(g.Program, out found)) return found;
                if (!File.Exists(g.Program)) return null;   // perhaps not yet
                try { found = Icons.FromProgram(g.Program); }
                catch (Exception e) { Log.Write("epic icon: " + e.GetType().Name); }
                return pictures[g.Program] = found;
            }
        }

        // ---- What is being played ----

        class Now { public List<EpicGame> All; public string Running; }   // Running is an id, or null
        readonly Config config;
        readonly Latest<Now> now;
        readonly GameCloser closer = new GameCloser("epic");

        public Epic(Config config)
        {
            this.config = config;
            now = new Latest<Now>(Look, 2, 20);
        }

        Now Look()
        {
            var n = new Now { All = Read() };
            n.Running = RunningIn(n.All);
            if (n.Running != null) config.PlayedEpic(n.Running);
            return n;
        }

        // Games whose programs are open; with more than one, the one started last.
        static string RunningIn(List<EpicGame> all)
        {
            if (!all.Exists(g => g.Folder != null)) return null;
            string best = null;
            DateTime latest = DateTime.MinValue;
            foreach (Process p in Process.GetProcesses())
                using (p)
                {
                    string path = p.Id <= 4 ? null : Games.PathOf((uint)p.Id);
                    EpicGame g = path == null ? null : all.Find(x => x.Folder != null && path.StartsWith(x.Folder, StringComparison.OrdinalIgnoreCase));
                    if (g == null) continue;
                    DateTime started = DateTime.MinValue;
                    try { started = p.StartTime; }
                    catch (InvalidOperationException) { continue; }   // it has just gone
                    catch (System.ComponentModel.Win32Exception) { }
                    if (best == null || started > latest) { best = g.Id; latest = started; }
                }
            return best;
        }

        static bool IsRunning(EpicGame g) { return g != null && RunningIn(new List<EpicGame> { g }) != null; }

        Now Get() { string why; return now.Get(out why); }

        // The program of the game HoboDeck has noticed, so that one is remembered without a tile on show.
        string sawLast;
        public void Saw(string program)
        {
            if (program == sawLast) return;
            sawLast = program;
            if (program == null || Root == null) return;
            EpicGame g = Read().Find(x => x.Folder != null && program.StartsWith(x.Folder, StringComparison.OrdinalIgnoreCase));
            if (g != null) config.PlayedEpic(g.Id);
        }

        EpicGame RecentIn(string what, List<EpicGame> all)
        {
            int n;
            if (!int.TryParse(what.Substring(what.IndexOf('|') + 1), out n) || n < 1) return null;
            foreach (string id in config.EpicNow)
            {
                EpicGame g = all.Find(x => x.Id == id);
                if (g != null && --n == 0) return g;
            }
            return null;
        }

        // ---- Tiles ----

        public TileView Describe(string arg, bool ownLabel)
        {
            if (Root == null) return new TileView { Detail = "Epic not found" };
            string what = What(arg), id = IdIn(arg);
            if (what.StartsWith("open|")) return new TileView();
            if (what == "game" && id == null) return new TileView { Detail = "Choose a game" };
            Now n = Get();
            if (n == null) return new TileView();
            if (what == "close")
            {
                EpicGame on = n.All.Find(g => g.Id == n.Running);
                return new TileView { Detail = on == null || (id != null && id != on.Id) ? "Not running" : id == null ? on.Name : "Playing" };
            }
            bool recent = what.StartsWith("recent|");
            EpicGame game = recent ? RecentIn(what, n.All) : n.All.Find(g => g.Id == id);
            if (game == null) return new TileView { Detail = recent ? "None yet" : "Not installed" };
            var v = new TileView { Lit = game.Id == n.Running };
            v.Detail = v.Lit ? "Playing" : game.Ready ? "" : "Installing";
            if (recent)
            {
                if (ownLabel) v.Label = game.Name; else if (v.Detail == "") v.Detail = game.Name;
                string picture = Picture(game);
                if (picture != null) v.Icon = Icons.Get(picture);
            }
            return v;
        }

        // The game a close tile is about, if it is open.
        static EpicGame ToClose(string arg)
        {
            List<EpicGame> all = Read();
            string id = IdIn(arg);
            if (id == null) id = RunningIn(all);
            EpicGame g = all.Find(x => x.Id == id);
            return IsRunning(g) ? g : null;
        }

        public bool Asks(string tile, string arg, bool held) { return What(arg) == "close" && closer.Asks(tile, held) && ToClose(arg) != null; }
        public bool StillOpen() { return closer.StillOpen(); }

        static void Go(string link) { Launch("com.epicgames.launcher://" + link); }
        public static Action<string> Launch = link => TileActions.Run(new TileDef { Kind = "open", Arg = link });

        // Returns a short note to show for a moment, or null.
        public string Tap(string tile, string arg, bool held = false)
        {
            if (Root == null) return "Epic not found";
            string what = What(arg), id = IdIn(arg);
            if (what == "close")
            {
                EpicGame open = ToClose(arg);
                string note = open == null ? "Not running" : closer.Close(tile, open.Folder, held);
                now.Again();
                return note;
            }
            if (what == "open|library" || what == "open|store") { Go(what.Substring(5)); return null; }
            bool recent = Array.IndexOf(Actions, what) >= 0 && what.StartsWith("recent|");
            if (!recent && (what != "game" || id == null)) return "Choose a game";
            List<EpicGame> all = Read();
            EpicGame g = recent ? RecentIn(what, all) : all.Find(x => x.Id == id);
            if (g == null) return recent ? "None yet" : "Not installed";
            if (IsRunning(g)) return "Already playing";
            Go("apps/" + g.Link + "?action=launch&silent=true");
            return "Starting";
        }

        // ---- Pages for games ----

        const string Mark = " (Epic)";
        // How a page's list of apps names an Epic game.
        public static string PageName(EpicGame g) { return Regex.Replace(g.Name.Replace(",", ""), " +", " ").Trim() + Mark; }
        public static bool InPages(List<TilePage> pages) { return pages.Exists(p => (p.Games ?? "").IndexOf(Mark, StringComparison.OrdinalIgnoreCase) >= 0); }

        public string NowPlaying()
        {
            Now n = Root == null ? null : Get();
            EpicGame g = n == null ? null : n.All.Find(x => x.Id == n.Running);
            return g == null ? null : PageName(g);
        }
    }
}
