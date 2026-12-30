// Tiles that scripts fill in. Those on this PC run HoboDeck.exe --tile "Name" "Value" "Detail", which comes through the pipe in Push.cs.
// Other devices, such as Home Assistant, can send to a small web address instead. It is off until it is turned on, wants a key with
// everything, and only listens to private addresses. Whichever way they come, scripts can only show things: they cannot run anything.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace HoboDeck
{
    // What a script last said about a tile.
    class ScriptTile
    {
        public string Tile = "", Value = "", Detail = "";
        public string Page = "";            // the live page it is for, or nothing for a tile the user has put somewhere
        public int Bar = -1, Colour = -1;   // -1 for none, and for the tile's own
        public bool Lit, Clear;
        public int Seconds;                 // how long it is good for, or 0 for ever
        public long At;                     // when it came, in seconds since 1970
    }

    class Scripts
    {
        public const string Usage = "HoboDeck --tile \"Name\" [\"Value\"] [\"Detail\"] [--bar 0-100] [--colour blue|orange|green|red|purple|teal] [--lit] [--seconds 3600] [--page \"Page\"] [--clear]";
        public const int Port = 47802, Most = 100;
        const int Longest = 16384, Busiest = 16;

        public int ListenOn = Port;                             // another one for tests
        static IPAddress On = IPAddress.Any;                    // and only this PC's own address
        public Action Changed = delegate { };
        public Push.Shower Show;
        public static Func<DateTime> Now = () => DateTime.UtcNow;

        readonly Config config;
        readonly string file;
        readonly object gate = new object(), writing = new object();
        readonly Dictionary<string, ScriptTile> tiles = new Dictionary<string, ScriptTile>(StringComparer.OrdinalIgnoreCase);
        System.Threading.Timer save;
        TcpListener listener;
        string trouble;
        int busy;

        public Scripts(Config config) : this(config, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hobodeck.json-scripts")) { }

        public Scripts(Config config, string file)
        {
            this.config = config;
            this.file = file;
            try
            {
                if (File.Exists(file)) foreach (ScriptTile t in new JavaScriptSerializer().Deserialize<List<ScriptTile>>(File.ReadAllText(file)) ?? new List<ScriptTile>())
                    if (t != null && Tidy(t) == null) tiles[KeyOf(t)] = t;
            }
            catch (Exception e) { Log.Write("script tiles: " + e.Message); }
        }

        static long Seconds { get { return (long)(Now() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; } }

        // ---- What they show ----

        // Nothing in it is trusted. Returns what is wrong with it, or null.
        static string Tidy(ScriptTile t)
        {
            t.Tile = (t.Tile ?? "").Trim();
            t.Page = (t.Page ?? "").Trim();
            if (t.Tile == "" && !(t.Clear && t.Page != "")) return "It needs the tile's name";
            if (t.Tile.Length > 60 || t.Page.Length > 60) return "That name is too long";
            t.Value = Cut(t.Value);
            t.Detail = Cut(t.Detail);
            t.Bar = t.Bar < 0 ? -1 : Math.Min(100, t.Bar);
            if (t.Colour < 0 || t.Colour > 5) t.Colour = -1;
            t.Seconds = Math.Max(0, t.Seconds);
            return null;
        }

        static string Cut(string s) { s = s ?? ""; return s.Length > 100 ? s.Substring(0, 100) : s; }

        // The same name can be on different pages.
        static string KeyOf(ScriptTile t) { return t.Page == "" ? t.Tile : t.Page + "\n" + t.Tile; }

        // Takes the place of what that tile said before. Returns what is wrong with it, or null.
        public string Set(ScriptTile t)
        {
            string problem = Tidy(t);
            if (problem != null) return problem;
            lock (gate)
            {
                if (t.Clear && t.Tile == "") foreach (ScriptTile x in tiles.Values.Where(x => x.Page.Equals(t.Page, StringComparison.OrdinalIgnoreCase)).ToList()) tiles.Remove(KeyOf(x));
                else if (t.Clear) tiles.Remove(KeyOf(t));
                else
                {
                    if (!tiles.ContainsKey(KeyOf(t)) && tiles.Count >= Most) tiles.Remove(KeyOf(tiles.Values.OrderBy(x => x.At).First()));
                    t.At = Seconds;
                    tiles[KeyOf(t)] = t;
                }
                if (save == null) save = new System.Threading.Timer(delegate { Save(); }, null, 5000, Timeout.Infinite);   // some are sent every second
            }
            Changed();
            return null;
        }

        // Keeps them for the next start, as a nightly script will not say it again until tonight.
        public void Save()
        {
            lock (writing)
            {
                string json;
                lock (gate)
                {
                    if (save == null) return;
                    save.Dispose();
                    save = null;
                    json = new JavaScriptSerializer().Serialize(tiles.Values.ToList());
                }
                try { File.WriteAllText(file, json); }
                catch (Exception e) { Log.Write("script tiles: " + e.Message); }
            }
        }

        public TileView Describe(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return new TileView { Detail = "Give it a name" };
            lock (gate)
            {
                ScriptTile t;
                if (!tiles.TryGetValue(name.Trim(), out t)) return new TileView { Value = "--", Detail = "Nothing sent yet" };
                if (t.Seconds > 0 && Seconds - t.At > t.Seconds) return new TileView { Value = "--", Detail = "No news lately" };
                return new TileView { Value = t.Value, Detail = t.Detail, Bar = t.Bar, Lit = t.Lit, Colour = t.Colour };
            }
        }

        // Those sent for a live page, by name. One that has had no news for as long as it said leaves.
        public List<LiveItem> Items(string page, out string why)
        {
            why = "Nothing sent yet";
            lock (gate)
                return tiles.Values.Where(t => t.Page != "" && t.Page.Equals(page.Trim(), StringComparison.OrdinalIgnoreCase) && !(t.Seconds > 0 && Seconds - t.At > t.Seconds)).OrderBy(t => t.Tile, StringComparer.OrdinalIgnoreCase)
                    .Select(t => new LiveItem { Key = t.Tile.ToLowerInvariant(), Label = t.Tile, Value = t.Value, Detail = t.Detail, Bar = t.Bar, Lit = t.Lit, Colour = t.Colour }).ToList();
        }

        // The names scripts have used, the latest first.
        public List<string> Heard() { lock (gate) return tiles.Values.Where(t => t.Page == "").OrderByDescending(t => t.At).Select(t => t.Tile).ToList(); }

        // ---- From this PC ----

        // What the words after --tile ask for, or null with the reason.
        public static ScriptTile Parse(string[] args, out string problem)
        {
            var t = new ScriptTile();
            var words = new List<string>();
            problem = null;
            for (int i = Array.IndexOf(args, "--tile") + 1; i < args.Length; i++)
            {
                string a = args[i], value = i + 1 < args.Length ? args[i + 1] : null;
                if (!a.StartsWith("--") || a == "--") { words.Add(a); continue; }
                if (a == "--lit") { t.Lit = true; continue; }
                if (a == "--clear") { t.Clear = true; continue; }
                if (a != "--colour" && a != "--color" && a != "--bar" && a != "--seconds" && a != "--page") { problem = "There is no option " + a; return null; }
                if (value == null) { problem = a + " needs a value after it"; return null; }
                i++;
                if (a == "--bar") { if (!Percent(value, out t.Bar)) { problem = "--bar needs a number from 0 to 100"; return null; } }
                else if (a == "--page") t.Page = value;
                else if (a == "--seconds") { if (!int.TryParse(value, out t.Seconds) || t.Seconds < 0) { problem = "--seconds needs a whole number"; return null; } }
                else if ((t.Colour = ColourOf(value)) < 0) { problem = Colours; return null; }
            }
            if (words.Count > 3) problem = "Put quotes round the name, the value and the detail";
            else if ((words.Count == 0 || words[0].Trim() == "") && !(t.Clear && t.Page.Trim() != "")) problem = "It needs the tile's name";
            if (problem != null) return null;
            if (words.Count > 0) t.Tile = words[0];
            if (words.Count > 1) t.Value = words[1];
            if (words.Count > 2) t.Detail = words[2];
            return t;
        }

        static string Colours { get { return "The colours are " + string.Join(", ", TileKinds.ColourNames).ToLowerInvariant(); } }
        static int ColourOf(string s) { return Array.FindIndex(TileKinds.ColourNames, n => n.Equals((s ?? "").Trim(), StringComparison.OrdinalIgnoreCase)); }

        static bool Percent(string s, out int bar)
        {
            double d;
            bool ok = double.TryParse(s.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out d) && !double.IsNaN(d) && !double.IsInfinity(d);
            bar = !ok ? -1 : (int)Math.Round(Math.Max(0, Math.Min(100, d)));
            return ok;
        }

        // ---- From other devices ----

        public string Status
        {
            get { return !config.ScriptsOn ? "ready for scripts on this PC" : trouble ?? "open to your network"; }
        }

        public static string NewKey()
        {
            var b = new byte[16];
            using (var r = new RNGCryptoServiceProvider()) r.GetBytes(b);
            return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        }

        // Makes it as the settings say.
        public void Listen()
        {
            lock (gate)
            {
                if (config.ScriptsOn == (listener != null)) return;
                if (!config.ScriptsOn) { listener.Stop(); listener = null; return; }
                var l = new TcpListener(On, ListenOn) { ExclusiveAddressUse = true };
                try { l.Start(Busiest); }
                catch (SocketException e) { trouble = "port " + ListenOn + " is in use"; Log.Write("scripts: cannot listen, " + e.SocketErrorCode); return; }
                trouble = null;
                listener = l;
                new Thread(() => Accept(l)) { IsBackground = true, Name = "scripts" }.Start();
            }
        }

        void Accept(TcpListener l)
        {
            while (true)
            {
                TcpClient c;
                try { c = l.AcceptTcpClient(); }
                catch (Exception) { lock (gate) if (listener != l) return; Thread.Sleep(500); continue; }
                if (!Near(((IPEndPoint)c.Client.RemoteEndPoint).Address) || Interlocked.Increment(ref busy) > Busiest)
                {
                    if (Near(((IPEndPoint)c.Client.RemoteEndPoint).Address)) Interlocked.Decrement(ref busy);
                    c.Close();
                    continue;
                }
                ThreadPool.QueueUserWorkItem(delegate {
                    // One that dawdles is cut off.
                    using (new System.Threading.Timer(delegate { c.Close(); }, null, 10000, Timeout.Infinite))
                    using (c)
                        try { Serve(c.GetStream()); Finish(c); }
                        catch (Exception e) { if (!(e is IOException) && !(e is ObjectDisposedException) && !(e is InvalidOperationException)) Log.Write("scripts: " + e.GetType().Name); }
                        finally { Interlocked.Decrement(ref busy); }
                });
            }
        }

        // This PC, a home network, or a private one such as Tailscale: never the internet, even if a router lets it in.
        public static bool Near(IPAddress a)
        {
            byte[] b = a.GetAddressBytes();
            return b.Length == 4 && (b[0] == 127 || b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] < 128));
        }

        void Serve(NetworkStream s)
        {
            var head = new StringBuilder();
            while (!head.ToString().EndsWith("\r\n\r\n"))
            {
                int c = s.ReadByte();
                if (c < 0 || head.Length > 8192) return;
                head.Append((char)c);
            }
            string h = head.ToString();
            string[] first = h.Substring(0, h.IndexOf('\r')).Split(' ');
            string path = first.Length > 1 ? first[1].TrimEnd('/') : "";
            // The key comes first: without it, nothing else is read or said.
            string sent = Header(h, "Authorization") ?? "", key = config.ScriptsKey ?? "";
            if (key == "" || !Same(sent, "Bearer " + key)) { Answer(s, "401 Unauthorized", "The key is missing or wrong"); return; }
            if (path != "/tile" && path != "/alert") { Answer(s, "404 Not Found", "Send to /tile or /alert"); return; }
            if (first[0] != "POST") { Answer(s, "405 Method Not Allowed", "Use POST"); return; }
            int length;
            if (!int.TryParse(Header(h, "Content-Length") ?? "", NumberStyles.None, CultureInfo.InvariantCulture, out length)) { Answer(s, "411 Length Required", "It needs a Content-Length"); return; }
            if (length > Longest) { Answer(s, "413 Payload Too Large", "That is too long"); return; }
            if ((Header(h, "Expect") ?? "").StartsWith("100")) { byte[] go = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"); s.Write(go, 0, go.Length); }
            var b = new byte[length];
            for (int got = 0; got < length; )
            {
                int n = s.Read(b, got, length - got);
                if (n <= 0) return;
                got += n;
            }
            string problem = Take(path, Encoding.UTF8.GetString(b));
            Answer(s, problem == null ? "200 OK" : problem.StartsWith("!") ? "503 Service Unavailable" : "400 Bad Request", problem == null ? null : problem.TrimStart('!'));
        }

        // Closing with something still unread would throw away the answer too, such as that the key is wrong.
        static void Finish(TcpClient c)
        {
            c.Client.Shutdown(SocketShutdown.Send);
            c.ReceiveTimeout = 2000;
            var rest = new byte[4096];
            for (int left = 1 << 18; left > 0; )
            {
                int n = c.GetStream().Read(rest, 0, rest.Length);
                if (n <= 0) return;
                left -= n;
            }
        }

        static string Header(string head, string name)
        {
            Match m = Regex.Match(head, "^" + name + @":[ \t]*([^\r\n]*?)[ \t]*\r$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            return m.Success ? m.Groups[1].Value : null;
        }

        static bool Same(string a, string b)
        {
            int different = a.Length ^ b.Length;
            for (int i = 0; i < a.Length && i < b.Length; i++) different |= a[i] ^ b[i];
            return different == 0;
        }

        static void Answer(Stream s, string code, string problem)
        {
            string body = new JavaScriptSerializer().Serialize(problem == null ? (object)new { ok = true } : new { error = problem });
            byte[] b = Encoding.UTF8.GetBytes("HTTP/1.1 " + code + "\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body);
            s.Write(b, 0, b.Length);
        }

        // Does what a request asks. Returns what is wrong with it, after a ! when it is the deck's doing, or null.
        public string Take(string path, string json)
        {
            Dictionary<string, object> o = null;
            try { o = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>; }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            if (o == null) return "That is not JSON";
            o = new Dictionary<string, object>(o.GroupBy(p => p.Key.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Value));
            string colour = Word(o, "colour") != "" ? Word(o, "colour") : Word(o, "color");
            if (colour != "" && ColourOf(colour) < 0) return Colours;
            string much = Word(o, "seconds");
            double d = 0;
            if (much != "" && (!double.TryParse(much, NumberStyles.Float, CultureInfo.InvariantCulture, out d) || !(d >= 0 && d < int.MaxValue))) return "seconds needs a whole number";
            if (path == "/tile")
            {
                var t = new ScriptTile { Tile = Word(o, "name"), Page = Word(o, "page"), Value = Word(o, "value"), Detail = Word(o, "detail"), Colour = ColourOf(colour), Lit = Yes(o, "lit", false), Clear = Yes(o, "clear", false), Seconds = (int)d };
                string bar = Word(o, "bar");
                if (bar != "" && !Percent(bar, out t.Bar)) return "bar needs a number from 0 to 100";
                if (bar.StartsWith("-")) t.Bar = -1;   // for none
                return Set(t);
            }
            var p2 = new PushedAlert { Title = Word(o, "title"), Text = Word(o, "text"), Colour = colour == "" ? 3 : ColourOf(colour), Seconds = much == "" ? 300 : Math.Max(3, Math.Min(86400, (int)d)), Sound = Yes(o, "sound", false), Flash = Yes(o, "flash", true) };
            object list;
            if (o.TryGetValue("buttons", out list) && list is IEnumerable && !(list is string)) foreach (object x in (IEnumerable)list) if (x is string) p2.Buttons.Add((string)x);
            if (string.IsNullOrWhiteSpace(p2.Title)) return "It needs a title";
            string problem = "HoboDeck is starting";
            return Show != null && Show(p2, out problem) != null ? null : "!" + problem;
        }

        // Home Assistant's templates send figures and yes or no as text, so either will do.
        static string Word(Dictionary<string, object> o, string name)
        {
            object v;
            if (!o.TryGetValue(name, out v) || v == null || v is IDictionary || v is object[]) return "";
            return v is bool ? ((bool)v ? "true" : "false") : Convert.ToString(v, CultureInfo.InvariantCulture).Trim();
        }

        static bool Yes(Dictionary<string, object> o, string name, bool usual)
        {
            string w = Word(o, name).ToLowerInvariant();
            return w == "" ? usual : w == "true" || w == "on" || w == "yes" || w == "1";
        }

        // ---- For the setup window ----

        // This PC's address on the network it reaches the internet through.
        public static string Address()
        {
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up) continue;
                    IPInterfaceProperties p = n.GetIPProperties();
                    if (!p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
                    foreach (UnicastIPAddressInformation u in p.UnicastAddresses) if (u.Address.AddressFamily == AddressFamily.InterNetwork) return u.Address.ToString();
                }
            }
            catch (NetworkInformationException) { }
            return "127.0.0.1";
        }

        public static string ForHomeAssistant(string where, string key)
        {
            Func<string, string, string> one = (name, fields) =>
                "  hobodeck_" + name + ":\n    url: \"" + where + "/" + name + "\"\n    method: post\n    content_type: \"application/json\"\n    headers:\n      authorization: \"Bearer " + key + "\"\n    payload: >-\n      {{ {" + fields + "} | to_json }}\n";
            Func<string, string> maybe = f => "'" + f + "': " + f + " | default('')";
            return "rest_command:\n" + one("tile", "'name': name, " + string.Join(", ", new[] { "value", "detail", "bar", "colour", "lit", "seconds", "clear" }.Select(maybe)))
                                     + one("alert", "'title': title, " + string.Join(", ", new[] { "text", "colour", "seconds", "sound", "flash", "buttons" }.Select(maybe)));
        }
    }

    class ScriptsSetup : SetupForm
    {
        public ScriptsSetup(Config config, Scripts scripts) : base("Scripts", 388)
        {
            Status = () => scripts.Status;
            Go.Visible = false;
            AcceptButton = null;
            Say("Scripts on this PC need nothing set up: they run HoboDeck with --tile or --alert. Turn this on for other devices, such as Home Assistant.", 14, 36);
            var on = new CheckBox { Text = "Let devices on my network fill in tiles and show alerts", Bounds = new Rectangle(16, 56, 464, 24), Checked = config.ScriptsOn };
            Controls.Add(on);
            TextBox where = Ask("Address", 92, "", false), key = Ask("Key", 124, "", false);
            where.ReadOnly = key.ReadOnly = true;
            var copy = new Button { Text = "Copy the key", Bounds = new Rectangle(120, 156, 110, 28) };
            var fresh = new Button { Text = "New key...", Bounds = new Rectangle(238, 156, 100, 28) };
            var home = new Button { Text = "Copy for Home Assistant", Bounds = new Rectangle(120, 192, 218, 28) };
            Controls.AddRange(new Control[] { copy, fresh, home });
            Label note = Say("", 228, 34, true);
            Say("They need the key, and can only show things: they cannot run programs, press keys or read anything. The key is not hidden from others on your network, so only use this on one you trust. Windows may ask whether to let HoboDeck through its firewall: allow private networks only.", 264, 64, true);
            Action follow = () => {
                bool yes = config.ScriptsOn;
                where.Text = yes ? "http://" + Scripts.Address() + ":" + scripts.ListenOn : "";
                key.Text = yes ? config.ScriptsKey ?? "" : "";
                copy.Enabled = fresh.Enabled = home.Enabled = yes;
            };
            on.CheckedChanged += delegate {
                config.Change(c => { c.ScriptsOn = on.Checked; if (on.Checked && string.IsNullOrEmpty(c.ScriptsKey)) c.ScriptsKeyEnc = Config.Encrypt(Scripts.NewKey()); });
                scripts.Listen();
                note.Text = "";
                follow();
            };
            Action<string, string> put = (text, said) => { try { Clipboard.SetText(text); note.Text = said; } catch (System.Runtime.InteropServices.ExternalException) { note.Text = "The clipboard is busy. Try again."; } };
            copy.Click += delegate { put(key.Text, "Copied."); };
            home.Click += delegate { put(Scripts.ForHomeAssistant(where.Text, key.Text), "Copied. Paste it into Home Assistant's configuration.yaml and restart it. The Help tab has an example of using it."); };
            fresh.Click += delegate {
                if (MessageBox.Show(this, "Make a new key?\n\nEverything using the old one stops working until it has the new one.", "HoboDeck", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                config.Change(c => c.ScriptsKeyEnc = Config.Encrypt(Scripts.NewKey()));
                note.Text = "Done.";
                follow();
            };
            follow();
            Theme.Apply(this, "Scripts", "Let your own scripts fill in tiles");
        }
    }
}
