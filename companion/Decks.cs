// Finds HoboDecks on the USB ports and on Wi-Fi, and keeps each one linked, showing its own page.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace HoboDeck
{
    // What one deck is showing. Kept while it is unplugged.
    class DeckView
    {
        public string Id;                 // the deck's own id, or null if its firmware is too old to say
        public volatile int Tab;          // 0 is the Discord page when that is shown
        public volatile string Sub;       // the id of the tile whose submenu is open, or null
        public volatile int CallPage;     // which people an open call menu shows, when they do not all fit
        public volatile int LiveTurn;     // the same for a live page's list
        public volatile int Firmware;     // of the deck showing it now
        public string AppSeen;            // the program last seen, which is acted on once seen twice
        public string App;                // the program whose page is on show, and the pages to go back to
        public volatile int TabBefore = -1, AppTab = -1;
        public volatile int Asked = -1;   // a page a Change page tile went to, which stays even if turning the page would skip it
    }

    // What a deck's lines go through.
    interface IWire : IDisposable { string ReadExisting(); void Write(string text); }

    class UsbWire : IWire
    {
        readonly SerialPort port;

        public UsbWire(string name)
        {
            // Both lines low keeps the ESP32 out of reset and bootloader mode.
            port = new SerialPort(name, 115200) { DtrEnable = false, RtsEnable = false, WriteTimeout = 2000, Encoding = Encoding.ASCII };
            try { port.Open(); } catch { port.Dispose(); throw; }
        }

        public string ReadExisting() { return port.ReadExisting(); }
        public void Write(string text) { port.Write(text); }
        public void Dispose() { port.Dispose(); }
    }

    class WifiWire : IWire
    {
        readonly WifiStream stream;
        public WifiWire(WifiStream stream) { this.stream = stream; }
        public string ReadExisting() { return stream.ReadExisting(); }
        public void Write(string text) { byte[] b = Encoding.ASCII.GetBytes(text); stream.Write(b, 0, b.Length); }
        public void Dispose() { stream.Dispose(); }
    }

    // The link to one deck, from its first hello until it is unplugged.
    class Deck
    {
        readonly Decks owner;
        public readonly string Name;      // the port, such as COM5, or wifi: and the deck's id
        public volatile string Port;      // the same, once a deck has answered on it
        public volatile int Version;      // the deck's firmware
        public volatile DeckView View;
        public volatile bool Stop;
        public Thread Thread;
        public volatile string WifiState; // what the deck last said of its Wi-Fi: off, joining, on, missing, password, failed
        public volatile List<string> Networks;   // the ones it can see, strongest first, once it has looked
        List<string> seeing = new List<string>();
        public string OfflineTold;        // what it has been told to do without a PC, and when
        public DateTime OfflineAt;

        public bool OnWifi { get { return Name.StartsWith(Wifi.Prefix); } }
        public string Where { get { return OnWifi ? "Wi-Fi" : Name; } }

        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Queue<string> outbox = new Queue<string>();
        volatile bool dirty = true, look;
        string shown;                     // the Discord page the deck has now, or null for any other
        DateTime shownAt;

        public Deck(Decks owner, string name) { this.owner = owner; Name = name; }

        public void Refresh() { dirty = true; wake.Set(); }

        // For readings that may not have changed.
        public void Look() { look = true; wake.Set(); }

        // What to write of a page. The deck redraws only what changed on a page of tiles, but all of the Discord page, which
        // flashes. So when only looking, that one is left alone while it is the same, and otherwise sent every 5 seconds at most.
        public List<string> Due(List<string> page, bool looking, DateTime now)
        {
            int end = page.IndexOf("END") + 1;
            string[] begin = page[1].Split('\t');
            if (end == 0 || begin.Length < 6 || begin[5] != "D") { shown = null; return page; }
            // Who is speaking has been sent by itself.
            string fresh = string.Join("\n", page.GetRange(0, end).ConvertAll(l => l.StartsWith("U\t") ? l.Substring(0, l.LastIndexOf('\t')) : l));
            if (looking && shown != null && (fresh == shown || (now - shownAt).TotalSeconds < 5)) return page.GetRange(end, page.Count - end);
            shown = fresh;
            shownAt = now;
            return page;
        }

        // For changes too small to need a full redraw.
        public void Send(string line)
        {
            lock (outbox) outbox.Enqueue(line);
            wake.Set();
        }

        public void Close() { Stop = true; wake.Set(); }

        public void Link()
        {
            using (IWire port = OnWifi ? (IWire)new WifiWire(owner.OpenWifi(Name)) : new UsbWire(Name))
            {
                // Only listen until it introduces itself, so other serial boards are never written to.
                var pending = new StringBuilder();
                DateTime lastSeen = DateTime.UtcNow, lastPing = DateTime.MinValue;
                while (!Stop)
                {
                    pending.Append(port.ReadExisting());
                    int end;
                    while ((end = pending.ToString().IndexOf('\n')) >= 0)
                    {
                        string line = pending.ToString(0, end).Trim();
                        pending.Remove(0, end + 1);
                        string[] f = line.Split('\t');
                        if (line.StartsWith("CYDDECK"))
                        {
                            int version;
                            if (f.Length < 2 || !int.TryParse(f[1], out version)) version = 0;
                            Version = version;
                            OfflineTold = null;   // it may have lost the time
                            if (Port == null)
                            {
                                Log.Write("deck found on " + Where + ", firmware " + version);
                                View = owner.Hello(f);
                                View.Firmware = version;
                                Port = Name;
                                if (!OnWifi) owner.PluggedIn(this);
                                owner.Linked(this);
                            }
                            dirty = true;
                        }
                        if (Port == null) continue;
                        lastSeen = DateTime.UtcNow;
                        if (f[0] == "T" && f.Length == 3)
                        {
                            char action = Program.ActionIn(f[2]);
                            if (action != '\0') owner.Touched(this, f[1], action);
                        }
                        else if (f[0] == "W") owner.Touched(this, "whisper", 'w');
                        else if (f[0] == "TAB") owner.Touched(this, "tab", 'n');
                        else if (f[0] == "BACK") owner.Touched(this, "tab", 'b');
                        else if (f[0] == "PIC" && f.Length == 5)
                        {
                            List<string> piece = Pictures.Answer(f);
                            if (piece != null) port.Write(string.Join("\n", piece) + "\n");
                        }
                        else if (f[0] == "WIFI" && f.Length >= 3)
                        {
                            WifiState = f[1];
                            if (f[1] == "on") owner.Moved(View.Id, f[2]);
                        }
                        else if (f[0] == "NET" && f.Length >= 2)
                        {
                            try { string net = Encoding.UTF8.GetString(Convert.FromBase64String(f[1])); if (!seeing.Contains(net)) seeing.Add(net); }
                            catch (FormatException) { }
                        }
                        else if (f[0] == "NETS") { Networks = seeing; seeing = new List<string>(); }
                        else if (f[0] == "PIC") dirty = true;   // it was busy saving a picture, and may have missed something
                        else if (f[0] == "ICON" && f.Length == 2)
                        {
                            IconData icon = Icons.ByKey(f[1]);
                            if (icon != null) port.Write(string.Join("\n", icon.Lines()) + "\n");
                        }
                    }
                    if (pending.Length > 4096) pending.Clear();
                    if ((DateTime.UtcNow - lastSeen).TotalSeconds > (OnWifi ? 8 : 5))
                    {
                        if (Port != null) Log.Write("deck on " + Where + " stopped answering");
                        return;
                    }

                    if (Port != null)
                    {
                        if (dirty || look)
                        {
                            bool looking = !dirty;
                            if (!looking) dirty = false;    // if it has only just been set, it is for the next time round
                            look = false;
                            if (!looking) lock (outbox) outbox.Clear();    // the full redraw includes who is speaking
                            List<string> due = Due(owner.Render(this), looking, DateTime.UtcNow);
                            if (due.Count > 0) port.Write(string.Join("\n", due) + "\n");
                        }
                        string[] lines;
                        lock (outbox) { lines = outbox.ToArray(); outbox.Clear(); }
                        foreach (string l in lines) port.Write(l + "\n");
                        if ((DateTime.UtcNow - lastPing).TotalSeconds > 1)
                        {
                            lastPing = DateTime.UtcNow;
                            port.Write("PING\n");
                        }
                    }
                    wake.WaitOne(15);
                }
            }
        }
    }

    class Decks
    {
        public Func<Deck, List<string>> Render;
        public Func<string[], DeckView> Hello;                       // a deck's introduction, before anything is sent to it
        public Action<Deck, string, char> Touched = delegate { };
        public Action<Deck> Linked = delegate { };
        public Func<List<PairedDeck>> Paired = () => new List<PairedDeck>();   // the ones set up for Wi-Fi
        public Action<string, string> Moved = delegate { };                    // a deck's id, and its address on the network

        readonly object gate = new object();
        readonly Dictionary<string, Deck> links = new Dictionary<string, Deck>();   // by port, deck or not
        readonly HashSet<string> paused = new HashSet<string>();
        readonly Dictionary<string, DateTime> notBefore = new Dictionary<string, DateTime>();   // when to try a deck on Wi-Fi again

        public void Start() { new Thread(Run) { IsBackground = true, Name = "decks" }.Start(); }

        // The decks connected now, in the order of their ports.
        public List<Deck> Now
        {
            get
            {
                var now = new List<Deck>();
                lock (gate) foreach (Deck d in links.Values) if (d.Port != null) now.Add(d);
                now.Sort((a, b) => a.Name.Length != b.Name.Length ? a.Name.Length - b.Name.Length : string.CompareOrdinal(a.Name, b.Name));
                return now;
            }
        }

        public Deck On(string port) { return port == null ? null : Now.Find(d => d.Port == port); }
        public Deck ById(string id) { return Now.Find(d => d.View.Id == id); }
        public void Refresh() { foreach (Deck d in Now) d.Refresh(); }
        public void Speaking(string id, bool on) { foreach (Deck d in Now) d.Send("SPK\t" + id + "\t" + (on ? "1" : "0")); }

        // Runs something that needs a serial port to itself, such as installing firmware. Other decks carry on.
        public void WithPort(string port, Action action)
        {
            Deck d;
            string also = null;   // it must not come back over Wi-Fi meanwhile
            lock (gate)
            {
                links.TryGetValue(port, out d);
                if (d != null && d.View != null && d.View.Id != null) also = Wifi.Prefix + d.View.Id;
                paused.Add(port);
                if (also != null) paused.Add(also);
            }
            try
            {
                if (d != null) { d.Close(); d.Thread.Join(10000); }
                action();
            }
            finally { lock (gate) { paused.Remove(port); if (also != null) paused.Remove(also); } }
        }

        public WifiStream OpenWifi(string name)
        {
            PairedDeck p = Paired().Find(x => Wifi.Prefix + x.Id == name);
            if (p == null) throw new IOException("this deck is not set up for Wi-Fi");
            return Wifi.Open(p, address => Moved(p.Id, address));
        }

        // The cable comes first: the deck itself has just dropped its link over Wi-Fi.
        public void PluggedIn(Deck deck)
        {
            Deck d;
            lock (gate) links.TryGetValue(Wifi.Prefix + deck.View.Id, out d);
            if (d != null) d.Close();
        }

        // Looks for the decks on Wi-Fi that are not here already.
        void BeginWifi()
        {
            List<Deck> now = Now;
            foreach (PairedDeck p in Paired())
            {
                string name = Wifi.Prefix + p.Id;
                DateTime then;
                lock (gate) if (notBefore.TryGetValue(name, out then) && then > DateTime.UtcNow) continue;
                if (now.Exists(d => d.View.Id == p.Id)) continue;
                lock (gate) notBefore[name] = DateTime.UtcNow.AddSeconds(4);
                Begin(name);
            }
        }

        void Run()
        {
            string before = null;
            var found = new List<string>();
            DateTime changed = DateTime.MinValue;
            while (true)
            {
                try
                {
                    // Asking Windows what each port is takes a moment, so only do it when there may be something new.
                    string[] names = SerialPort.GetPortNames();
                    Array.Sort(names);
                    string all = string.Join(" ", names);
                    if (all != before) { before = all; changed = DateTime.UtcNow; }
                    if ((DateTime.UtcNow - changed).TotalSeconds < 15 || Now.Count == 0) found = Candidates();
                    foreach (string name in found) Begin(name);
                    BeginWifi();
                }
                catch (Exception e) { Log.Write("decks: " + e.Message); }
                Thread.Sleep(2000);
            }
        }

        void Begin(string name)
        {
            Deck d;
            lock (gate)
            {
                if (links.ContainsKey(name) || paused.Contains(name)) return;
                links[name] = d = new Deck(this, name);
                d.Thread = new Thread(() => {
                    try { d.Link(); }
                    catch (WrongKeyException e)
                    {
                        // It was set up with another PC since, or has been reset. Setting it up again here is the cure.
                        Log.Write("deck on Wi-Fi: " + e.Message);
                        lock (gate) notBefore[name] = DateTime.UtcNow.AddMinutes(2);
                    }
                    catch (Exception e) { if (d.Port != null && !d.Stop) Log.Write("deck on " + d.Where + ": " + e.Message); }
                    finally { lock (gate) links.Remove(name); }
                }) { IsBackground = true, Name = "deck " + name };
            }
            d.Thread.Start();
        }

        // USB serial chips used on CYD boards: CH340 and CP210x.
        public static List<string> Candidates()
        {
            var ports = new List<string>();
            try
            {
                using (var search = new ManagementObjectSearcher("SELECT Name, DeviceID FROM Win32_PnPEntity WHERE Name LIKE '%(COM%'"))
                    foreach (ManagementBaseObject d in search.Get())
                    {
                        string id = Convert.ToString(d["DeviceID"]);
                        Match m = Regex.Match(Convert.ToString(d["Name"]), @"\((COM\d+)\)");
                        if (m.Success && (id.Contains("VID_1A86") || id.Contains("VID_10C4"))) ports.Add(m.Groups[1].Value);
                    }
            }
            catch (ManagementException e) { Log.Write("port scan: " + e.Message); }
            return ports;
        }
    }
}
