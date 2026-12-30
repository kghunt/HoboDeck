// The game data tile: speed, gear, health and so on, from games that offer such things to other programs themselves.
// Nothing here reads a game's memory. Each game has its own way:
//   Counter-Strike 2      posts JSON to an address in a small settings file (Valve's Game State Integration)
//   Forza                 sends "Data Out" packets to an address set in the game
//   BeamNG, Live for Speed   send OutGauge packets to an address set in the game
//   Euro/American Truck Simulator   have an official plugin system; the plugin is RenCloud's scs-sdk-plugin
//   Assetto Corsa (and Competizione)   share a block of figures that is meant for this
//   Elite Dangerous       keeps a Status.json file up to date
// Everything arrives on one port, and only from this PC.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace HoboDeck
{
    // What one game last said: a tile for each of its readings.
    class GameReadings
    {
        public string Game, Short;    // Short goes on every tile, before what it says itself
        public DateTime At = DateTime.UtcNow;
        public readonly Dictionary<string, TileView> All = new Dictionary<string, TileView>();

        public void Set(string what, string value, string detail = "", double bar = -1, bool lit = false)
        {
            All[what] = new TileView { Value = value, Detail = detail == "" ? Game : Short + ", " + detail, Bar = bar < 0 || double.IsNaN(bar) ? -1 : (int)Math.Min(100, Math.Round(bar)), Lit = lit };
        }

        public void Speed(double metresPerSecond, string detail = "", bool lit = false)
        {
            double s = Math.Abs(metresPerSecond);
            Set("speed", Whole(s * 3.6), detail == "" ? "km/h" : detail, -1, lit);
            Set("mph", Whole(s * 2.236936), "mph", -1, lit);
        }

        // Lit near the top, as a shift light.
        public void Rpm(double rpm, double max) { Set("rpm", Whole(rpm), "rpm", max > 0 ? rpm * 100 / max : -1, max > 0 && rpm > max * 0.93); }
        // 0 is neutral, and below it reverse.
        public void Gear(int gear) { Set("gear", gear < 0 ? "R" : gear == 0 ? "N" : gear.ToString(CultureInfo.InvariantCulture)); }
        // As a part of a full tank.
        public void Fuel(double part, string detail = "") { Set("fuel", Whole(part * 100) + "%", detail, part * 100, part < 0.15); }

        public static string Whole(double d) { return double.IsNaN(d) || double.IsInfinity(d) ? "--" : Math.Round(d).ToString("0", CultureInfo.InvariantCulture); }
    }

    class GameData
    {
        public const int Port = 47801;
        public const string PluginPage = "https://github.com/RenCloud/scs-sdk-plugin/releases";

        // What a tile can show: its setting, its name in the list, and its usual label.
        static readonly string[][] Readings = {
            new[] { "speed", "Speed in km/h (ETS2, ATS, Forza, BeamNG, LFS, Assetto Corsa)", "Speed" }, new[] { "mph", "Speed in mph (ETS2, ATS, Forza, BeamNG, LFS, Assetto Corsa)", "Speed" }, new[] { "gear", "Gear (ETS2, ATS, Forza, BeamNG, LFS, Assetto Corsa)", "Gear" },
            new[] { "rpm", "Engine revs (ETS2, ATS, Forza, BeamNG, LFS, Assetto Corsa)", "Revs" }, new[] { "fuel", "Fuel (ETS2, ATS, Forza, BeamNG, LFS, Assetto Corsa, Elite)", "Fuel" }, new[] { "place", "Race position (Forza)", "Position" },
            new[] { "left", "Distance left (km in ETS2, miles in ATS)", "To go" }, new[] { "leftmi", "Distance left in miles (ETS2, ATS)", "To go" },
            new[] { "limit", "Speed limit (km/h in ETS2, mph in ATS)", "Limit" }, new[] { "limitmph", "Speed limit in mph (ETS2, ATS)", "Limit" }, new[] { "rest", "Time until rest (ETS2, ATS)", "Rest in" },
            new[] { "health", "Health (CS2)", "Health" }, new[] { "armour", "Armour (CS2)", "Armour" }, new[] { "ammo", "Ammo (CS2)", "Ammo" },
            new[] { "money", "Money (CS2)", "Money" }, new[] { "kd", "Kills and deaths (CS2)", "K / D" }, new[] { "score", "Score (CS2)", "Score" },
            new[] { "cargo", "Cargo (Elite)", "Cargo" }, new[] { "credits", "Credits (Elite)", "Credits" }
        };
        public static readonly string[] Args = Array.ConvertAll(Readings, r => r[0]), Names = Array.ConvertAll(Readings, r => r[1]);
        public static string DefaultLabel(string arg) { string[] r = Array.Find(Readings, x => x[0] == arg); return r == null ? "Game data" : r[2]; }

        // Which games have each reading, for the editor.
        public static string GamesWith(string arg)
        {
            switch (arg)
            {
                case "speed": case "mph": case "gear": case "rpm": return "Euro Truck Simulator 2, American Truck Simulator, Forza, BeamNG.drive, Live for Speed and Assetto Corsa";
                case "fuel": return "the truck simulators, Forza, BeamNG.drive, Live for Speed, Assetto Corsa and Elite Dangerous";
                case "place": return "Forza";
                case "left": case "leftmi": case "limit": case "limitmph": case "rest": return "Euro Truck Simulator 2 and American Truck Simulator";
                case "cargo": case "credits": return "Elite Dangerous";
                default: return "Counter-Strike 2";
            }
        }

        readonly object gate = new object();
        GameReadings posted, sent;    // the last from Counter-Strike, and in packets
        bool listening;
        string trouble;
        DateTime lookedAt;
        GameReadings found;
        public int ListenOn = Port;   // other ones for tests

        public TileView Describe(string arg)
        {
            Listen();
            GameReadings g = Now();
            if (g == null) return new TileView { Value = "--", Detail = trouble ?? Silent(Playing) };
            TileView v;
            return g.All.TryGetValue(arg, out v) ? v : new TileView { Value = "--", Detail = "Not in " + g.Short };
        }

        // The game being played, whether or not it has anything to say.
        public volatile GameState Playing;

        // What to show while nothing is heard: which game that is about, and what it needs.
        public static string Silent(GameState game)
        {
            if (game == null || game.Path == null) return "No game running";
            string exe = Path.GetFileNameWithoutExtension(game.Path).ToLowerInvariant();
            if (exe == "cs2") return Token() == null ? "CS2: set it up first" : "CS2: waiting";
            if (exe == "eurotrucks2") return "ETS2: needs its plugin";
            if (exe == "amtrucks") return "ATS: needs its plugin";
            if (exe.StartsWith("forza")) return "Forza: Data Out is off";
            if (exe.StartsWith("beamng")) return "BeamNG: OutGauge off";
            if (exe == "lfs") return "LFS: OutGauge is off";
            if (exe == "elitedangerous64") return "Elite: waiting";
            string none = "Not in " + game.Name;
            return string.IsNullOrEmpty(game.Name) || none.Length > 22 ? "Not in this game" : none;
        }

        // Whichever game is talking now, or null.
        public GameReadings Now()
        {
            lock (gate)
            {
                if (posted != null && DateTime.UtcNow - posted.At < TimeSpan.FromSeconds(15)) return posted;
                if (sent != null && DateTime.UtcNow - sent.At < TimeSpan.FromSeconds(3)) return sent;
                // Several tiles are drawn at once, and one look will do for all of them.
                if (DateTime.UtcNow - lookedAt < TimeSpan.FromMilliseconds(150)) return found;
                lookedAt = DateTime.UtcNow;
                try { found = Truck() ?? AssettoCorsa() ?? Elite(); }
                catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) Log.Write("game data: " + e.Message); found = null; }
                return found;
            }
        }

        // ---- Games that send things here ----

        void Listen()
        {
            lock (gate)
            {
                if (listening) return;
                listening = true;
            }
            var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var tcp = new TcpListener(IPAddress.Loopback, ListenOn);
            try
            {
                udp.ExclusiveAddressUse = tcp.ExclusiveAddressUse = true;
                udp.Bind(new IPEndPoint(IPAddress.Loopback, ListenOn));
                tcp.Start(4);
            }
            catch (SocketException e)
            {
                udp.Close();
                trouble = "Port " + ListenOn + " in use";
                Log.Write("game data: cannot listen, " + e.SocketErrorCode);
                return;
            }
            new Thread(() => Packets(udp)) { IsBackground = true, Name = "game packets" }.Start();
            new Thread(() => Posts(tcp)) { IsBackground = true, Name = "game posts" }.Start();
        }

        void Packets(Socket udp)
        {
            var b = new byte[2048];
            while (true)
                try
                {
                    int n = udp.Receive(b);
                    GameReadings g = Packet(b, n);
                    if (g != null) lock (gate) sent = g;
                }
                catch (SocketException) { Thread.Sleep(50); }
                catch (Exception e) { Log.Write("game packet: " + e.Message); Thread.Sleep(1000); }
        }

        static float F(byte[] b, int at) { return BitConverter.ToSingle(b, at); }

        // Told apart by length. Null for one that is not known, or that comes from a menu.
        public static GameReadings Packet(byte[] b, int length)
        {
            if (length == 92 || length == 96) return OutGauge(b);
            // Forza Horizon puts twelve more bytes in the middle than Motorsport does.
            if (length == 324 || length == 323) return Forza(b, 12);
            if (length == 311 || length == 331) return Forza(b, 0);
            return null;
        }

        static GameReadings Forza(byte[] b, int more)
        {
            if (BitConverter.ToInt32(b, 0) != 1) return null;
            var g = new GameReadings { Game = "Forza", Short = "Forza" };
            g.Speed(F(b, 244 + more));
            g.Rpm(F(b, 16), F(b, 8));
            g.Fuel(F(b, 276 + more));
            int gear = b[307 + more], place = b[302 + more], lap = BitConverter.ToUInt16(b, 300 + more);
            if (gear <= 10) g.Gear(gear == 0 ? -1 : gear); else g.Set("gear", "-");   // 11 is between gears
            g.Set("place", place > 0 ? place.ToString() : "--", place > 0 ? "Lap " + (lap + 1) : "Not racing");
            return g;
        }

        static GameReadings OutGauge(byte[] b)
        {
            bool beam = Encoding.ASCII.GetString(b, 4, 4) == "beam";
            var g = new GameReadings { Game = beam ? "BeamNG.drive" : "Live for Speed", Short = beam ? "BeamNG" : "LFS" };
            g.Speed(F(b, 12));
            // It does not say what the most is, but does say when to change gear.
            bool shift = (BitConverter.ToInt32(b, 44) & 1) != 0;
            g.Set("rpm", GameReadings.Whole(F(b, 16)), "rpm", -1, shift);
            g.Gear(b[10] - 1);
            g.Fuel(F(b, 28));
            return g;
        }

        // Counter-Strike's posts. This is all of the web server it needs.
        void Posts(TcpListener tcp)
        {
            while (true)
            {
                TcpClient c;
                try { c = tcp.AcceptTcpClient(); }
                catch (SocketException) { Thread.Sleep(500); continue; }
                ThreadPool.QueueUserWorkItem(delegate {
                    using (c)
                        try
                        {
                            c.ReceiveTimeout = c.SendTimeout = 5000;
                            NetworkStream s = c.GetStream();
                            string body = Body(s);
                            if (body == null) return;
                            GameReadings g = CounterStrike(body, Token());
                            byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                            s.Write(ok, 0, ok.Length);
                            if (g != null) lock (gate) posted = g;
                        }
                        catch (Exception e) { if (!(e is IOException)) Log.Write("game post: " + e.GetType().Name); }
                });
            }
        }

        static string Body(Stream s)
        {
            var head = new StringBuilder();
            while (!head.ToString().EndsWith("\r\n\r\n"))
            {
                int c = s.ReadByte();
                if (c < 0 || head.Length > 8192) return null;
                head.Append((char)c);
            }
            Match m = Regex.Match(head.ToString(), @"^Content-Length:\s*(\d{1,7})\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            if (!head.ToString().StartsWith("POST ") || !m.Success) return null;
            int length = int.Parse(m.Groups[1].Value);
            if (length > 1 << 20) return null;
            if (Regex.IsMatch(head.ToString(), @"^Expect:\s*100", RegexOptions.IgnoreCase | RegexOptions.Multiline)) { byte[] go = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"); s.Write(go, 0, go.Length); }
            var b = new byte[length];
            for (int got = 0; got < length; )
            {
                int n = s.Read(b, got, length - got);
                if (n <= 0) return null;
                got += n;
            }
            return Encoding.UTF8.GetString(b);
        }

        static int Int(object o, string name) { object v = Http.Get(o, name); return v == null ? 0 : (int)Http.Num(v); }

        static int[] own;   // kills, deaths and assists; while dead, the game reports whoever is being watched

        // Null for a post that is not from the copy of the game that was set up here.
        public static GameReadings CounterStrike(string json, string token)
        {
            object all;
            try { all = Http.Parse(json); } catch (Exception) { return null; }
            if (token == null || Http.Str(Http.Map(all, "auth"), "token") != token) return null;
            var g = new GameReadings { Game = "Counter-Strike 2", Short = "CS2" };
            object player = Http.Map(all, "player"), map = Http.Map(all, "map"), round = Http.Map(all, "round");
            if (map == null) { own = null; return g; }   // in the menus
            object state = Http.Map(player, "state"), stats = Http.Map(player, "match_stats");
            bool me = Http.Str(player, "steamid") == Http.Str(Http.Map(all, "provider"), "steamid");
            string watching = me ? "" : "Watching";
            if (state != null)
            {
                int health = Int(state, "health");
                g.Set("health", health.ToString(), watching, health, health > 0 && health <= 30);
                int armour = Int(state, "armor");
                object helmet = Http.Get(state, "helmet");
                g.Set("armour", armour.ToString(), helmet is bool && (bool)helmet ? "with helmet" : "no helmet", armour);
                g.Set("money", "$" + Int(state, "money").ToString(CultureInfo.InvariantCulture), watching);
            }
            Dictionary<string, object> weapons = Http.Map(player, "weapons");
            g.Set("ammo", "--");
            if (weapons != null)
                foreach (object w in weapons.Values)
                {
                    string now = Http.Str(w, "state");
                    if ((now != "active" && now != "reloading") || Http.Get(w, "ammo_clip") == null) continue;
                    int clip = Int(w, "ammo_clip"), most = Int(w, "ammo_clip_max");
                    g.Set("ammo", clip.ToString(), now == "reloading" ? "Reloading" : Int(w, "ammo_reserve") + " more", most > 0 ? clip * 100.0 / most : -1, most > 0 && clip * 5 <= most);
                }
            if (me && stats != null) own = new[] { Int(stats, "kills"), Int(stats, "deaths"), Int(stats, "assists") };
            g.Set("kd", own == null ? "--" : own[0] + "/" + own[1], own == null ? "" : own[2] + (own[2] == 1 ? " assist" : " assists"));
            string bomb = Http.Str(round, "bomb");
            g.Set("score", Int(Http.Map(map, "team_ct"), "score") + "-" + Int(Http.Map(map, "team_t"), "score"), bomb == "planted" ? "Bomb planted" : "CT - T", -1, bomb == "planted");
            return g;
        }

        // ---- Setting up Counter-Strike: a small file in its own folder, which is how Valve means it to be done ----

        const string ConfigName = "gamestate_integration_hobodeck.cfg";
        public static Func<string> CounterStrikeFolder = () => {
            SteamGame g = Steam.Read().Find(x => x.Id == "730");
            string folder = g == null || g.Folder == null ? null : Path.Combine(g.Folder, "game\\csgo\\cfg");
            return folder != null && Directory.Exists(folder) ? folder : null;
        };

        static string token;
        static DateTime tokenAt;

        // The word in that file which the game must send with everything, or null when it is not set up.
        public static string Token()
        {
            lock (ConfigName)
            {
                if (DateTime.UtcNow - tokenAt < TimeSpan.FromSeconds(30)) return token;
                tokenAt = DateTime.UtcNow;
                token = null;
                string folder = CounterStrikeFolder(), file = folder == null ? null : Path.Combine(folder, ConfigName);
                if (file != null && File.Exists(file))
                {
                    Match m = Regex.Match(File.ReadAllText(file), "\"token\"\\s+\"([0-9a-f]{32})\"");
                    if (m.Success) token = m.Groups[1].Value;
                }
                return token;
            }
        }

        public static void SetUpCounterStrike(bool on)
        {
            string folder = CounterStrikeFolder();
            if (folder == null) throw new Trouble("Counter-Strike 2 was not found");
            string file = Path.Combine(folder, ConfigName);
            if (on)
            {
                var random = new byte[16];
                using (var r = new RNGCryptoServiceProvider()) r.GetBytes(random);
                // Without a byte order mark, or the game does not load it.
                File.WriteAllText(file, "\"HoboDeck\"\r\n{\r\n \"uri\" \"http://127.0.0.1:" + Port + "\"\r\n \"timeout\" \"5.0\"\r\n \"buffer\" \"0.1\"\r\n \"throttle\" \"0.2\"\r\n \"heartbeat\" \"5.0\"\r\n" +
                    " \"auth\"\r\n {\r\n  \"token\" \"" + BitConverter.ToString(random).Replace("-", "").ToLowerInvariant() + "\"\r\n }\r\n \"data\"\r\n {\r\n" +
                    string.Concat(Array.ConvertAll(new[] { "provider", "map", "round", "player_id", "player_state", "player_weapons", "player_match_stats" }, d => "  \"" + d + "\" \"1\"\r\n")) + " }\r\n}\r\n", new UTF8Encoding(false));
            }
            else if (File.Exists(file)) File.Delete(file);
            lock (ConfigName) tokenAt = DateTime.MinValue;
        }

        // ---- Games with something to look at ----

        // A named block of memory that a game shares on purpose, or null while it is not there.
        static byte[] Shared(string name, int size)
        {
            try
            {
                using (MemoryMappedFile f = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read))
                using (MemoryMappedViewAccessor v = f.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    var b = new byte[size];
                    if (v.Capacity < size) return null;
                    v.ReadArray(0, b, 0, size);
                    return b;
                }
            }
            catch (FileNotFoundException) { return null; }
        }

        GameReadings Truck() { byte[] b = Shared("Local\\SCSTelemetry", 1640); return b == null ? null : Truck(b); }

        // Offsets from scs-telemetry-common.hpp, which have been the same since its version 10.
        public static GameReadings Truck(byte[] b)
        {
            int version = BitConverter.ToInt32(b, 40);
            if (b[0] == 0 || version < 10 || version > 19) return null;
            var g = new GameReadings { Game = BitConverter.ToInt32(b, 52) == 2 ? "American Truck" : "Euro Truck", Short = BitConverter.ToInt32(b, 52) == 2 ? "ATS" : "ETS2" };
            double speed = F(b, 948), limit = F(b, 1068), tank = F(b, 704), fuel = F(b, 1000);
            bool american = BitConverter.ToInt32(b, 52) == 2, fast = limit > 0 && speed > limit + 1.5;
            string most = limit > 0 ? "limit " + GameReadings.Whole(limit * 3.6) + " km/h" : "";
            g.Speed(speed, most, fast);
            if (limit > 0) g.Set("mph", GameReadings.Whole(Math.Abs(speed) * 2.236936), "limit " + GameReadings.Whole(limit * 2.236936) + " mph", -1, fast);
            g.Gear(BitConverter.ToInt32(b, 508));
            g.Rpm(F(b, 952), F(b, 740));
            if (tank > 0) g.Fuel(fuel / tank, GameReadings.Whole(fuel) + " L");
            double metres = F(b, 1060);
            TimeSpan time = TimeSpan.FromSeconds(Math.Max(0, Math.Min(1e6, F(b, 1064))));
            Action<string, bool> left = (what, miles) => g.Set(what, metres > 0 ? GameReadings.Whole(miles ? metres / 1609.344 : metres / 1000) + (miles ? " mi" : " km") : "--", metres > 0 ? Hours(time) : "No route");
            Action<string, bool> top = (what, miles) => g.Set(what, limit > 0 ? GameReadings.Whole(limit * (miles ? 2.236936 : 3.6)) : "--", limit > 0 ? (miles ? "mph" : "km/h") : "None", -1, fast);
            left("left", american);
            left("leftmi", true);
            top("limit", american);
            top("limitmph", true);
            int rest = BitConverter.ToInt32(b, 500);
            g.Set("rest", rest < 0 ? "Now" : Hours(TimeSpan.FromMinutes(rest)), "", -1, rest < 60);
            return g;
        }

        static string Hours(TimeSpan t) { return t.TotalHours >= 1 ? (int)t.TotalHours + "h " + t.Minutes + "m" : t.Minutes + "m"; }

        GameReadings AssettoCorsa()
        {
            byte[] physics = Shared("Local\\acpmf_physics", 32), status = physics == null ? null : Shared("Local\\acpmf_graphics", 8);
            return status == null || BitConverter.ToInt32(status, 4) != 2 ? null : AssettoCorsa(physics);   // 2: driving
        }

        public static GameReadings AssettoCorsa(byte[] b)
        {
            var g = new GameReadings { Game = "Assetto Corsa", Short = "Assetto Corsa" };
            g.Speed(F(b, 28) / 3.6);
            g.Set("rpm", BitConverter.ToInt32(b, 20).ToString(), "rpm");
            g.Gear(BitConverter.ToInt32(b, 16) - 1);
            g.Set("fuel", F(b, 12).ToString("0.0", CultureInfo.InvariantCulture), "litres");
            return g;
        }

        public static string EliteFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games\\Frontier Developments\\Elite Dangerous\\Status.json");
        DateTime eliteAt;
        bool eliteOn;

        GameReadings Elite()
        {
            if (!File.Exists(EliteFile)) return null;
            // The file stays behind when the game closes.
            if (DateTime.UtcNow - eliteAt > TimeSpan.FromSeconds(5))
            {
                eliteAt = DateTime.UtcNow;
                Process[] on = Process.GetProcessesByName("EliteDangerous64");
                eliteOn = on.Length > 0;
                foreach (Process p in on) p.Dispose();
            }
            if (!eliteOn) return null;
            using (var f = new FileStream(EliteFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(f)) return Elite(r.ReadToEnd());
        }

        public static GameReadings Elite(string json)
        {
            object all;
            try { all = Http.Parse(json); } catch (Exception) { return null; }   // half written
            object fuel = Http.Map(all, "Fuel"), cargo = Http.Get(all, "Cargo"), money = Http.Get(all, "Balance");
            var g = new GameReadings { Game = "Elite Dangerous", Short = "Elite" };
            if (fuel != null) g.Set("fuel", Http.Num(Http.Get(fuel, "FuelMain")).ToString("0.0", CultureInfo.InvariantCulture), "tonnes");
            if (cargo != null) g.Set("cargo", GameReadings.Whole(Http.Num(cargo)), "tonnes");
            if (money != null) g.Set("credits", Short(Http.Num(money)), "credits");
            return g;
        }

        static string Short(double n)
        {
            return n >= 1e9 ? (n / 1e9).ToString("0.00", CultureInfo.InvariantCulture) + " bn" : n >= 1e6 ? (n / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " m" : n.ToString("N0", CultureInfo.InvariantCulture);
        }
    }

    class GameDataSetup : SetupForm
    {
        public GameDataSetup(GameData data) : base("Game data", 372)
        {
            bool heard = false;
            Status = () => { data.Describe("speed"); GameReadings g = data.Now(); heard |= g != null; return g != null ? "hearing from " + g.Game : heard ? "gone quiet" : "nothing heard yet"; };
            Say("Counter-Strike 2: click the button below. It adds a small file that tells the game to send its figures to HoboDeck. Then restart the game.", 14, 36);
            Say("Euro and American Truck Simulator: these need a free plugin made by others. Download it, then put the 64-bit scs-telemetry.dll in the game's bin\\win_x64\\plugins folder. Make that folder if it is not there.", 60, 52);
            Link("Get the truck plugin", 114, GameData.PluginPage);
            Say("Forza: in the game's HUD and gameplay settings, turn on Data Out, with 127.0.0.1 as the address and " + GameData.Port + " as the port. In Motorsport, choose the Dash format.", 146, 36);
            Say("BeamNG.drive: under Options, Other, Protocols, turn on OutGauge, with 127.0.0.1 and " + GameData.Port + ". Live for Speed has the same in its cfg.txt.", 192, 36);
            Say("Assetto Corsa, Assetto Corsa Competizione and Elite Dangerous: nothing to do.", 238, 20);
            Label told = Say("", 268, 36, true);
            Action show = delegate { Go.Text = GameData.Token() == null ? "Add to CS2" : "Remove"; Go.Enabled = GameData.CounterStrikeFolder() != null; };
            show();
            if (!Go.Enabled) told.Text = "Counter-Strike 2 is not installed on this PC.";
            else if (GameData.Token() != null) told.Text = "Counter-Strike 2 is set up.";
            Go.Click += delegate {
                bool on = GameData.Token() == null;
                try { GameData.SetUpCounterStrike(on); told.Text = on ? "Added. Restart Counter-Strike 2 if it is open." : "Removed."; }
                catch (Exception e) { told.Text = "That did not work: " + e.Message; Log.Write("game data setup: " + e.Message); }
                show();
            };
        }
    }
}
