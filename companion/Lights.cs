// Tiles for Philips Hue, Elgato Key Light, WLED and Govee lights, all spoken to directly over the home network.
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
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace HoboDeck
{
    // A bridge or a light that has an address of its own. Saved in the settings; Hue's key is encrypted.
    class LightBox
    {
        public string Kind = "", Id = "", Name = "", Address = "";
        public string KeyEnc, Cert;    // Hue only: the key it gave us, and which certificate it had then

        public LightBox Copy() { return (LightBox)MemberwiseClone(); }
        public string Maker { get { return Kind == "hue" ? "Hue" : Kind == "elgato" ? "Elgato" : Kind == "wled" ? "WLED" : "Govee"; } }
    }

    class Lamp
    {
        public string Id, Name;
        public bool On;
        public int Bright = -1;        // percent
    }

    class Lights
    {
        public static readonly string[] Actions = { "", "level", "up", "down", "100", "75", "50", "25", "10" };
        public static readonly string[] ActionNames = { "On / off", "Brightness control", "Brighter", "Dimmer", "Brightness 100%", "Brightness 75%", "Brightness 50%", "Brightness 25%", "Brightness 10%" };

        class Lamps { public List<Lamp> All = new List<Lamp>(); }

        readonly Config config;
        readonly Dictionary<string, Latest<Lamps>> latest = new Dictionary<string, Latest<Lamps>>();
        DateTime searched = DateTime.MinValue;

        public Lights(Config config) { this.config = config; }

        // The list is replaced, never changed in place.
        public List<LightBox> Boxes { get { return config.LightBoxes; } }

        public string Status { get { int n = Boxes.Count; return n == 0 ? "not set up (optional)" : n == 1 ? Boxes[0].Name : n + " set up"; } }

        // ---- A tile's setting: <box>/<lamp>|<action>|<name> ----

        static string Part(string arg, int i) { string[] p = (arg ?? "").Split(new[] { '|' }, 3); return i < p.Length ? p[i] : ""; }
        public static string LampIn(string arg) { return Part(arg, 0); }
        public static string ActionIn(string arg) { return Part(arg, 1); }
        public static string Setting(string lamp, string action, string name) { return lamp + "|" + action + "|" + name; }

        public static string DefaultLabel(string arg)
        {
            string name = Part(arg, 2), action = ActionIn(arg);
            if (name == "") return "Light";
            return action == "" || action == "level" ? name : name + (action == "up" ? " +" : action == "down" ? " -" : " " + action + "%");
        }

        public static string BoxOf(string lamp) { int i = lamp.LastIndexOf('/'); return i < 0 ? "" : lamp.Substring(0, i); }

        public LightBox Find(string id) { return Boxes.Find(b => b.Id == id); }

        // Everything a tile can control, for the editor. Empty until the lights have answered.
        public List<Lamp> List()
        {
            var all = new List<Lamp>();
            foreach (LightBox b in Boxes)
            {
                string why;
                Lamps l = Of(b.Id).Get(out why);
                if (l != null) foreach (Lamp p in l.All) all.Add(new Lamp { Id = b.Id + "/" + p.Id, Name = p.Name });
            }
            return all;
        }

        Latest<Lamps> Of(string id)
        {
            lock (latest)
            {
                Latest<Lamps> l;
                if (!latest.TryGetValue(id, out l)) latest[id] = l = new Latest<Lamps>(() => Ask(id), 3, 12);
                return l;
            }
        }

        Lamps Ask(string id)
        {
            LightBox b = Find(id);
            if (b == null) throw new Trouble("Not set up");
            try { return new Lamps { All = Read(b) }; }
            catch (Exception e)
            {
                if (!(e is Trouble) && Http.Code(e) == 0) SearchAgain();
                throw;
            }
        }

        // The router may have given it a new address.
        void SearchAgain()
        {
            lock (latest)
            {
                if ((DateTime.UtcNow - searched).TotalSeconds < 120) return;
                searched = DateTime.UtcNow;
            }
            ThreadPool.QueueUserWorkItem(delegate {
                try { foreach (LightBox b in Search()) if (Find(b.Id) != null) Keep(b); }
                catch (Exception e) { Log.Write("lights: " + e.Message); }
            });
        }

        // Saves a light, or the new address of one there already.
        public void Keep(LightBox found)
        {
            config.Change(c => {
                var all = c.LightBoxes.ConvertAll(b => b.Copy());
                LightBox old = all.Find(b => b.Id == found.Id);
                if (old == null) all.Add(found);
                else
                {
                    old.Address = found.Address;
                    if (found.KeyEnc != null) { old.KeyEnc = found.KeyEnc; old.Cert = found.Cert; }
                }
                c.LightBoxes = all;
            });
            Of(found.Id).Forget();
        }

        public void Remove(string id) { config.Change(c => c.LightBoxes = c.LightBoxes.FindAll(b => b.Id != id)); }

        public TileView Describe(string arg)
        {
            string lamp = LampIn(arg), box = BoxOf(lamp), action = ActionIn(arg), why;
            if (lamp == "") return new TileView { Detail = "Choose a light" };
            if (Find(box) == null) return new TileView { Detail = "Not set up" };
            Lamps all = Of(box).Get(out why);
            if (all == null) return new TileView { Detail = why ?? "Loading" };
            Lamp l = all.All.Find(x => box + "/" + x.Id == lamp);
            if (l == null) return new TileView { Detail = "Not found" };
            int level;
            bool sets = int.TryParse(action, out level);
            return new TileView { Lit = l.On && (!sets || l.Bright < 0 || Math.Abs(l.Bright - level) <= 2), Detail = !l.On ? "Off" : l.Bright < 0 ? "On" : "On, " + l.Bright + "%" };
        }

        // Returns a short note to show for a moment, or null.
        public string Tap(string arg)
        {
            string lamp = LampIn(arg), box = BoxOf(lamp), action = ActionIn(arg);
            LightBox b = Find(box);
            if (b == null) return lamp == "" ? "Choose a light" : "Not set up";
            Lamp l = Read(b).Find(x => box + "/" + x.Id == lamp);
            if (l == null) return "Not found";
            bool on;
            int bright;
            Next(l, action, out on, out bright);
            Write(b, l.Id, on, bright);
            // Show it at once: the next look is up to 3 seconds away.
            string why;
            Lamps seen = Of(box).Get(out why);
            Lamp shown = seen == null ? null : seen.All.Find(x => x.Id == l.Id);
            if (shown != null) { shown.On = on; if (bright >= 0) shown.Bright = bright; }
            return null;
        }

        // ---- A light as a brightness control, which works like a volume tile ----

        public static bool IsLevel(TileDef t) { return t.Kind == "light" && ActionIn(t.Arg) == "level"; }

        Lamp Shown(string lamp, out string why)
        {
            Lamps all = Of(BoxOf(lamp)).Get(out why);
            return all == null ? null : all.All.Find(x => BoxOf(lamp) + "/" + x.Id == lamp);
        }

        // Its brightness, or why there is none.
        public string Level(string arg, out bool on, out int bright)
        {
            string lamp = LampIn(arg), why;
            on = false;
            bright = 0;
            if (lamp == "") return "Choose a light";
            if (Find(BoxOf(lamp)) == null) return "Not set up";
            Lamp l = Shown(lamp, out why);
            if (l == null) return why ?? (Of(BoxOf(lamp)).Get(out why) == null ? "Loading" : "Not found");
            on = l.On;
            bright = l.Bright < 0 ? 100 : l.Bright;
            return null;
        }

        // What a touch makes of a light. bright is -1 to leave that alone.
        public static void Slid(Lamp l, char action, out bool on, out int bright)
        {
            on = true;
            bright = -1;
            if (Program.IsLevel(action)) { bright = Program.Step(0, action, 100); on = bright > 0; if (!on) bright = -1; }
            else if (action == '+' || action == '-')
            {
                if (l.On) bright = Math.Max(5, Program.Step(l.Bright < 0 ? 100 : l.Bright, action, 100));
                else on = action == '+';
            }
            else on = !l.On;
        }

        // A slider sends its level faster than a light can take it, so only the newest is sent on.
        readonly Dictionary<string, Lamp> wanted = new Dictionary<string, Lamp>();
        readonly HashSet<string> sending = new HashSet<string>();

        public void Slide(string arg, char action)
        {
            string lamp = LampIn(arg), why;
            LightBox b = Find(BoxOf(lamp));
            Lamp l = b == null ? null : Shown(lamp, out why);
            if (l == null) return;
            lock (wanted)
            {
                bool on;
                int bright;
                Lamp before;
                Slid(l, action, out on, out bright);
                if (on && bright < 0 && wanted.TryGetValue(lamp, out before)) bright = before.Bright;
                l.On = on;
                if (bright > 0) l.Bright = bright;
                wanted[lamp] = new Lamp { Id = l.Id, On = on, Bright = bright };
                if (!sending.Add(lamp)) return;
            }
            ThreadPool.QueueUserWorkItem(delegate {
                while (true)
                {
                    Lamp want;
                    lock (wanted)
                    {
                        if (!wanted.TryGetValue(lamp, out want)) { sending.Remove(lamp); return; }
                        wanted.Remove(lamp);
                    }
                    try
                    {
                        Write(b, want.Id, want.On, want.On ? want.Bright : -1);
                        // A look from before this may have come in meanwhile.
                        string no;
                        Lamp now = Shown(lamp, out no);
                        lock (wanted) if (now != null && !wanted.ContainsKey(lamp)) { now.On = want.On; if (want.Bright > 0) now.Bright = want.Bright; }
                    }
                    catch (Exception e) { Log.Write("light failed: " + e.Message); Of(BoxOf(lamp)).Forget(); }
                }
            });
        }

        // What a tap makes of a light. bright is -1 to leave that alone.
        public static void Next(Lamp l, string action, out bool on, out int bright)
        {
            int level;
            on = true;
            bright = -1;
            if (action == "" || action == "level") { on = !l.On; return; }
            if (int.TryParse(action, out level)) { bright = level; return; }
            if (!l.On && action == "down") { on = false; return; }   // nothing to dim
            if (l.Bright < 0 || !l.On) return;
            bright = action == "up" ? Math.Min(100, l.Bright + 20) : Math.Max(5, l.Bright - 20);
        }

        // ---- Speaking to them ----

        static int Percent(object o, double full) { return o == null ? -1 : Math.Max(1, (int)Math.Round(Http.Num(o) * 100 / full)); }

        static string Name(string s, string otherwise) { s = Text.Ascii((s ?? "").Replace('|', ' ')).Trim(); return s == "" ? otherwise : s; }

        static List<Lamp> Read(LightBox b)
        {
            var all = new List<Lamp>();
            if (b.Kind == "hue")
            {
                object groups = Hue(b, "GET", "/groups", null), lights = Hue(b, "GET", "/lights", null);
                var lit = new List<int>();
                bool any = false;
                foreach (KeyValuePair<string, object> g in Http.Map(groups))
                {
                    string type = Http.Str(g.Value, "type");
                    if (type != "Room" && type != "Zone") continue;
                    all.Add(new Lamp { Id = "g" + g.Key, Name = Name(Http.Str(g.Value, "name"), "Room"), On = true.Equals(Http.Get(Http.Get(g.Value, "state"), "any_on")), Bright = Percent(Http.Get(Http.Get(g.Value, "action"), "bri"), 254) });
                }
                all.Sort((x, y) => string.Compare(x.Name, y.Name, StringComparison.CurrentCultureIgnoreCase));
                int rooms = all.Count;
                foreach (KeyValuePair<string, object> l in Http.Map(lights))
                {
                    object s = Http.Get(l.Value, "state");
                    var lamp = new Lamp { Id = "l" + l.Key, Name = Name(Http.Str(l.Value, "name"), "Light"), On = true.Equals(Http.Get(s, "on")), Bright = Percent(Http.Get(s, "bri"), 254) };
                    any |= lamp.On;
                    if (lamp.On && lamp.Bright >= 0) lit.Add(lamp.Bright);
                    all.Add(lamp);
                }
                all.Sort(rooms, all.Count - rooms, Comparer<Lamp>.Create((x, y) => string.Compare(x.Name, y.Name, StringComparison.CurrentCultureIgnoreCase)));
                all.Insert(0, new Lamp { Id = "g0", Name = "All Hue lights", On = any, Bright = lit.Count == 0 ? -1 : (int)Math.Round(lit.Average()) });
                return all;
            }
            if (b.Kind == "elgato")
            {
                var lights = Http.Get(Http.Parse(Send("GET", "http://" + b.Address + "/elgato/lights", null)), "lights") as IList;
                if (lights == null || lights.Count == 0) throw new Trouble("No light");
                all.Add(new Lamp { Id = "0", Name = b.Name, On = Http.Num(Http.Get(lights[0], "on")) != 0, Bright = Percent(Http.Get(lights[0], "brightness"), 100) });
                return all;
            }
            if (b.Kind == "wled")
            {
                object s = Http.Parse(Send("GET", "http://" + b.Address + "/json/state", null));
                all.Add(new Lamp { Id = "0", Name = b.Name, On = true.Equals(Http.Get(s, "on")), Bright = Percent(Http.Get(s, "bri"), 255) });
                return all;
            }
            object d = Govee.Status(b.Address);
            all.Add(new Lamp { Id = "0", Name = b.Name, On = Http.Num(Http.Get(d, "onOff")) != 0, Bright = Percent(Http.Get(d, "brightness"), 100) });
            return all;
        }

        static void Write(LightBox b, string lamp, bool on, int bright)
        {
            var d = new Dictionary<string, object>();
            if (b.Kind == "hue")
            {
                if (!Regex.IsMatch(lamp, "^[gl][0-9]+$")) throw new Trouble("Not found");
                d["on"] = on;
                if (bright > 0) d["bri"] = Math.Max(1, (int)Math.Round(bright * 2.54));
                Hue(b, "PUT", lamp[0] == 'g' ? "/groups/" + lamp.Substring(1) + "/action" : "/lights/" + lamp.Substring(1) + "/state", Http.Json(d));
            }
            else if (b.Kind == "elgato")
            {
                d["on"] = on ? 1 : 0;
                if (bright > 0) d["brightness"] = bright;
                Send("PUT", "http://" + b.Address + "/elgato/lights", Http.Json(new Dictionary<string, object> { { "numberOfLights", 1 }, { "lights", new object[] { d } } }));
            }
            else if (b.Kind == "wled")
            {
                d["on"] = on;
                if (bright > 0) d["bri"] = Math.Max(1, (int)Math.Round(bright * 2.55));
                Send("POST", "http://" + b.Address + "/json/state", Http.Json(d));
            }
            else
            {
                Govee.Tell(b.Address, "turn", on ? 1 : 0);
                if (on && bright > 0) Govee.Tell(b.Address, "brightness", bright);
            }
        }

        // A bridge signs its own certificate, so the one it had when it was set up is the only one trusted after that.
        // With pinned null, any will do, and used says which it was.
        static string Send(string method, string url, string body, string pinned, out string used)
        {
            string saw = null;
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = method;
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.ServicePoint.Expect100Continue = false;
            request.Timeout = request.ReadWriteTimeout = 3000;
            request.UserAgent = "HoboDeck";
            // Kept apart, so a connection made while pairing is never used for anything else.
            request.ConnectionGroupName = pinned ?? "new";
            request.ServerCertificateValidationCallback = (o, cert, chain, errors) => { saw = cert.GetCertHashString(); return pinned == null || saw == pinned; };
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            if (body != null)
            {
                byte[] data = Encoding.UTF8.GetBytes(body);
                request.ContentType = "application/json";
                request.ContentLength = data.Length;
                using (Stream s = request.GetRequestStream()) s.Write(data, 0, data.Length);
            }
            if (pinned == null) request.KeepAlive = false;
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                if ((int)response.StatusCode >= 300) throw new IOException("Sent elsewhere");
                used = saw;
                return reader.ReadToEnd();
            }
        }

        static string Send(string method, string url, string body) { string used; return Send(method, url, body, null, out used); }

        static object Hue(LightBox b, string method, string path, string body)
        {
            string used, key = b.KeyEnc == null ? null : Config.Decrypt(b.KeyEnc);
            if (key == null || b.Cert == null) throw new Trouble("Not set up");
            object said;
            try { said = Http.Parse(Send(method, "https://" + b.Address + "/api/" + key + path, body, b.Cert, out used)); }
            catch (WebException e) { if (e.Status == WebExceptionStatus.TrustFailure) throw new Trouble("Set it up again"); throw; }
            int error = HueError(said);
            if (error == 1) throw new Trouble("Set it up again");   // the key was removed in the Hue app
            if (error > 0) throw new Trouble("Hue refused");
            return said;
        }

        static int HueError(object said)
        {
            var list = said as IList;
            if (list != null) foreach (object o in list) { object e = Http.Get(o, "error"); if (e != null) return (int)Http.Num(Http.Get(e, "type")); }
            return 0;
        }

        // Asks a bridge for a key. False until its button has been pressed.
        public bool Pair(LightBox b)
        {
            string cert;
            object said = Http.Parse(Send("POST", "https://" + b.Address + "/api", Http.Json(new Dictionary<string, object> { { "devicetype", "hobodeck#pc" } }), null, out cert));
            int error = HueError(said);
            if (error == 101) return false;
            var list = said as IList;
            string key = list == null || list.Count == 0 ? "" : Http.Str(Http.Get(list[0], "success"), "username");
            if (error != 0 || !Regex.IsMatch(key, "^[A-Za-z0-9-]{10,80}$") || cert == null) throw new Trouble("The bridge refused");
            LightBox done = b.Copy();
            done.KeyEnc = Config.Encrypt(key);
            done.Cert = cert;
            Keep(done);
            return true;
        }

        // ---- Finding them ----

        // Makes sure of what answers at an address. Null if it is nothing we know.
        static LightBox Probe(string kind, string address)
        {
            try
            {
                if (kind == "hue")
                {
                    object c = Http.Parse(Send("GET", "https://" + address + "/api/0/config", null));
                    string id = Http.Str(c, "bridgeid").ToLowerInvariant();
                    return Regex.IsMatch(id, "^[0-9a-f]{12,16}$") ? new LightBox { Kind = kind, Id = "hue:" + id, Name = Name(Http.Str(c, "name"), "Hue Bridge"), Address = address } : null;
                }
                if (kind == "elgato")
                {
                    if (address.IndexOf(':') < 0) address += ":9123";
                    object i = Http.Parse(Send("GET", "http://" + address + "/elgato/accessory-info", null));
                    string serial = Http.Str(i, "serialNumber");
                    return Regex.IsMatch(serial, "^[A-Za-z0-9-]{4,40}$") ? new LightBox { Kind = kind, Id = "elgato:" + serial, Name = Name(Http.Str(i, "displayName"), Name(Http.Str(i, "productName"), "Key Light")), Address = address } : null;
                }
                object w = Http.Parse(Send("GET", "http://" + address + "/json/info", null));
                string mac = Http.Str(w, "mac");
                return Regex.IsMatch(mac, "^[0-9a-fA-F]{12}$") && Http.Get(w, "leds") != null ? new LightBox { Kind = "wled", Id = "wled:" + mac.ToLowerInvariant(), Name = Name(Http.Str(w, "name"), "WLED"), Address = address } : null;
            }
            catch (Exception) { return null; }
        }

        // An address typed in: whichever kind answers there.
        public static LightBox At(string address)
        {
            address = Regex.Replace(address.Trim(), "^https?://", "").TrimEnd('/');
            if (!Regex.IsMatch(address, @"^[A-Za-z0-9.-]+(:\d{1,5})?$")) return null;
            LightBox govee = null;
            IPAddress ip;
            foreach (string kind in new[] { "elgato", "hue", "wled" }) { LightBox b = Probe(kind, address); if (b != null) return b; }
            if (IPAddress.TryParse(address, out ip)) govee = Govee.Scan(ip).Find(b => b.Address == address);
            return govee;
        }

        // Asks the whole network. Takes about 3 seconds.
        public static List<LightBox> Search()
        {
            var found = new List<LightBox>();
            var govee = new Thread(() => { try { List<LightBox> g = Govee.Scan(null); lock (found) found.AddRange(g); } catch (Exception e) { Log.Write("lights, govee: " + e.Message); } }) { IsBackground = true };
            govee.Start();
            var checks = new List<Thread>();
            foreach (KeyValuePair<string, string> x in Mdns.Find(new[] { "_hue._tcp.local", "_elg._tcp.local", "_wled._tcp.local" }))
            {
                string address = x.Key, kind = x.Value == "_hue._tcp.local" ? "hue" : x.Value == "_elg._tcp.local" ? "elgato" : "wled";
                if (kind == "hue") address = address.Split(':')[0];
                var t = new Thread(() => { LightBox b = Probe(kind, address); if (b != null) lock (found) if (!found.Exists(y => y.Id == b.Id)) found.Add(b); }) { IsBackground = true };
                t.Start();
                checks.Add(t);
            }
            checks.ForEach(t => t.Join());
            govee.Join();
            return found;
        }

        // This PC's addresses on each network it is on.
        public static List<IPAddress> Networks()
        {
            var all = new List<IPAddress>();
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback || !n.SupportsMulticast) continue;
                foreach (UnicastIPAddressInformation a in n.GetIPProperties().UnicastAddresses) if (a.Address.AddressFamily == AddressFamily.InterNetwork) all.Add(a.Address);
            }
            return all;
        }
    }

    // Govee's own way of speaking over the home network. Each light must have LAN Control turned on in Govee's app.
    static class Govee
    {
        const int ScanPort = 4001, ReplyPort = 4002, TellPort = 4003;
        static readonly IPAddress everyone = IPAddress.Parse("239.255.255.250");
        static readonly object one = new object();   // answers all come to the same port

        static byte[] Message(string cmd, object data) { return Encoding.UTF8.GetBytes(Http.Json(new Dictionary<string, object> { { "msg", new Dictionary<string, object> { { "cmd", cmd }, { "data", data } } } })); }

        static UdpClient Open()
        {
            var u = new UdpClient();
            u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            u.Client.Bind(new IPEndPoint(IPAddress.Any, ReplyPort));
            u.Client.ReceiveTimeout = 300;
            return u;
        }

        // The data of an answer to cmd, or null if it is something else.
        public static object Data(byte[] b, string cmd)
        {
            try { object m = Http.Get(Http.Parse(Encoding.UTF8.GetString(b)), "msg"); return Http.Str(m, "cmd") == cmd ? Http.Get(m, "data") : null; }
            catch (Exception) { return null; }
        }

        // Every light, or only the one at an address.
        public static List<LightBox> Scan(IPAddress at)
        {
            var found = new List<LightBox>();
            byte[] ask = Message("scan", new Dictionary<string, object> { { "account_topic", "reserve" } });
            lock (one)
                using (UdpClient u = Open())
                {
                    DateTime end = DateTime.UtcNow.AddSeconds(at == null ? 2.5 : 1);
                    if (at != null) u.Send(ask, ask.Length, new IPEndPoint(at, ScanPort));
                    else
                        foreach (IPAddress net in Lights.Networks())
                            try
                            {
                                u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, net.GetAddressBytes());
                                u.Send(ask, ask.Length, new IPEndPoint(everyone, ScanPort));
                            }
                            catch (SocketException) { }   // a network that is only for this PC
                    while (DateTime.UtcNow < end)
                    {
                        IPEndPoint from = null;
                        byte[] b;
                        try { b = u.Receive(ref from); } catch (SocketException) { continue; }
                        object d = Data(b, "scan");
                        string id = Http.Str(d, "device"), sku = Http.Str(d, "sku");
                        if (!Regex.IsMatch(id, "^[0-9A-Fa-f:]{8,40}$") || found.Exists(x => x.Id == "govee:" + id)) continue;
                        // Its last figures tell two of the same kind apart.
                        found.Add(new LightBox { Kind = "govee", Id = "govee:" + id, Name = "Govee " + (Regex.IsMatch(sku, "^[A-Za-z0-9]{2,10}$") ? sku + " " : "") + id.Substring(id.Length - 5), Address = from.Address.ToString() });
                    }
                }
            return found;
        }

        public static object Status(string address)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(address, out ip)) throw new Trouble("Not found");
            byte[] ask = Message("devStatus", new Dictionary<string, object>());
            lock (one)
                using (UdpClient u = Open())
                    for (int i = 0; i < 6; i++)
                    {
                        if (i % 3 == 0) u.Send(ask, ask.Length, new IPEndPoint(ip, TellPort));
                        IPEndPoint from = null;
                        byte[] b;
                        try { b = u.Receive(ref from); } catch (SocketException) { continue; }
                        object d = from.Address.Equals(ip) ? Data(b, "devStatus") : null;
                        if (d != null) return d;
                    }
            throw new WebException("no answer", WebExceptionStatus.Timeout);
        }

        public static void Tell(string address, string cmd, int value)
        {
            byte[] b = Message(cmd, new Dictionary<string, object> { { "value", value } });
            lock (one) using (var u = new UdpClient()) u.Send(b, b.Length, new IPEndPoint(IPAddress.Parse(address), TellPort));
        }
    }

    // Just enough multicast DNS to ask the network who offers a service.
    static class Mdns
    {
        static readonly IPEndPoint everyone = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);

        public static byte[] Question(string[] services)
        {
            var b = new List<byte> { 0, 0, 0, 0, 0, (byte)services.Length, 0, 0, 0, 0, 0, 0 };
            foreach (string s in services)
            {
                foreach (string part in s.Split('.')) { b.Add((byte)part.Length); b.AddRange(Encoding.ASCII.GetBytes(part)); }
                b.AddRange(new byte[] { 0, 0, 12, 0x80, 1 });   // who points to it? Answer only to me
            }
            return b.ToArray();
        }

        static string Name(byte[] b, ref int at)
        {
            var s = new StringBuilder();
            int back = -1;
            for (int hops = 0; hops < 60; hops++)
            {
                int n = b[at++];
                if (n == 0) { if (back >= 0) at = back; return s.ToString(); }
                if ((n & 0xC0) == 0xC0)
                {
                    int to = (n & 0x3F) << 8 | b[at++];
                    if (back < 0) back = at;
                    at = to;
                    continue;
                }
                if (s.Length > 0) s.Append('.');
                s.Append(Encoding.UTF8.GetString(b, at, n));
                at += n;
            }
            throw new InvalidDataException();
        }

        // From one answer: address:port and service, for each of the services in it.
        public static List<KeyValuePair<string, string>> Answers(byte[] b, IPAddress from, string[] services)
        {
            var found = new List<KeyValuePair<string, string>>();
            try
            {
                var owners = new Dictionary<string, string>();     // "Desk._elg._tcp.local" to its service
                var ports = new Dictionary<string, KeyValuePair<int, string>>();
                var hosts = new Dictionary<string, string>();
                int at = 12, questions = b[4] << 8 | b[5], records = (b[6] << 8 | b[7]) + (b[8] << 8 | b[9]) + (b[10] << 8 | b[11]);
                if ((b[2] & 0x80) == 0) return found;   // someone else's question
                for (int i = 0; i < questions; i++) { Name(b, ref at); at += 4; }
                for (int i = 0; i < records && at < b.Length; i++)
                {
                    string name = Name(b, ref at).ToLowerInvariant();
                    int type = b[at] << 8 | b[at + 1], length = b[at + 8] << 8 | b[at + 9], data = at + 10;
                    at = data + length;
                    if (type == 12 && Array.IndexOf(services, name) >= 0) { int p = data; owners[Name(b, ref p).ToLowerInvariant()] = name; }
                    else if (type == 33) { int p = data + 6; ports[name] = new KeyValuePair<int, string>(b[data + 4] << 8 | b[data + 5], Name(b, ref p).ToLowerInvariant()); }
                    else if (type == 1 && length == 4) hosts[name] = b[data] + "." + b[data + 1] + "." + b[data + 2] + "." + b[data + 3];
                }
                foreach (KeyValuePair<string, string> o in owners)
                {
                    KeyValuePair<int, string> where;
                    string host = null;
                    if (ports.TryGetValue(o.Key, out where)) hosts.TryGetValue(where.Value, out host);
                    else where = new KeyValuePair<int, string>(o.Value.StartsWith("_elg") ? 9123 : 80, "");
                    found.Add(new KeyValuePair<string, string>((host ?? from.ToString()) + ":" + where.Key, o.Value));
                }
            }
            catch (IndexOutOfRangeException) { }   // cut short, or not DNS at all
            catch (ArgumentException) { }
            catch (InvalidDataException) { }
            return found;
        }

        public static List<KeyValuePair<string, string>> Find(string[] services)
        {
            var found = new List<KeyValuePair<string, string>>();
            byte[] ask = Question(services);
            var threads = new List<Thread>();
            foreach (IPAddress net in Lights.Networks())
            {
                IPAddress mine = net;
                var t = new Thread(() => {
                    try
                    {
                        using (var u = new UdpClient(new IPEndPoint(mine, 0)))
                        {
                            u.Client.ReceiveTimeout = 250;
                            u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, mine.GetAddressBytes());
                            for (int i = 0; i < 10; i++)
                            {
                                if (i % 4 == 0) u.Send(ask, ask.Length, everyone);
                                DateTime end = DateTime.UtcNow.AddMilliseconds(250);
                                while (DateTime.UtcNow < end)
                                {
                                    IPEndPoint from = null;
                                    byte[] b;
                                    try { b = u.Receive(ref from); } catch (SocketException) { break; }
                                    foreach (KeyValuePair<string, string> x in Answers(b, from.Address, services)) lock (found) if (!found.Contains(x)) found.Add(x);
                                }
                            }
                        }
                    }
                    catch (SocketException) { }   // a network that is only for this PC
                }) { IsBackground = true };
                t.Start();
                threads.Add(t);
            }
            threads.ForEach(t => t.Join());
            return found;
        }
    }

    class LightsSetup : SetupForm
    {
        volatile bool gone;

        public LightsSetup(Lights lights) : base("Lights", 352)
        {
            Status = () => lights.Status;
            Go.Text = "Find lights";
            Say("Works with Philips Hue (with a bridge), Elgato Key Light, WLED and Govee, on the same home network as this PC. Turn them on at the wall first.\r\n" +
                "For Govee, turn on LAN Control in the light's settings in Govee's app. Not all of its lights have it.", 14, 66);
            var list = new ListBox { Bounds = new Rectangle(16, 86, 464, 92), IntegralHeight = false };
            Controls.Add(list);
            var ids = new List<string>();
            Action fill = () => {
                list.Items.Clear();
                ids.Clear();
                foreach (LightBox b in lights.Boxes) { list.Items.Add(b.Maker + ": " + b.Name); ids.Add(b.Id); }
            };
            fill();
            var remove = new Button { Text = "Remove", Bounds = new Rectangle(380, 184, 100, 28), Enabled = false };
            Controls.Add(remove);
            list.SelectedIndexChanged += delegate { remove.Enabled = list.SelectedIndex >= 0; };
            remove.Click += delegate { if (list.SelectedIndex < 0) return; lights.Remove(ids[list.SelectedIndex]); fill(); remove.Enabled = false; };
            TextBox address = Ask("Address", 220, "", false);
            Label note = Say("Leave the address blank to search. If a light is not found, type its IP address, which its app or your router can tell you.", 250, 50, true);
            FormClosed += delegate { gone = true; };
            Go.Click += delegate {
                string typed = address.Text.Trim();
                Go.Enabled = false;
                note.Text = "Looking...";
                ThreadPool.QueueUserWorkItem(delegate {
                    string said;
                    try { said = Look(lights, typed, s => Ui(() => { note.Text = s; fill(); })); }
                    catch (Exception e) { Log.Write("lights setup: " + e.Message); said = "That did not work: " + Http.Why(e); }
                    Ui(() => { note.Text = said; fill(); Go.Enabled = true; });
                });
            };
            Theme.Apply(this, "Lights setup", "Switch and dim your lights from your deck");
        }

        string Look(Lights lights, string typed, Action<string> tell)
        {
            List<LightBox> found;
            if (typed == "") found = Lights.Search();
            else { LightBox at = Lights.At(typed); found = at == null ? new List<LightBox>() : new List<LightBox> { at }; }
            if (found.Count == 0) return typed == "" ? "No lights answered. Check they are on and on this network, or type an address." : "No light that HoboDeck knows answered at that address.";
            int added = 0;
            var bridges = new List<LightBox>();
            foreach (LightBox b in found)
            {
                LightBox had = lights.Boxes.Find(x => x.Id == b.Id);
                if (had == null && b.Kind == "hue") { bridges.Add(b); continue; }
                if (had == null) added++;
                lights.Keep(b);
            }
            // One that has forgotten its key is asked for another, but only when it was the one asked for.
            if (typed != "" && found[0].Kind == "hue" && bridges.Count == 0) bridges.Add(found[0]);
            foreach (LightBox b in bridges)
            {
                tell("Found " + b.Name + ". Press the round button on top of the Hue Bridge now.");
                bool paired = false;
                for (DateTime end = DateTime.UtcNow.AddSeconds(45); !gone && !paired && DateTime.UtcNow < end; Thread.Sleep(1500)) paired = lights.Pair(b);
                if (!paired) return "The button on " + b.Name + " was not pressed in time. Click Find lights to try again.";
                added++;
            }
            return added == 0 ? "Nothing new. The ones you have are still there." : "Done. Choose Light for a square on the Tiles tab.";
        }

        void Ui(Action a) { if (!gone) try { BeginInvoke(a); } catch (InvalidOperationException) { } }
    }
}
