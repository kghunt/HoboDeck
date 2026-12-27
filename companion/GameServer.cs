// The game server tile: how many people are on a server and which map it is running, and a tap to join it.
// It asks the server itself, as Steam's own server list does. Most games on Steam with servers of their own answer.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace HoboDeck
{
    class ServerInfo
    {
        public string Name = "", Map = "", Folder = "", Game = "", Id = "";   // Id is the game's number on Steam, if it said
        public int Players, Max;
    }

    class KnownServer
    {
        public string Name, Address;
        public long Played;
        public bool Favourite;
        public ServerInfo Said;       // null until it has answered
        public string Game = "";
    }

    // A tile's setting is address|name.
    class GameServers
    {
        const int DefaultPort = 27015;
        public const int AskFor = 8;   // seconds to tap again in

        public static string AddressIn(string arg) { return (arg ?? "").Split('|')[0].Trim(); }
        static string NameIn(string arg) { int at = (arg ?? "").IndexOf('|'); return at < 0 ? "" : arg.Substring(at + 1); }
        public static string DefaultLabel(string arg) { string n = NameIn(arg); return n != "" ? n : AddressIn(arg) != "" ? AddressIn(arg) : "Game server"; }

        // The setting after typing an address: a name from the list belongs only to its own.
        public static string Typed(string address, string was)
        {
            address = address.Replace("|", "").Trim();
            return address == AddressIn(was) ? was : address;
        }

        // Host and port, or false. Addresses go into links, so nothing but these characters.
        public static bool Split(string address, out string host, out int port)
        {
            host = null;
            port = DefaultPort;
            Match m = Regex.Match((address ?? "").Trim(), @"\A([A-Za-z0-9][A-Za-z0-9.\-]{0,250})(?::(\d{1,5}))?\z");
            if (!m.Success) return false;
            host = m.Groups[1].Value;
            if (m.Groups[2].Success) port = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            return port > 0 && port < 65536;
        }

        // ---- The servers Steam remembers: favourites, and those played on, newest first ----

        public static List<KnownServer> Known()
        {
            var all = new List<KnownServer>();
            string users = Steam.Root == null ? null : Path.Combine(Steam.Root, "userdata");
            if (users == null || !Directory.Exists(users)) return all;
            FileInfo newest = null;   // the account used last
            foreach (string user in Directory.GetDirectories(users))
            {
                var f = new FileInfo(Path.Combine(user, "7\\remote\\serverbrowser_hist.vdf"));
                if (f.Exists && (newest == null || f.LastWriteTimeUtc > newest.LastWriteTimeUtc)) newest = f;
            }
            return newest == null ? all : Read(File.ReadAllText(newest.FullName, Encoding.UTF8));
        }

        public static List<KnownServer> Read(string text)
        {
            var all = new List<KnownServer>();
            int history = text.IndexOf("\"history\"", StringComparison.OrdinalIgnoreCase);
            foreach (Match m in Regex.Matches(text, "\\{([^{}]*)\\}"))
            {
                string address = Field(m.Value, "address"), host;
                int port;
                if (!Split(address, out host, out port)) continue;
                long played;
                long.TryParse(Field(m.Value, "LastPlayed"), out played);
                KnownServer had = all.Find(s => s.Address == address);
                if (had == null) all.Add(had = new KnownServer { Address = address, Name = Clean(Field(m.Value, "name")) });
                had.Played = Math.Max(had.Played, played);
                had.Favourite |= history < 0 || m.Index < history;
            }
            all.Sort((a, b) => b.Played != a.Played ? b.Played.CompareTo(a.Played) : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            return all;
        }

        static string Field(string block, string name)
        {
            Match m = Regex.Match(block, "\"" + name + "\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.IgnoreCase);
            return m.Success ? Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1") : "";
        }

        // Server names are full of decoration. | also separates the parts of a setting.
        public static string Clean(string name)
        {
            name = Regex.Replace(Regex.Replace(name ?? "", "[|\uFE31\u2502\u2503]", " "), @"[\p{C}\p{So}]", m => m.Value[0] >= '\u2460' && m.Value[0] <= '\u24FF' ? m.Value : " ");
            name = name.Normalize(NormalizationForm.FormKC).Replace('|', ' ');   // a 6 in a circle becomes a plain 6
            return Regex.Replace(name, @"\s+", " ").Trim();
        }

        // ---- Asking a server ----

        static readonly byte[] Question = Encoding.ASCII.GetBytes("\xFF\xFF\xFF\xFFTSource Engine Query\0");

        public static ServerInfo Ask(string address, int timeout = 2500)
        {
            string host;
            int port;
            if (!Split(address, out host, out port)) throw new Trouble("Check address");
            IPAddress ip;
            if (!IPAddress.TryParse(host, out ip))
            {
                try { ip = Array.Find(Dns.GetHostAddresses(host), a => a.AddressFamily == AddressFamily.InterNetwork); }
                catch (SocketException) { ip = null; }
                if (ip == null) throw new Trouble("Not found");
            }
            byte[] ask = (byte[])Question.Clone();
            for (int i = 0; i < 4; i++) ask[i] = 0xFF;
            using (var udp = new UdpClient(AddressFamily.InterNetwork))
            {
                udp.Client.ReceiveTimeout = timeout;
                udp.Connect(ip, port);   // so that nobody else's answer is taken
                byte[] send = ask;
                for (int tries = 0; tries < 4; tries++)
                {
                    byte[] got;
                    try
                    {
                        udp.Send(send, send.Length);
                        IPEndPoint from = null;
                        got = udp.Receive(ref from);
                    }
                    catch (SocketException) { if (tries < 1) continue; throw new Trouble("No answer"); }
                    if (got.Length >= 9 && got[4] == 0x41)
                    {
                        // It wants its number sent back first, to be sure of who is asking.
                        send = new byte[ask.Length + 4];
                        ask.CopyTo(send, 0);
                        Array.Copy(got, 5, send, ask.Length, 4);
                        continue;
                    }
                    ServerInfo info = Parse(got);
                    if (info != null) return info;
                }
            }
            throw new Trouble("No answer");
        }

        public static ServerInfo Parse(byte[] b)
        {
            if (b == null || b.Length < 12 || b[0] != 0xFF || b[4] != 0x49) return null;
            int at = 6;
            var s = new ServerInfo { Name = Text(b, ref at), Map = Text(b, ref at), Folder = Text(b, ref at), Game = Text(b, ref at) };
            if (at + 3 >= b.Length) return null;
            long id = BitConverter.ToUInt16(b, at);
            s.Players = b[at + 2];
            s.Max = b[at + 3];
            at += 9;   // and bots, two kinds of system, a password, and cheat protection
            Text(b, ref at);
            int more = at < b.Length ? b[at++] : 0;
            if ((more & 0x80) != 0) at += 2;
            if ((more & 0x10) != 0) at += 8;
            if ((more & 0x40) != 0) { at += 2; Text(b, ref at); }
            if ((more & 0x20) != 0) Text(b, ref at);
            if ((more & 1) != 0 && at + 8 <= b.Length) id = BitConverter.ToInt64(b, at) & 0xFFFFFF;   // newer games' numbers do not fit in the first place
            s.Id = id > 0 ? id.ToString(CultureInfo.InvariantCulture) : "";
            return s;
        }

        static string Text(byte[] b, ref int at)
        {
            if (at >= b.Length) return "";
            int end = Array.IndexOf(b, (byte)0, at);
            if (end < 0) end = b.Length;
            string s = Encoding.UTF8.GetString(b, at, end - at);
            at = end + 1;
            return s;
        }

        // "chernarusplus" and "Kursk_N" are for the game, not for people. Empty when there is nothing sensible to say.
        public static string MapName(ServerInfo s)
        {
            string map = s.Map ?? "";
            switch (map.ToLowerInvariant()) { case "chernarusplus": return "Chernarus"; case "enoch": return "Livonia"; }
            if (map.StartsWith("DEV_", StringComparison.OrdinalIgnoreCase)) return "";
            string when = "";
            if (s.Folder == "hlldir" && map.EndsWith("_N")) { map = map.Substring(0, map.Length - 2); when = " (night)"; }
            map = Regex.Replace(map.Substring(map.LastIndexOf('/') + 1), "([a-z])([A-Z])", "$1 $2").Replace('_', ' ').Trim();
            return map.Length < 3 ? "" : char.ToUpper(map[0]) + map.Substring(1) + when;
        }

        // ---- The list to pick from. Steam keeps only addresses, so each server is asked what it is ----

        static readonly object looking = new object();
        static List<KnownServer> seen;
        static DateTime seenAt;
        static bool busy;
        public static Func<List<KnownServer>> Remembered = Known;

        // The servers that answered, by game, or null while they are still being asked. changed is called when there is a new list.
        public static List<KnownServer> Seen(Action changed)
        {
            lock (looking)
            {
                if (!busy && DateTime.UtcNow - seenAt > TimeSpan.FromSeconds(60))
                {
                    busy = true;
                    new Thread(() => {
                        List<KnownServer> got = new List<KnownServer>();
                        try { got = AskAll(Remembered()); }
                        catch (Exception e) { Log.Write("servers: " + e.Message); }
                        lock (looking) { seen = got; seenAt = DateTime.UtcNow; busy = false; }
                        changed();
                    }) { IsBackground = true, Name = "servers" }.Start();
                }
                return seen;
            }
        }

        static List<KnownServer> AskAll(List<KnownServer> all)
        {
            if (all.Count > 100) all.RemoveRange(100, all.Count - 100);
            var threads = all.ConvertAll(s => {
                var t = new Thread(() => { try { s.Said = Ask(s.Address, 1500); } catch (Exception) { } }, 256 << 10) { IsBackground = true };   // no answer: it is off or has moved
                t.Start();
                return t;
            });
            threads.ForEach(t => t.Join());
            List<SteamGame> games = Steam.Read();
            all.RemoveAll(s => s.Said == null);
            foreach (KnownServer s in all)
            {
                SteamGame g = games.Find(x => x.Id == s.Said.Id);
                s.Game = g != null ? g.Name : GameName(s.Said);
                string name = Clean(s.Said.Name);
                if (name != "") s.Name = name;
            }
            // The game played last comes first, and so do its servers.
            var last = new Dictionary<string, long>();
            foreach (KnownServer s in all) { long was; last.TryGetValue(s.Game, out was); last[s.Game] = Math.Max(was, s.Played); }
            all.Sort((a, b) => last[a.Game] != last[b.Game] ? last[b.Game].CompareTo(last[a.Game]) : a.Game != b.Game ? string.CompareOrdinal(a.Game, b.Game)
                             : a.Played != b.Played ? b.Played.CompareTo(a.Played) : string.CompareOrdinal(a.Name, b.Name));
            return all;
        }

        // For games that are not installed. Some put a message where their name should be.
        static string GameName(ServerInfo s)
        {
            switch (s.Folder.ToLowerInvariant())
            {
                case "dayz": return "DayZ";
                case "hlldir": return "Hell Let Loose";
                case "csgo": return "Counter-Strike 2";
                case "rust": return "Rust";
                case "arma3": return "Arma 3";
                case "garrysmod": return "Garry's Mod";
                case "tf": return "Team Fortress 2";
            }
            string game = Clean(s.Game);
            return game != "" && game.Length <= 30 ? game : Clean(s.Folder);
        }

        public static string Line(KnownServer s)
        {
            return (s.Favourite ? "\u2605 " : "") + (s.Game == "" ? "" : s.Game + ": ") + s.Name + " (" + s.Said.Players + "/" + s.Said.Max + ")";
        }

        public static string Setting(KnownServer s) { return s.Address + "|" + s.Name; }

        // Has the tile only an address to go by?
        public static bool Nameless(string arg) { string n = NameIn(arg); return n == "" || n == AddressIn(arg); }

        // ---- Tiles ----

        readonly Dictionary<string, Latest<ServerInfo>> asked = new Dictionary<string, Latest<ServerInfo>>();

        public TileView Describe(string arg, bool ownLabel = false)
        {
            string address = AddressIn(arg), why;
            if (address == "") return new TileView { Value = "--", Detail = "Choose a server" };
            Latest<ServerInfo> latest;
            lock (asked) if (!asked.TryGetValue(address, out latest)) asked[address] = latest = new Latest<ServerInfo>(() => Ask(address), 15, 60);
            ServerInfo s = latest.Get(out why);
            return s == null ? new TileView { Value = "--", Detail = why ?? "" } : Named(Show(s), ownLabel && Nameless(arg) ? Clean(s.Name) : "");
        }

        static TileView Named(TileView v, string name) { if (name != "") v.Label = name; return v; }

        // Lit when it is worth joining: there are people on it, and room for one more.
        public static TileView Show(ServerInfo s)
        {
            string map = MapName(s);
            int free = s.Max - s.Players;
            return new TileView { Value = s.Players + "/" + s.Max, Bar = s.Max > 0 ? Math.Min(100, s.Players * 100 / s.Max) : 0, Lit = s.Players > 0 && free > 0,
                                  Detail = map != "" ? map : free > 0 ? free + " free" : "Full" };
        }

        string askedBy;
        DateTime askedUntil;

        // Joining takes you out of whatever you are playing, so a tap during a game needs a second one.
        public bool Asks(string tile) { return Steam.Running() != null && (askedBy != tile || DateTime.UtcNow > askedUntil); }

        public string Tap(string tile, string arg)
        {
            string host;
            int port;
            if (AddressIn(arg) == "") return "Choose a server";
            if (!Split(AddressIn(arg), out host, out port)) return "Check address";
            if (Steam.Root == null) return "Steam not found";
            if (Asks(tile)) { askedBy = tile; askedUntil = DateTime.UtcNow.AddSeconds(AskFor); return "Tap again to join"; }
            askedBy = null;
            Steam.Launch("steam://connect/" + host + ":" + port);
            return "Joining";
        }
    }
}
