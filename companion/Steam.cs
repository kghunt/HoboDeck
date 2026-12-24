// Steam tiles. Everything comes from the files and registry values Steam keeps on this PC, so there is nothing to sign
// in to. Only the number of people playing a game is asked for online, which Steam gives to anyone.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HoboDeck
{
    class SteamGame
    {
        public string Id, Name, Folder;
        public int Flags;          // Steam's own: 2 is waiting for an update, 4 is installed
        public long Played;        // when last, in seconds since 1970, or 0
        public bool Installed { get { return (Flags & 4) != 0; } }
        public bool Waiting { get { return (Flags & 2) != 0; } }
    }

    // A tile's setting is one of Actions, then |id|name for those about one game.
    class Steam
    {
        public static readonly string[] Actions = { "game", "recent|1", "recent|2", "recent|3", "recent|4", "close", "players", "updates",
            "open|friends", "open|library", "open|downloads", "open|bigpicture", "status|online", "status|away", "status|invisible" };
        public static readonly string[] ActionNames = { "Play a game", "Last game played", "The one before that", "Third last game played", "Fourth last game played",
            "Close a game", "People playing a game", "Updates", "Open friends", "Open the library", "Open downloads", "Open Big Picture", "Show me as online", "Show me as away", "Show me as invisible" };
        const string Redistributables = "228980";   // listed like a game, but not one

        public static bool OneGame(string arg) { string w = What(arg); return w == "game" || w == "close" || w == "players"; }
        public static bool Tappable(string arg) { return What(arg) != "players"; }

        // The part of a setting that is in Actions.
        public static string What(string arg)
        {
            string[] p = (arg ?? "").Split('|');
            return p[0] == "game" || p[0] == "close" || p[0] == "players" || p[0] == "updates" || p.Length < 2 ? p[0] : p[0] + "|" + p[1];
        }

        // The game a setting is about, or null. Ids go into links, so they are never anything but a number.
        public static string IdIn(string arg)
        {
            string[] p = (arg ?? "").Split('|');
            return OneGame(arg) && p.Length > 1 && Regex.IsMatch(p[1], @"^\d{1,10}$") ? p[1] : null;
        }

        static string NameIn(string arg) { string[] p = (arg ?? "").Split(new[] { '|' }, 3); return p.Length > 2 ? p[2] : ""; }

        public static string Setting(string what, SteamGame g) { return g == null ? what : what + "|" + g.Id + "|" + g.Name; }

        public static string DefaultLabel(string arg)
        {
            string what = What(arg), name = NameIn(arg);
            switch (what)
            {
                case "game": return name == "" ? "Steam game" : name;
                case "players": return name == "" ? "Players" : name;
                case "close": return name == "" ? "Close game" : "Close " + name;
                case "updates": return "Steam updates";
                case "open|friends": return "Friends";
                case "open|library": return "Library";
                case "open|downloads": return "Downloads";
                case "open|bigpicture": return "Big Picture";
                case "status|online": return "Online";
                case "status|away": return "Away";
                case "status|invisible": return "Invisible";
                default: return what == "recent|1" ? "Last game" : "Recent game";
            }
        }

        public static string IconFor(string arg)
        {
            string id = IdIn(arg), picture = id == null || What(arg) == "close" ? null : Picture(id);
            if (picture != null) return picture;
            switch (What(arg))
            {
                case "close": return "g:E711";
                case "updates": return "";       // a number has no icon
                case "players": return "";
                case "open|friends": return "g:E716";
                case "open|library": return "g:E8F1";
                case "open|downloads": return "g:E896";
                case "open|bigpicture": return "g:E7F4";
                case "status|online": return "g:E77B";
                case "status|away": return "g:E708";
                case "status|invisible": return "g:E72E";
                default: return "g:E7FC";
            }
        }

        // ---- What Steam keeps on this PC ----

        public static string Root = FindRoot();                                          // where Steam is, or null
        public static Func<string> Running = ReadRunning;                                // the id of the game being played, or null
        public static Func<string, bool> Updating = id => Value(@"\Apps\" + id, "Updating") == 1;

        static int Value(string under, string name)
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam" + under))
            {
                object v = k == null ? null : k.GetValue(name);
                return v is int ? (int)v : 0;
            }
        }

        static string ReadRunning()
        {
            int id = Value("", "RunningAppID");
            return id == 0 ? null : ((uint)id).ToString(CultureInfo.InvariantCulture);
        }

        static string FindRoot()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    string path = k == null ? null : k.GetValue("SteamPath") as string;
                    return string.IsNullOrEmpty(path) || !Directory.Exists(path) ? null : path.Replace('/', '\\');
                }
            }
            catch (Exception e) { Log.Write("steam: " + e.GetType().Name); return null; }
        }

        // Trade mark signs and the like cannot be drawn by the deck, and | separates the parts of a setting.
        static string Clean(string name) { return Regex.Replace(Regex.Replace(name, "[\u2122\u00AE\u00A9]", ""), @"[|\s]+", " ").Trim(); }

        static string Field(string text, string name)
        {
            Match m = Regex.Match(text, "^\t\"" + name + "\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return m.Success ? Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1") : "";
        }

        // Every game in every library, by name.
        public static List<SteamGame> Read()
        {
            var all = new List<SteamGame>();
            if (Root == null) return all;
            var places = new List<string> { Root };
            string list = Path.Combine(Root, "steamapps\\libraryfolders.vdf");
            if (File.Exists(list))
                foreach (Match m in Regex.Matches(File.ReadAllText(list), "\"path\"\\s+\"([^\"]+)\""))
                {
                    string path = m.Groups[1].Value.Replace("\\\\", "\\");
                    if (!places.Exists(p => string.Equals(p.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) places.Add(path);
                }
            foreach (string place in places)
            {
                string apps = Path.Combine(place, "steamapps");
                if (!Directory.Exists(apps)) continue;   // such as a drive that is unplugged
                foreach (string file in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    try
                    {
                        string text = File.ReadAllText(file), folder = Field(text, "installdir");
                        var g = new SteamGame { Id = Field(text, "appid"), Name = Clean(Field(text, "name")) };
                        if (!Regex.IsMatch(g.Id, @"^\d{1,10}$") || g.Id == Redistributables || g.Name == "" || all.Exists(x => x.Id == g.Id)) continue;
                        int.TryParse(Field(text, "StateFlags"), out g.Flags);
                        long.TryParse(Field(text, "LastPlayed"), out g.Played);
                        if (folder != "" && folder.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && folder.Trim('.') != "") g.Folder = Path.Combine(apps, "common", folder) + "\\";
                        all.Add(g);
                    }
                    catch (IOException) { }   // being written just now
                    catch (UnauthorizedAccessException) { }
                }
            }
            all.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            return all;
        }

        static readonly Dictionary<string, string> pictures = new Dictionary<string, string>();

        // The game's own small icon, as a tile's icon setting, or null.
        static string Picture(string id)
        {
            lock (pictures)
            {
                string found;
                if (pictures.TryGetValue(id, out found)) return found;
                try
                {
                    string dir = Root == null ? null : Path.Combine(Root, "appcache\\librarycache", id);
                    if (dir == null || !Directory.Exists(dir)) return null;
                    foreach (string f in Directory.GetFiles(dir, "*.jpg"))
                        if (Regex.IsMatch(Path.GetFileName(f), "^[0-9a-f]{40}\\.jpg$")) return pictures[id] = Icons.FromFile(f);
                }
                catch (Exception e) { Log.Write("steam icon: " + e.GetType().Name); }
                return pictures[id] = null;
            }
        }

        // ---- Tiles ----

        class Count { public long People; }
        readonly Latest<List<SteamGame>> games = new Latest<List<SteamGame>>(Read, 20, 120);
        readonly Dictionary<string, Latest<Count>> people = new Dictionary<string, Latest<Count>>();
        string wasRunning;

        List<SteamGame> Games(out string running)
        {
            running = Running();
            lock (games) if (running != wasRunning) { wasRunning = running; games.Again(); }   // what was played last has changed
            string why;
            return games.Get(out why);
        }

        // The one being played, then the others by when they were last.
        static List<SteamGame> Recent(List<SteamGame> all, string running)
        {
            List<SteamGame> played = all.FindAll(g => g.Id == running || (g.Played > 0 && g.Installed));
            played.Sort((a, b) => a.Id == running ? (b.Id == running ? 0 : -1) : b.Id == running ? 1 : b.Played.CompareTo(a.Played));
            return played;
        }

        static SteamGame RecentIn(string arg, List<SteamGame> all, string running)
        {
            int n;
            if (all == null || !int.TryParse(arg.Substring(arg.IndexOf('|') + 1), out n) || n < 1) return null;
            List<SteamGame> list = Recent(all, running);
            return n <= list.Count ? list[n - 1] : null;
        }

        public TileView Describe(string arg, bool ownLabel)
        {
            if (Root == null) return new TileView { Detail = "Steam not found" };
            string what = What(arg), id = IdIn(arg), running;
            if (what == "players") return Players(id);
            if (what.StartsWith("open|") || what.StartsWith("status|")) return new TileView();
            List<SteamGame> all = Games(out running);
            if (what == "updates") return Updates(all);
            if (what == "close")
            {
                SteamGame on = all == null || running == null ? null : all.Find(g => g.Id == running);
                bool this1 = running != null && (id == null || id == running);
                return new TileView { Detail = this1 ? (id == null && on != null ? on.Name : "Playing") : "Not running" };
            }
            bool recent = what.StartsWith("recent|");
            if (!recent && id == null) return new TileView { Detail = "Choose a game" };
            if (all == null) return new TileView();
            SteamGame game = recent ? RecentIn(what, all, running) : all.Find(g => g.Id == id);
            if (game == null) return new TileView { Detail = recent ? "None yet" : "Not installed" };
            var v = new TileView { Lit = game.Id == running };
            v.Detail = v.Lit ? "Playing" : Updating(game.Id) ? "Updating" : !game.Installed ? "Not installed" : game.Waiting ? "Update waiting" : "";
            if (recent)
            {
                if (ownLabel) v.Label = game.Name; else if (v.Detail == "") v.Detail = game.Name;
                string picture = Picture(game.Id);
                if (picture != null) v.Icon = Icons.Get(picture);
            }
            return v;
        }

        static TileView Updates(List<SteamGame> all)
        {
            if (all == null) return new TileView { Value = "--" };
            List<SteamGame> waiting = all.FindAll(g => g.Waiting);
            SteamGame now = waiting.Find(g => Updating(g.Id));
            return new TileView { Value = waiting.Count.ToString(CultureInfo.InvariantCulture), Lit = now != null,
                                  Detail = now != null ? now.Name : waiting.Count == 0 ? "All up to date" : waiting.Count == 1 ? waiting[0].Name : "Waiting" };
        }

        public static string Api = "https://api.steampowered.com";

        TileView Players(string id)
        {
            if (id == null) return new TileView { Value = "--", Detail = "Choose a game" };
            Latest<Count> latest;
            lock (people)
                if (!people.TryGetValue(id, out latest))
                    people[id] = latest = new Latest<Count>(() => {
                        object v = Http.Get(Http.Map(Http.Parse(Http.Send("GET", Api + "/ISteamUserStats/GetNumberOfCurrentPlayers/v1/?appid=" + id)), "response"), "player_count");
                        if (v == null) throw new Trouble("No figures");
                        return new Count { People = (long)Http.Num(v) };
                    }, 60, 600);
            string why;
            Count c = latest.Get(out why);
            return c == null ? new TileView { Value = "--", Detail = why ?? "" } : new TileView { Value = c.People.ToString("N0", CultureInfo.InvariantCulture), Detail = "playing now" };
        }

        // ---- Taps ----

        // Holding a tile is deliberate, so it closes the game at once. A tap could be a slip, so it needs a second one.
        public const int AskFor = 30;    // seconds to tap again in
        public const int ForceFor = 90;  // seconds in which the next try forces a game that did not go when asked
        string askedBy;                // the tile waiting for a second tap
        DateTime askedUntil;
        readonly HashSet<int> told = new HashSet<int>();   // programs already asked to close
        DateTime toldAt = DateTime.MinValue;

        // Would this tap only ask for a second one?
        public bool Asks(string tile, string arg, bool held)
        {
            return !held && What(arg) == "close" && ToClose(arg) != null && !StillOpen() && (askedBy != tile || DateTime.UtcNow > askedUntil);
        }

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

        static string ToClose(string arg)
        {
            string running = Running(), id = IdIn(arg);
            return running != null && (id == null || id == running) ? running : null;
        }

        static void Go(string link) { Launch("steam://" + link); }
        public static Action<string> Launch = link => TileActions.Run(new TileDef { Kind = "open", Arg = link });

        // Returns a short note to show for a moment, or null.
        public string Tap(string tile, string arg, bool held = false)
        {
            if (Root == null) return "Steam not found";
            string what = What(arg), running;
            if (what == "close") return Close(tile, arg, held);
            if (what == "updates") { Go("open/downloads"); return null; }
            if (Array.IndexOf(Actions, what) >= 0 && (what.StartsWith("open|") || what.StartsWith("status|")))
            {
                Go(what.StartsWith("open|") ? "open/" + what.Substring(5) : "friends/status/" + what.Substring(7));
                return what.StartsWith("status|") ? "Done" : null;
            }
            string id = IdIn(arg);
            if (what.StartsWith("recent|"))
            {
                List<SteamGame> all = Games(out running) ?? Read();
                SteamGame g = RecentIn(what, all, running);
                id = g == null ? null : g.Id;
            }
            if (id == null) return what == "game" ? "Choose a game" : "None yet";
            if (id == Running()) return "Already playing";
            Go("rungameid/" + id);
            return "Starting";
        }

        // Asks the game to close, as its X would. One that has not gone by the next time is made to.
        string Close(string tile, string arg, bool held)
        {
            string id = ToClose(arg);
            if (id == null) return "Not running";
            SteamGame game = Read().Find(g => g.Id == id);
            if (game == null || game.Folder == null) { Log.Write("steam: the game's folder is not known"); return "Cannot close it"; }
            List<Process> open = InFolder(game.Folder);
            try
            {
                if (open.Count == 0) { Log.Write("steam: found none of the game's programs"); return "Cannot find it"; }
                bool force = StillOpen();
                if (Asks(tile, arg, held))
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
                    catch (System.ComponentModel.Win32Exception e) { Log.Write("steam: " + e.Message); }
                lock (told) toldAt = DateTime.UtcNow;
                Log.Write("steam: " + (force ? "forced " : "asked ") + sent + " of " + open.Count + " programs to close");
                return sent > 0 ? "Closing" : force ? "It will not close" : "No window to close";
            }
            finally { foreach (Process p in open) p.Dispose(); }
        }

        static List<Process> InFolder(string folder)
        {
            var found = new List<Process>();
            foreach (Process p in Process.GetProcesses())
            {
                string path = p.Id <= 4 ? null : HoboDeck.Games.PathOf((uint)p.Id);
                if (path != null && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) found.Add(p);
                else p.Dispose();
            }
            return found;
        }

        // ---- Pages for games ----

        const string Mark = " (Steam)";
        // How a page's list of apps names a Steam game.
        public static string PageName(SteamGame g) { return Regex.Replace(g.Name.Replace(",", ""), " +", " ").Trim() + Mark; }
        public static bool InPages(List<TilePage> pages) { return pages.Exists(p => (p.Games ?? "").IndexOf(Mark, StringComparison.OrdinalIgnoreCase) >= 0); }

        public string NowPlaying()
        {
            string running;
            List<SteamGame> all = Root == null || Running() == null ? null : Games(out running);
            if (all == null) return null;
            string id = Running();
            SteamGame g = all.Find(x => x.Id == id);
            return g == null ? null : PageName(g);
        }
    }
}
