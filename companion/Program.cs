// Tray app: links the CYD deck (USB serial) to Discord, the current game's volume and the custom tile pages.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Management;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace HoboDeck
{
    static class Log
    {
        static readonly object gate = new object();
        static readonly string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hobodeck.log");

        public static void Write(string text)
        {
            lock (gate)
            {
                try
                {
                    if (File.Exists(path) && new FileInfo(path).Length > 500000) File.Delete(path);
                    File.AppendAllText(path, DateTime.Now.ToString("s") + "  " + text + Environment.NewLine);
                }
                catch (IOException) { }
            }
        }
    }

    static class Text
    {
        // The deck's fonts are ASCII only: strip accents, drop emoji and the rest.
        public static string Ascii(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder();
            foreach (char c in s.Normalize(NormalizationForm.FormKD))
                if (c >= ' ' && c <= '~') sb.Append(c);
            return Regex.Replace(sb.ToString(), " +", " ").Trim();
        }

        public static string Field(string s, int max)
        {
            s = Ascii(s);
            return s.Length > max ? s.Substring(0, max) : s;
        }
    }

    // One deck's screen settings.
    class ScreenSettings
    {
        public int Rotation = 1, Brightness = 100, Gamma;
        public bool Invert = true;
    }

    // Saved next to the exe. Secrets are encrypted for this Windows user (DPAPI).
    class Config
    {
        public string ClientId = "";
        public string SecretEnc, AccessEnc, RefreshEnc;
        public Dictionary<string, int> Volumes = new Dictionary<string, int>();
        public List<string> Games = new List<string>();      // extra exe names to treat as games
        public List<string> NotGames = new List<string>();   // exe names never to treat as games

        public int Rotation = 1;       // 0 portrait, 1 landscape, 2 and 3 the same upside down
        public bool Invert = true;
        public int Brightness = 100;   // percent
        public int Gamma;              // which of the firmware's gamma modes, 0 is the standard one
        public Dictionary<string, ScreenSettings> Screens = new Dictionary<string, ScreenSettings>();   // by deck id; the four above are for the deck in use
        public string SoundOutput = "", SoundAlso = "";   // output device ids for sound tiles: "" is the default one, and none
        public bool CallOn;                               // mix the microphone and sound tiles for calls
        public string CallMic = "";                       // "" is Windows' default
        public int CallMicLevel = 100, CallSoundLevel = 100;
        public bool CallMicMuted, CallSoundsMuted;
        public VoiceBefore CallBefore;                    // Discord's own settings, while they are changed
        public int WhisperVolume = 10; // percent the Whisper button turns everyone down to
        public bool DiscordEnabled = true;
        public string ObsHost = "127.0.0.1:4455", ObsEnc;   // OBS's WebSocket server, and its password
        public string SkipVersion = "";   // a release the user chose to skip, such as v1.8
        public List<TilePage> Pages = new List<TilePage>();

        static readonly string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hobodeck.json");
        readonly object gate = new object();

        public static Config Load()
        {
            bool isNew = !File.Exists(path);
            Config c = !isNew ? new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(path)) ?? new Config() : new Config();
            if (c.Screens == null) c.Screens = new Dictionary<string, ScreenSettings>();
            if (c.Pages == null) c.Pages = new List<TilePage>();
            c.Pages.RemoveAll(p => p == null);
            foreach (TilePage p in c.Pages) p.Normalise();
            c.IsNew = isNew;
            // Without Discord there would be nothing on the deck, so begin with a page of PC readings.
            if (c.Pages.Count == 0 && !c.DiscordShown) c.SetPages(new List<TilePage> { TilesForm.StarterPage() });
            return c;
        }

        [ScriptIgnore] public bool IsNew { get; private set; }   // no settings file yet: the first time on this PC
        [ScriptIgnore] public bool DiscordReady { get { return !string.IsNullOrEmpty(ClientId); } }   // it has been set up
        [ScriptIgnore] public bool DiscordShown { get { return DiscordEnabled && DiscordReady; } }

        // The list is replaced, never changed in place, so readers can keep the one they got.
        public List<TilePage> PagesNow { get { lock (gate) return Pages; } }

        public List<TilePage> PagesCopy() { lock (gate) return Pages.ConvertAll(p => p.Copy()); }

        public void SetPages(List<TilePage> pages)
        {
            lock (gate)
            {
                Pages = pages.ConvertAll(p => { TilePage c = p.Copy(); c.Normalise(); return c; });
                Save();
            }
        }

        public void SetSkipVersion(string tag)
        {
            lock (gate) { SkipVersion = tag ?? ""; Save(); }
        }

        public void SetDiscordEnabled(bool on)
        {
            lock (gate) { DiscordEnabled = on; Save(); }
        }

        void Save() { File.WriteAllText(path, new JavaScriptSerializer().Serialize(this)); }

        [ScriptIgnore] public string ClientSecret { get { return Decrypt(SecretEnc); } }
        [ScriptIgnore] public string ObsPassword { get { return Decrypt(ObsEnc); } }
        [ScriptIgnore] public string AccessToken { get { return Decrypt(AccessEnc); } }
        [ScriptIgnore] public string RefreshToken { get { return Decrypt(RefreshEnc); } }

        public void SetApp(string id, string secret)
        {
            lock (gate)
            {
                ClientId = id;
                DiscordEnabled = true;
                if (secret != "") SecretEnc = Encrypt(secret);
                AccessEnc = RefreshEnc = null;
                Save();
            }
        }

        public void SetObs(string host, string password)
        {
            lock (gate) { ObsHost = host; ObsEnc = password == "" ? null : Encrypt(password); Save(); }
        }

        public void SetTokens(string access, string refresh)
        {
            lock (gate) { AccessEnc = Encrypt(access); RefreshEnc = Encrypt(refresh); Save(); }
        }

        string deckId;   // the deck in use, or null if its firmware is too old to say

        public void SetScreen(int rotation, bool invert, int brightness, int gamma)
        {
            lock (gate)
            {
                Rotation = rotation; Invert = invert; Brightness = brightness; Gamma = gamma;
                RememberScreen();
                Save();
            }
        }

        void RememberScreen()
        {
            if (deckId != null) Screens[deckId] = new ScreenSettings { Rotation = Rotation, Invert = Invert, Brightness = Brightness, Gamma = Gamma };
        }

        // A deck has said hello: CYDDECK, firmware version, id, rotation, invert, brightness, gamma.
        public void UseDeck(string[] hello)
        {
            lock (gate)
            {
                deckId = hello.Length >= 7 && hello[2] != "" ? hello[2] : null;
                if (deckId == null) return;
                ScreenSettings s;
                if (!Screens.TryGetValue(deckId, out s) || s == null)
                {
                    // A deck not seen before keeps what it remembers itself. The very first one takes the
                    // settings saved here before decks had ids.
                    int r, b, g;
                    if (Screens.Count > 0 && int.TryParse(hello[3], out r) && int.TryParse(hello[5], out b) && int.TryParse(hello[6], out g))
                    {
                        Rotation = r & 3; Invert = hello[4] == "1"; Brightness = b; Gamma = g;
                    }
                    RememberScreen();
                }
                else { Rotation = s.Rotation; Invert = s.Invert; Brightness = s.Brightness; Gamma = s.Gamma; }
                Save();
            }
        }

        public void Change(Action<Config> edit) { lock (gate) { edit(this); Save(); } }

        public void SetSounds(string output, string also)
        {
            lock (gate) { SoundOutput = output ?? ""; SoundAlso = also ?? ""; Save(); }
            SoundBoard.Main = SoundOutput;
            SoundBoard.Also = SoundAlso;
        }

        // The deck's CFG command.
        public string ScreenLine()
        {
            return "CFG\t" + Rotation + "\t" + (Invert ? 1 : 0) + "\t" + Brightness + "\t" + Gamma;
        }

        public int SavedVolume(string id)
        {
            lock (gate) { int v; return Volumes.TryGetValue(id, out v) ? v : -1; }
        }

        public void SaveVolume(string id, int volume)
        {
            lock (gate) { Volumes[id] = volume; Save(); }
        }

        public void UpdateIfSaved(string id, int volume)
        {
            lock (gate) { if (Volumes.ContainsKey(id)) { Volumes[id] = volume; Save(); } }
        }

        static string Encrypt(string s)
        {
            return s == null ? null : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
        }

        static string Decrypt(string s)
        {
            return s == null ? null : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser));
        }
    }

    // Finds the deck and keeps it linked.
    class Deck
    {
        public Func<List<string>> Render;
        public Action<string, char> Touched = delegate { };
        public volatile string Port;
        public volatile int Version;   // the linked deck's firmware
        public Action<string[]> Hello = delegate { };   // the deck's introduction, before anything is sent to it
        public Action<int> Linked = delegate { };   // passes the deck's firmware version

        readonly object portGate = new object();
        volatile bool paused;

        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Queue<string> outbox = new Queue<string>();
        volatile bool dirty = true;

        public void Start() { new Thread(Run) { IsBackground = true, Name = "deck" }.Start(); }
        public void Refresh() { dirty = true; wake.Set(); }

        // Runs something that needs the serial port to itself, such as installing firmware.
        public void WithPort(Action action)
        {
            paused = true;
            wake.Set();
            try { lock (portGate) action(); }
            finally { paused = false; }
        }

        public void Speaking(string id, bool on) { Send("SPK\t" + id + "\t" + (on ? "1" : "0")); }

        // For changes too small to need a full redraw.
        public void Send(string line)
        {
            lock (outbox) outbox.Enqueue(line);
            wake.Set();
        }

        void Run()
        {
            while (true)
            {
                foreach (string name in Candidates())
                {
                    if (paused) break;
                    try { lock (portGate) Link(name); }
                    catch (Exception e)
                    {
                        if (Port != null) Log.Write("deck " + name + ": " + e.Message);
                    }
                    Port = null;
                }
                Thread.Sleep(2000);
            }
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

        void Link(string name)
        {
            using (var port = new SerialPort(name, 115200))
            {
                // Both lines low keeps the ESP32 out of reset and bootloader mode.
                port.DtrEnable = port.RtsEnable = false;
                port.WriteTimeout = 2000;
                port.Encoding = Encoding.ASCII;
                port.Open();

                // Only listen until it introduces itself, so other serial boards are never written to.
                var pending = new StringBuilder();
                DateTime lastSeen = DateTime.UtcNow, lastPing = DateTime.MinValue;
                while (!paused)
                {
                    pending.Append(port.ReadExisting());
                    int end;
                    while ((end = pending.ToString().IndexOf('\n')) >= 0)
                    {
                        string line = pending.ToString(0, end).Trim();
                        pending.Remove(0, end + 1);
                        if (line.StartsWith("CYDDECK"))
                        {
                            bool isNew = Port == null;
                            Port = name;
                            int version;
                            string[] hello = line.Split('\t');
                            if (hello.Length < 2 || !int.TryParse(hello[1], out version)) version = 0;
                            Version = version;
                            if (isNew)
                            {
                                Log.Write("deck found on " + name + ", firmware " + version);
                                Hello(hello);
                                Linked(version);
                            }
                            dirty = true;
                        }
                        if (Port == null) continue;
                        lastSeen = DateTime.UtcNow;
                        string[] f = line.Split('\t');
                        if (f[0] == "T" && f.Length == 3 && f[2].Length == 1) Touched(f[1], f[2][0]);
                        else if (f[0] == "W") Touched("whisper", 'w');
                        else if (f[0] == "TAB") Touched("tab", 'n');
                    }
                    if (pending.Length > 4096) pending.Clear();
                    if ((DateTime.UtcNow - lastSeen).TotalSeconds > 5)
                    {
                        if (Port != null) Log.Write("deck on " + name + " stopped answering");
                        return;
                    }

                    if (Port != null)
                    {
                        if (dirty)
                        {
                            dirty = false;
                            lock (outbox) outbox.Clear();    // the full redraw includes who is speaking
                            port.Write(string.Join("\n", Render()) + "\n");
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

    static class Program
    {
        public static int Step(int volume, char action, int max)
        {
            int delta = action == '+' ? 10 : action == '-' ? -10 : 0;
            return Math.Max(0, Math.Min(max, volume + delta));
        }

        [STAThread]
        static void Main(string[] args)
        {
            Bundled.Hook();
            bool first;
            using (var only = new Mutex(true, "HoboDeck", out first))
            {
                // Started as administrator: the copy that asked for it is closing, so wait for it.
                // ...or after an update, when the old copy is closing.
                if (!first && (Array.IndexOf(args, "--elevated") >= 0 || Array.IndexOf(args, "--updated") >= 0))
                    try { first = only.WaitOne(15000); } catch (AbandonedMutexException) { first = true; }
                if (!first) return;
                System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12;
                Application.EnableVisualStyles();
                Application.Run(new Tray(Array.IndexOf(args, "--demo") >= 0, Array.IndexOf(args, "--flash") >= 0));
            }
        }
    }

    class Tray : ApplicationContext
    {
        readonly Config config = Config.Load();
        readonly Discord discord;
        readonly Obs obs;
        readonly CallAudio call;
        readonly Games games;
        readonly Deck deck = new Deck();
        readonly NotifyIcon icon;
        readonly List<Participant> demo;
        readonly Apps apps = new Apps();
        bool demoWhisper, demoMuted;
        readonly Stats stats = new Stats();
        readonly Pinger pinger = new Pinger();
        readonly Extras extras = new Extras();
        volatile string openSub;          // the id of the tile whose submenu is open, or null
        volatile int callPage;            // which people an open call menu shows, when they do not all fit
        volatile int activeTab;            // 0 is the Discord page when that is shown
        bool discordStarted;
        readonly Dictionary<string, KeyValuePair<string, DateTime>> notes = new Dictionary<string, KeyValuePair<string, DateTime>>();

        public Tray(bool demoMode, bool flashNow)
        {
            discord = new Discord(config);
            call = new CallAudio(config, demoMode ? null : discord);
            obs = new Obs(config, () => obsSetup != null || ObsTiles);
            activeTab = FirstTab();
            games = new Games(config);
            if (demoMode) demo = DemoPeople();

            deck.Render = Render;
            deck.Touched = OnTouch;
            discord.Changed += deck.Refresh;
            discord.Changed += call.Follow;
            discord.SpeakingChanged += deck.Speaking;

            var menu = new ContextMenuStrip();
            updateItem = new ToolStripMenuItem { Visible = false, Font = new Font(menu.Font, FontStyle.Bold) };
            updateItem.Click += delegate { if (available != null) OfferUpdate(available); };
            menu.Items.Add(updateItem);
            var deckItem = new ToolStripMenuItem { Enabled = false };
            var discordItem = new ToolStripMenuItem { Enabled = false };
            var gameItem = new ToolStripMenuItem { Enabled = false };
            menu.Items.Add(deckItem);
            menu.Items.Add(discordItem);
            menu.Items.Add(gameItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Tiles...", null, delegate { ShowApp(0); });
            menu.Items.Add("Settings...", null, delegate { ShowApp(1); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { icon.Visible = false; ExitThread(); });
            menu.Opening += delegate {
                deckItem.Text = "Deck: " + DeckStatus();
                discordItem.Text = "Discord: " + DiscordStatus();
                gameItem.Text = "Game: " + GameStatus();
            };

            Theme.Menu(menu);
            icon = new NotifyIcon { Icon = Theme.TrayIcon, Text = "HoboDeck", ContextMenuStrip = menu, Visible = true };
            icon.DoubleClick += delegate { ShowApp(0); };
            icon.BalloonTipClicked += delegate { balloonClick(); };
            SoundBoard.Main = config.SoundOutput ?? "";
            SoundBoard.Also = config.SoundAlso ?? "";
            SoundBoard.Changed = deck.Refresh;
            deck.Hello = hello => {
                config.UseDeck(hello);
                if (gameTab < 0) activeTab = FirstTab();
            };
            deck.Linked = version => {
                if (version < Firmware.Version)
                {
                    balloonClick = () => ShowFlash(version >= UsbUpdate.Since);   // starts at once when there are no buttons to press
                    icon.ShowBalloonTip(10000, "HoboDeck update available", "Click here to update the firmware on your deck.", ToolTipIcon.Info);
                }
            };
            if (flashNow) OnceRunning(() => ShowFlash(true));

            new Thread(PollGame) { IsBackground = true, Name = "game" }.Start();
            new Thread(PollTiles) { IsBackground = true, Name = "tiles" }.Start();
            ThreadPool.QueueUserWorkItem(delegate { adminStart = AdminStart.Enabled; });
            Updater.CleanUp(Application.ExecutablePath);
            ui.CreateControl();
            if (demo == null)
            {
                // A minute after starting, then once a day.
                var daily = new System.Windows.Forms.Timer { Interval = 60000, Enabled = true };
                daily.Tick += delegate { daily.Interval = 24 * 60 * 60 * 1000; CheckForUpdate(false); };
            }
            Log.Write(CpuTemp.IsAdmin ? "running as administrator" : "running without admin rights");
            deck.Start();
            if (demo == null) obs.Start();
            if (demo == null && config.CallOn) CallMixer.Start();
            if (DiscordNeeded) StartDiscord();
            if (demo == null && config.IsNew)
                OnceRunning(() => {
                    balloonClick = () => ShowApp(0);
                    icon.ShowBalloonTip(10000, "HoboDeck is running", "Click here to set up your deck, or double-click this icon any time.", ToolTipIcon.Info);
                });
        }

        protected override void ExitThreadCore()
        {
            try { call.Leave(); }
            catch (Exception e) { Log.Write("leaving: " + e.Message); }
            base.ExitThreadCore();
        }

        void SetCall(bool on)
        {
            call.Set(on);
            if (DiscordNeeded) StartDiscord();
        }

        string DeckStatus() { return deck.Port == null ? "not found" : "connected on " + deck.Port; }
        string DiscordStatus() { return demo == null && !config.DiscordReady ? "not set up (optional)" : !DiscordOn ? "page turned off" : discord.ChannelName ?? discord.Status; }
        string GameStatus() { GameState g = games.Current; return g == null ? "none" : g.Name; }

        void ToggleStartup()
        {
            if (adminStart) { if (AdminStart.Set(false, false)) adminStart = false; }
            else SetStartup(!File.Exists(StartupLink));
        }

        bool DiscordOn { get { return demo != null || config.DiscordShown; } }

        // The page the deck starts on: the one marked in the editor, otherwise the first there is.
        int FirstTab()
        {
            int page = config.PagesNow.FindIndex(p => p.First);
            return page < 0 ? 0 : page + (DiscordOn ? 1 : 0);
        }

        // Whisper and Discord mic tiles work with the Discord page turned off too.
        bool DiscordNeeded
        {
            get { return DiscordOn || (config.DiscordReady && config.CallOn) || (config.DiscordReady && config.PagesNow.Exists(p => p.Has(t => TileKinds.NeedsDiscord(t.Kind)))); }
        }

        bool ObsTiles { get { return config.PagesNow.Exists(p => p.Has(t => t.Kind == "obs")); } }
        string ObsStatus() { return ObsTiles || obsSetup != null ? obs.Status : "no OBS tiles yet"; }

        void StartDiscord()
        {
            if (discordStarted || demo != null) return;
            discordStarted = true;
            discord.Start();
        }

        volatile bool adminStart;

        // Runs code on the tray's own thread, for windows and the menu.
        readonly Control ui = new Control();
        Action balloonClick = delegate { };
        ToolStripMenuItem updateItem;
        Updater.Release available;
        bool updating;

        void CheckForUpdate(bool asked)
        {
            ThreadPool.QueueUserWorkItem(delegate {
                Updater.Release r = null;
                string failed = null;
                try { r = Updater.Check(); }
                catch (Exception e) { failed = e.Message; Log.Write("update check: " + e.Message); }
                ui.BeginInvoke((Action)delegate {
                    if (failed != null)
                    {
                        if (asked) MessageBox.Show("HoboDeck could not reach GitHub to check for updates.\n\n" + failed, "HoboDeck");
                        return;
                    }
                    if (!Updater.IsNewer(r))
                    {
                        if (asked) MessageBox.Show("You have the latest HoboDeck, v" + Updater.Version + ".", "HoboDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    available = r;
                    updateItem.Text = "Update to " + r.Tag + "...";
                    updateItem.Visible = true;
                    if (asked) { OfferUpdate(r); return; }
                    if (r.Tag == config.SkipVersion) return;
                    Log.Write("update available: " + r.Tag);
                    balloonClick = () => OfferUpdate(r);
                    icon.ShowBalloonTip(15000, "HoboDeck " + r.Tag + " is available", "Click here to see what is new and update.", ToolTipIcon.Info);
                });
            });
        }

        void OfferUpdate(Updater.Release r)
        {
            if (updating) return;
            DialogResult answer;
            bool skip;
            using (var f = new UpdateForm(r)) { answer = f.ShowDialog(); skip = f.Skip; }
            if (skip) { config.SetSkipVersion(r.Tag); updateItem.Visible = false; return; }
            if (answer != DialogResult.OK) return;
            updating = true;
            updateItem.Text = "Downloading " + r.Tag + "...";
            updateItem.Enabled = false;
            string exe = Application.ExecutablePath;
            ThreadPool.QueueUserWorkItem(delegate {
                string failed = null;
                try { Updater.Install(r, exe); }
                catch (Exception e) { failed = e.Message; Log.Write("update failed: " + e.Message); }
                ui.BeginInvoke((Action)delegate {
                    if (failed != null)
                    {
                        updating = false;
                        updateItem.Text = "Update to " + r.Tag + "...";
                        updateItem.Enabled = true;
                        if (MessageBox.Show("The update could not be installed:\n\n" + failed + "\n\nOpen the release on GitHub to download it yourself?",
                                            "HoboDeck", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                            try { Process.Start(new ProcessStartInfo(r.Page) { UseShellExecute = true }); } catch (Exception) { }
                        return;
                    }
                    // The new copy waits for this one to close, then takes over (with the same rights, if started as administrator).
                    Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
                    icon.Visible = false;
                    ExitThread();
                });
            });
        }

        void ToggleAdmin()
        {
            if (adminStart)
            {
                // Back to the Startup shortcut. This copy keeps its rights until it next starts.
                if (!AdminStart.Set(false, false)) return;
                adminStart = false;
                SetStartup(true);
                return;
            }
            if (!CpuTemp.DriverInstalled)
            {
                DialogResult r = MessageBox.Show("The CPU temperature needs the free PawnIO driver, which is not installed yet.\n\n" +
                    "Open its download page now? You can carry on here while it downloads.", "HoboDeck",
                    MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
                if (r == DialogResult.Cancel) return;
                if (r == DialogResult.Yes) CpuTemp.OpenDriverPage();
            }
            if (MessageBox.Show("HoboDeck will start as administrator from now on, so it can read the CPU temperature. " +
                                "Windows will ask for permission once, then HoboDeck restarts.\n\n" +
                                "Continue?", "HoboDeck", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            if (!AdminStart.Set(true, !CpuTemp.IsAdmin)) return;
            adminStart = true;
            if (File.Exists(StartupLink)) SetStartup(false);
            if (!CpuTemp.IsAdmin) { icon.Visible = false; ExitThread(); }   // the task starts the new copy
        }

        TilesForm tilesForm;

        // Opens the app window on its Tiles (0) or Settings (1) tab.
        void ShowApp(int tab)
        {
            if (tilesForm != null)
            {
                tilesForm.ShowTab(tab);
                if (tilesForm.WindowState == FormWindowState.Minimized) tilesForm.WindowState = FormWindowState.Normal;
                tilesForm.Activate();
                return;
            }
            var actions = new AppActions {
                DeckStatus = DeckStatus, DiscordStatus = DiscordStatus, ObsStatus = ObsStatus, GameStatus = GameStatus,
                StartsWithWindows = () => adminStart || File.Exists(StartupLink), StartsAsAdmin = () => adminStart,
                ToggleStartup = ToggleStartup, ToggleAdmin = ToggleAdmin,
                ObsSetup = ShowObsSetup, ObsScenes = () => obs.Scenes, ObsInputs = () => obs.Inputs,
                DiscordSetup = ShowSetup, InstallFirmware = () => ShowFlash(false), CheckForUpdate = () => CheckForUpdate(true),
                ScreenChanged = () => deck.Send(config.ScreenLine()),
                TilesSwapped = SwapState,
                SubmenuShown = (page, square) => { openSub = square < 0 ? null : "p" + page + "s" + square; deck.Refresh(); }
            };
            tilesForm = new TilesForm(config, page => {
                if (DiscordNeeded) StartDiscord();
                // Show the page being edited, so changes can be seen on the deck.
                if (page >= 0) activeTab = page + (DiscordOn ? 1 : 0);
                deck.Refresh();
            }, actions, call);
            tilesForm.ShowTab(tab);
            tilesForm.CurrentGame = () => { GameState g = games.Current; return g == null || g.Path == null ? null : Path.GetFileName(g.Path); };
            tilesForm.FormClosed += delegate { tilesForm = null; };
            tilesForm.Show();
            tilesForm.Activate();
        }

        // Two tiles changed places: what they were showing goes with them, as does anything in their submenus.
        void SwapState(string a, string b)
        {
            bool page = !a.Contains("k");
            if (page && (openSub == a || openSub == b)) openSub = null;
            for (int i = -1; i < (page ? 5 : 0); i++)
            {
                string more = i < 0 ? "" : "k" + i;
                extras.Swap(a + more, b + more);
                lock (notes) Extras.Swap(notes, a + more, b + more);
            }
        }

        // What each of a page's six squares holds now, by tile id: p<page>s<square>, then k<button> inside a submenu.
        KeyValuePair<string, TileDef>[] Squares(int index, TilePage page)
        {
            var all = new KeyValuePair<string, TileDef>[6];
            for (int s = 0; s < 6; s++) all[s] = new KeyValuePair<string, TileDef>("p" + index + "s" + s, page.Tiles[s]);
            int opener = Array.FindIndex(all, x => x.Key == openSub);
            if (opener < 0 || !TileKinds.IsMenu(all[opener].Value.Kind)) return all;
            KeyValuePair<string, TileDef> menu = all[opener];
            List<int> slots = Submenu.Slots(opener, menu.Value.Arg, config.Rotation % 2 == 0);
            // People in a call are not tiles of the page's, so their squares are left for CallMenu.
            if (menu.Value.Kind == "callmenu") slots.ForEach(s => all[s] = new KeyValuePair<string, TileDef>("", new TileDef()));
            else for (int k = 0; k < slots.Count; k++) all[slots[k]] = new KeyValuePair<string, TileDef>(menu.Key + "k" + k, menu.Value.Sub[k]);
            return all;
        }

        // The squares of an open call menu: everyone's volume, then the mic and whisper if there is room. A person's
        // tile has their Discord id, so taps and the green speaking border work as on the Discord page.
        List<string> CallMenu(int index, TilePage page)
        {
            var lines = new List<string>();
            int opener = page.Tiles.FindIndex(t => t.Kind == "callmenu" && openSub == "p" + index + "s" + page.Tiles.IndexOf(t));
            string channel = demo != null ? "Demo channel" : discord.ChannelName;
            if (opener < 0 || channel == null) return lines;
            List<int> slots = Submenu.Slots(opener, page.Tiles[opener].Arg, config.Rotation % 2 == 0);
            List<Participant> people = demo ?? discord.People();
            int each = people.Count <= slots.Count ? slots.Count : slots.Count - 1;   // the last square is for More
            int pages = Math.Max(1, (people.Count + each - 1) / each), at = callPage % pages;
            for (int i = 0; i < each && at * each + i < people.Count; i++)
            {
                Participant p = people[at * each + i];
                lines.Add(string.Join("\t", "K", slots[i], p.Id, Text.Field(p.Name, 30), "", "", p.Volume, 0, 0, 5 + (p.Muted ? 2 : 0) + (p.Speaking ? 8 : 0)));
            }
            int last = slots.Count - 1, free = slots.Count - people.Count;
            if (pages > 1) lines.Add(string.Join("\t", "K", slots[last], "callmore", "More", "", (at + 1) + " of " + pages, -1, 5, 0));
            if (free >= 1) lines.Add(CallButton(slots[last], "dmic"));
            if (free >= 2 && (people.Count > 0 || discord.Whispering)) lines.Add(CallButton(slots[last - 1], "whisper"));
            return lines;
        }

        // The custom page on show, or null when that is the Discord page.
        TilePage ActivePage(out int index)
        {
            List<TilePage> pages = config.PagesNow;
            int count = pages.Count + (DiscordOn ? 1 : 0);
            index = -1;
            if (count == 0) return null;
            int tab = activeTab % count;
            index = tab - (DiscordOn ? 1 : 0);
            return index >= 0 ? pages[index] : null;
        }

        // Keeps custom pages current: readings every second, and lit buttons such as the mic.
        void PollTiles()
        {
            while (true)
            {
                Thread.Sleep(1000);
                try
                {
                    int index;
                    TilePage page = ActivePage(out index);
                    if (page == null || deck.Port == null) continue;
                    KeyValuePair<string, TileDef>[] shown = Squares(index, page);
                    stats.WantCpuTemp = Array.Exists(shown, x => x.Value.Kind == "ctemp");
                    if (Array.Exists(shown, x => TileKinds.IsStat(x.Value.Kind))) stats.Sample();
                    if (Array.Exists(shown, x => x.Value.Kind == "net")) extras.Net.Sample();
                    deck.Refresh();
                }
                catch (Exception e) { Log.Write("tiles: " + e.Message); }
            }
        }

        // next (empty), prev, discord, or go|<page name>.
        void GoToPage(string to)
        {
            List<TilePage> pages = config.PagesNow;
            int offset = DiscordOn ? 1 : 0, count = pages.Count + offset, at = activeTab;
            if (count == 0) return;
            if (to == "discord") at = offset == 1 ? 0 : at;
            else if (to.StartsWith("go|"))
            {
                int page = pages.FindIndex(p => p.Name == to.Substring(3));
                if (page >= 0) at = page + offset;
            }
            else at = at % count + (to == "prev" ? count - 1 : 1);
            activeTab = at % count;
            openSub = null;
        }

        void RunTile(string id, char action)
        {
            // Ids name the page and square, so a tap meant for a page that has just changed does nothing.
            Match m = Regex.Match(id, @"^(p(\d+)s(\d))(?:k(\d))?$");
            if (!m.Success) return;
            List<TilePage> pages = config.PagesNow;
            int p = int.Parse(m.Groups[2].Value), s = int.Parse(m.Groups[3].Value);
            if (p >= pages.Count || s > 5) return;
            TileDef t = pages[p].Tiles[s];
            string menu = null;   // the submenu to close afterwards, if it is set to
            if (m.Groups[4].Success)
            {
                int k = int.Parse(m.Groups[4].Value);
                if (t.Kind != "submenu" || k >= t.Sub.Count) return;
                if (Submenu.Closes(t.Arg)) menu = m.Groups[1].Value;
                t = t.Sub[k];
            }
            if (t.Kind == "page") { GoToPage(t.Arg); return; }
            if (TileKinds.IsMenu(t.Kind)) { callPage = 0; openSub = openSub == id ? null : id; return; }
            if (t.Kind == "appvol") { apps.Apply(t.Arg.Split('|')[0], action); return; }
            if (t.Kind == "gamevol") { games.Apply(action); return; }
            if (t.Kind == "callmic" || t.Kind == "callsnd") { call.Tap(t.Kind == "callmic", action); return; }
            if (t.Kind == "obs" && obs.Asks(id, t.Arg)) menu = null;   // stay open for the second tap
            if (t.Kind == "" || t.Kind == "ping" || t.Kind == "fan" || TileKinds.IsStat(t.Kind)) return;
            bool extra = Extras.IsExtra(t.Kind);
            if (extra && !Extras.Tappable(t.Kind)) return;
            Log.Write("tile " + t.Kind);
            if (menu != null && openSub == menu) openSub = null;
            ThreadPool.QueueUserWorkItem(delegate {
                string note;
                try { note = TileKinds.IsDiscord(t.Kind) ? TapDiscord(t.Kind) : extra ? extras.Tap(id, t) : t.Kind == "obs" ? obs.Tap(id, t.Arg) : t.Kind == "calllive" ? TapCall() : TileActions.Run(t); }
                catch (Exception e) { Log.Write("tile " + t.Kind + " failed: " + e.Message); note = "Failed"; }
                lock (notes)
                    if (note != null) notes[menu ?? id] = new KeyValuePair<string, DateTime>(note, DateTime.UtcNow.AddSeconds(2));
                    else notes.Remove(id);   // such as "Tap again", now that it has been
                Thread.Sleep(150);   // give Windows a moment, so a mute shows its new state
                deck.Refresh();
            });
        }

        // On or off; when Discord has been moved off the mix, a tap moves it back instead.
        string TapCall()
        {
            CallAudio.Light light;
            bool fix;
            call.Status(out light, out fix);
            if (fix) { call.Fix(); return "Checking"; }
            SetCall(!config.CallOn);
            return null;
        }

        // Whisper or the Discord mic, from a tile or the Discord page. Returns a short note, or null.
        string TapDiscord(string kind)
        {
            if (kind == "dmic")
            {
                if (demo != null) demoMuted = !demoMuted;
                else if (!discord.ToggleSelfMute()) return "No Discord";
            }
            else if (demo != null) demoWhisper = !demoWhisper;
            else
            {
                if (!discord.Whispering && discord.People().Count == 0) return "Nobody to turn down";
                discord.ToggleWhisper();
            }
            return null;
        }

        void DescribeDiscord(string kind, out string detail, out bool lit)
        {
            if (kind == "dmic")
            {
                bool? muted = demo != null ? demoMuted : discord.SelfMuted;
                lit = muted == true;
                detail = muted == null ? "No Discord" : lit ? "Muted" : "On";
                return;
            }
            lit = demo != null ? demoWhisper : discord.Whispering;
            detail = lit ? "On" : demo == null && discord.ChannelName == null ? "Not in a call" : "Off";
        }

        // Where the extras go on the Discord page: { mic, whisper, app volume }, -1 for no room or not wanted.
        // They take the last free squares, so they stay put as people join. Whisper is the first to give way, as
        // it has a place in the top bar, then the app, then the mic.
        public static int[] CallButtons(int people, bool game, bool mic, bool whisper, bool app)
        {
            int next = game ? 4 : 5, free = people > 5 ? (game ? 0 : 1) : next - people + 1;   // the sixth square is never a person's
            if (people == 0) free = Math.Min(free, next - 2);   // the message has the top row
            mic &= free >= 1;
            app &= free >= (mic ? 2 : 1);
            whisper &= free >= 1 + (mic ? 1 : 0) + (app ? 1 : 0);
            var at = new[] { -1, -1, -1 };
            if (mic) at[0] = next--;
            if (whisper) at[1] = next--;
            if (app) at[2] = next;
            return at;
        }

        // A tile that works like the game's: top half louder, bottom half quieter, hold to mute.
        static string VolumeLine(int slot, string id, string label, AppVolume app, int colour)
        {
            if (app == null) return string.Join("\t", "K", slot, id, Text.Field(label, 30), "", "Not playing", -1, colour, 0);
            return string.Join("\t", "K", slot, id, Text.Field(label, 30), app.Muted ? "MUTE" : app.Volume + "%", "", app.Volume, colour, 0, app.Muted ? 3 : 1);
        }

        string CallButton(int slot, string kind)
        {
            string detail;
            bool lit;
            DescribeDiscord(kind, out detail, out lit);
            return string.Join("\t", "K", slot, kind, TileKinds.DefaultLabel(new TileDef { Kind = kind }), "", detail, -1, TileKinds.DefaultColour(kind), lit ? 1 : 0);
        }

        string TileLine(string id, int slot, TileDef t)
        {
            string value = "", detail = "";
            int bar = -1;
            bool lit = false;
            bool ready = stats.Ready;
            if (t.Kind == "appvol")
            {
                AppVolume app = apps.Find(t.Arg.Split('|')[0]);
                return VolumeLine(slot, id, t.Arg == "" && app != null && string.IsNullOrWhiteSpace(t.Label) ? app.Name : TileKinds.Label(t), app, t.Colour % 6);
            }
            if (t.Kind == "callmic" || t.Kind == "callsnd")
            {
                bool mic = t.Kind == "callmic";
                int level = mic ? CallMixer.MicLevel : CallMixer.SoundLevel;
                bool off = mic ? CallMixer.MicMuted : CallMixer.SoundsMuted;
                // The first number says it is a volume: 1, and 2 while muted, 4 when it goes up to 200%.
                return string.Join("\t", "K", slot, id, Text.Field(TileKinds.Label(t), 30), off ? "MUTE" : level + "%", "", level, t.Colour % 6, 0, 1 + (off ? 2 : 0) + (mic ? 4 : 0));
            }
            if (t.Kind == "gamevol")
            {
                GameState g = games.Current;
                string label = g == null || !string.IsNullOrWhiteSpace(t.Label) ? TileKinds.Label(t) : g.Name;
                if (g == null || g.Volume < 0)
                    return string.Join("\t", "K", slot, id, Text.Field(label, 30), "", g == null ? "No game" : "No sound yet", -1, t.Colour % 6, 0);
                return VolumeLine(slot, id, label, new AppVolume { Volume = g.Volume, Muted = g.Muted }, t.Colour % 6);
            }
            switch (t.Kind)
            {
                case "cpu": value = ready ? Math.Round(stats.Cpu) + "%" : "--"; bar = ready ? (int)Math.Round(stats.Cpu) : 0; break;
                case "gpu": value = ready ? Math.Round(stats.Gpu) + "%" : "--"; bar = ready ? (int)Math.Round(stats.Gpu) : 0; break;
                case "ram":
                    value = ready ? Math.Round(stats.Ram) + "%" : "--";
                    bar = ready ? (int)Math.Round(stats.Ram) : 0;
                    if (ready) detail = Gb(stats.RamUsedGb) + " / " + Math.Round(stats.RamTotalGb) + " GB";
                    break;
                case "ctemp":
                    value = ready && stats.CpuTempC >= 0 ? Math.Round(stats.CpuTempC) + " C" : "--";
                    bar = ready && stats.CpuTempC >= 0 ? (int)Math.Min(100, Math.Round(stats.CpuTempC)) : 0;
                    if (stats.CpuTempC < 0) detail = stats.CpuTempWhy ?? "";
                    break;
                case "gtemp":
                    value = ready && stats.GpuTemp >= 0 ? Math.Round(stats.GpuTemp) + " C" : "--";
                    bar = ready && stats.GpuTemp >= 0 ? (int)Math.Min(100, Math.Round(stats.GpuTemp)) : 0;
                    if (!ready || stats.GpuTemp < 0) detail = ready ? "No reading" : "";
                    break;
                case "vram":
                    value = ready && stats.VramTotalGb > 0 ? Math.Round(stats.Vram) + "%" : "--";
                    bar = ready ? (int)Math.Round(stats.Vram) : 0;
                    if (ready && stats.VramTotalGb > 0) detail = Gb(stats.VramUsedGb) + " / " + Math.Round(stats.VramTotalGb) + " GB";
                    break;
                case "mic":
                case "mute":
                    bool? muted = AudioEndpoint.Muted(t.Kind == "mic");
                    lit = muted == true;
                    detail = muted == null ? (t.Kind == "mic" ? "No mic" : "No output") : muted.Value ? "Muted" : "On";
                    break;
                case "submenu":
                case "callmenu":
                    lit = openSub == id;
                    if (t.Kind == "callmenu" && demo == null && discord.ChannelName == null) detail = "Not in a call";
                    else if (lit) detail = "Tap to close";
                    else if (t.Kind == "callmenu") detail = (demo ?? discord.People()).Count + " in call";
                    break;
                case "calllive": detail = call.Short(out lit); break;
                case "obs": obs.Describe(t.Arg, out detail, out lit); break;
                case "whisper":
                case "dmic":
                    DescribeDiscord(t.Kind, out detail, out lit);
                    break;
                case "keys":
                    if (!string.IsNullOrWhiteSpace(t.Label)) detail = t.Arg;
                    break;
                case "fan":
                    string fanWhy = null;
                    double duty = -1;
                    int split = t.Arg.IndexOf('|');
                    double rpm = split < 0 ? -1 : CpuTemp.Shared.FanRpm(t.Arg.Substring(0, split), out duty, out fanWhy);
                    if (split < 0) { fanWhy = "Choose a fan"; duty = -1; }
                    value = rpm >= 0 ? Math.Round(rpm).ToString() : "--";
                    detail = rpm >= 0 ? "rpm" + (duty >= 0 ? ", " + Math.Round(duty) + "%" : "") : fanWhy ?? "";
                    bar = rpm >= 0 && duty >= 0 ? (int)Math.Round(duty) : -1;
                    break;
                case "ping":
                    string why;
                    long ms = pinger.Latest(t.Arg, out why);
                    value = ms >= 0 ? ms + " ms" : why == null ? "..." : "--";
                    detail = ms >= 0 ? (string.IsNullOrWhiteSpace(t.Label) ? "" : t.Arg.Trim()) : why ?? "";
                    lit = ms < 0 && why != null;   // stands out when the address stops answering
                    break;
            }
            if (Extras.IsExtra(t.Kind))
            {
                TileView v = extras.Describe(id, t);
                value = v.Value;
                detail = v.Detail;
                bar = v.Bar;
                lit = v.Lit;
            }
            KeyValuePair<string, DateTime> note;
            lock (notes)
                if (notes.TryGetValue(id, out note))
                {
                    if (note.Value > DateTime.UtcNow) { detail = note.Key; lit = true; }
                    else notes.Remove(id);
                }
            return string.Join("\t", "K", slot, id, Text.Field(TileKinds.Label(t), 30), Text.Field(value, 14),
                               Text.Field(detail, 22), bar, t.Colour % 6, lit ? 1 : 0);
        }

        static string Gb(double gb) { return gb.ToString(gb < 10 ? "0.0" : "0", CultureInfo.InvariantCulture); }

        // Windows can only be shown once the message loop has started.
        static void OnceRunning(Action action)
        {
            var once = new System.Windows.Forms.Timer { Interval = 300, Enabled = true };
            once.Tick += delegate { once.Dispose(); action(); };
        }

        static string StartupLink
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "HoboDeck.lnk"); }
        }

        static void SetStartup(bool on)
        {
            try
            {
                if (!on) { File.Delete(StartupLink); return; }
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object link = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { StartupLink });
                Type t = link.GetType();
                t.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, link, new object[] { Application.ExecutablePath });
                t.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, link, new object[] { AppDomain.CurrentDomain.BaseDirectory });
                t.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, link, null);
            }
            catch (Exception e)
            {
                Log.Write("startup: " + e);
                MessageBox.Show("Could not change the startup setting.", "HoboDeck");
            }
        }

        FlashForm flash;

        void ShowFlash(bool startNow)
        {
            if (flash != null) { flash.Activate(); return; }
            flash = new FlashForm(deck, startNow);
            flash.FormClosed += delegate { flash = null; };
            flash.Show();
            flash.Activate();
        }

        void PollGame()
        {
            while (true)
            {
                try
                {
                    List<AudioSession> sessions = Audio.Sessions();
                    if (games.Poll(sessions) | apps.Poll(sessions)) deck.Refresh();
                    FollowGame();
                }
                catch (Exception e) { Log.Write("game: " + e.Message); }
                Thread.Sleep(1500);
            }
        }

        // Game profiles: shows a page while one of its games is played, then goes back to the page before.
        string lastGame;
        int tabBeforeGame = -1, gameTab = -1;

        void FollowGame()
        {
            GameState g = games.Current;
            string exe = g == null || g.Path == null ? null : Path.GetFileName(g.Path);
            if (string.Equals(exe, lastGame, StringComparison.OrdinalIgnoreCase)) return;
            lastGame = exe;
            List<TilePage> pages = config.PagesNow;
            int page = exe == null ? -1 : pages.FindIndex(p => p.Plays(exe));
            int offset = DiscordOn ? 1 : 0;
            if (page >= 0)
            {
                if (gameTab < 0) tabBeforeGame = activeTab;
                gameTab = activeTab = page + offset;
                openSub = null;
                Log.Write("game profile: page " + (page + 1));
                deck.Refresh();
            }
            else if (gameTab >= 0)
            {
                // Back where it was, unless the page was changed by hand meanwhile.
                if (activeTab == gameTab) activeTab = tabBeforeGame;
                gameTab = tabBeforeGame = -1;
                deck.Refresh();
            }
        }

        void OnTouch(string id, char action)
        {
            Log.Write("touch " + id + " " + action);
            try
            {
                if (id == "tab")
                {
                    GoToPage("");
                }
                else if (id.StartsWith("p") && id.Contains("s")) RunTile(id, action);
                else if (id == "app") apps.Apply("", action);
                else if (id == "callmore") callPage++;
                else if (TileKinds.IsDiscord(id)) TapDiscord(id);
                else if (id == "game") games.Apply(action);
                else if (demo != null)
                {
                    Participant p = demo.Find(x => x.Id == id);
                    if (p == null) return;
                    p.Volume = Program.Step(p.Volume, action, 200);
                    p.Muted = action == 'm' && !p.Muted;
                }
                else discord.Apply(id, action);
            }
            catch (Exception e) { Log.Write("touch failed: " + e.Message); }
            deck.Refresh();
        }

        List<string> Render()
        {
            List<TilePage> pages = config.PagesNow;
            int count = pages.Count + (DiscordOn ? 1 : 0);
            if (count == 0)
                return new List<string> { config.ScreenLine(), "BEGIN\tHoboDeck\tAdd tiles in the HoboDeck app\t0\t\tD", "END" };
            int index;
            TilePage page = ActivePage(out index);
            string tab = count < 2 ? "" : Text.Field(page == null ? "Discord" : page.Name, 22);
            if (page != null)
            {
                var custom = new List<string> { config.ScreenLine(), "BEGIN\t\t\t0\t" + tab + "\tC" };
                KeyValuePair<string, TileDef>[] shown = Squares(index, page);
                for (int s = 0; s < 6; s++)
                    if (shown[s].Value.Kind != "") custom.Add(TileLine(shown[s].Key, s, shown[s].Value));
                custom.AddRange(CallMenu(index, page));
                custom.Add("END");
                return custom;
            }
            string channel = demo != null ? "Demo channel" : discord.ChannelName;
            string message = channel != null ? "Nobody else is here yet" : discord.Status;
            bool whisper = demo != null ? demoWhisper : discord.Whispering;
            var lines = new List<string> { config.ScreenLine(),
                "BEGIN\t" + Text.Field(channel ?? "Discord", 46) + "\t" + Text.Field(message, 44) + "\t" + (whisper ? 1 : 0) + "\t" + tab + "\tD" };
            List<Participant> people = demo ?? discord.People();
            foreach (Participant p in people)
                lines.Add(string.Join("\t", "U", p.Id, Text.Field(p.Name, 30), p.Volume, p.Muted ? 1 : 0, p.Speaking ? 1 : 0));
            GameState g = games.Current;
            if (g != null) lines.Add(string.Join("\t", "G", Text.Field(g.Name, 30), g.Volume, g.Muted ? 1 : 0));
            AppVolume playing = apps.Find("");
            int[] at = CallButtons(people.Count, g != null, channel != null, channel != null && (people.Count > 0 || whisper), playing != null);
            if (at[0] >= 0) lines.Add(CallButton(at[0], "dmic"));
            if (at[1] >= 0) lines.Add(CallButton(at[1], "whisper"));
            if (at[2] >= 0) lines.Add(VolumeLine(at[2], "app", playing.Name, playing, 4));
            lines.Add("END");
            return lines;
        }

        static List<Participant> DemoPeople()
        {
            return new List<Participant> {
                new Participant { Id = "1", Name = "Alex", Volume = 100 },
                new Participant { Id = "2", Name = "Sam", Volume = 140, Speaking = true },
                new Participant { Id = "3", Name = "A very long nickname", Volume = 60 },
                new Participant { Id = "4", Name = "Jo", Volume = 80, Muted = true },
                new Participant { Id = "5", Name = "MusicBot", Volume = 20 },
                new Participant { Id = "6", Name = "Page two", Volume = 200 },
            };
        }

        Form setup;

        Form obsSetup;

        void ShowObsSetup()
        {
            if (obsSetup != null) { obsSetup.Activate(); return; }
            obsSetup = new Form {
                Text = "HoboDeck - OBS setup", ClientSize = new Size(470, 292), FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterScreen,
                Font = new Font("Segoe UI", 9f), TopMost = true
            };
            var help = new Label {
                Location = new Point(16, 14), Size = new Size(440, 100),
                Text = "Needs OBS Studio 28 or later. No plugin is needed.\r\n\r\n" +
                       "1.  In OBS, open Tools > WebSocket Server Settings.\r\n" +
                       "2.  Tick Enable WebSocket server, then click Apply.\r\n" +
                       "3.  Click Show Connect Info, and copy the Server Password into here."
            };
            var passLabel = new Label { Location = new Point(16, 127), AutoSize = true, Text = "Password" };
            var pass = new TextBox { Location = new Point(120, 124), Width = 330, UseSystemPasswordChar = true };
            var note = new Label {
                Location = new Point(117, 152), Size = new Size(340, 20), ForeColor = SystemColors.GrayText,
                Text = config.ObsEnc == null ? "Stored encrypted on this PC. Leave blank if OBS has none." : "Already saved. Leave blank to keep it."
            };
            var hostLabel = new Label { Location = new Point(16, 185), AutoSize = true, Text = "Address" };
            var host = new TextBox { Location = new Point(120, 182), Width = 330, Text = config.ObsHost };
            var state = new Label { Location = new Point(16, 252), Size = new Size(210, 20), AutoEllipsis = true };
            var ok = new Button { Location = new Point(242, 246), Size = new Size(100, 30), Text = "Connect" };
            var close = new Button { Location = new Point(350, 246), Size = new Size(100, 30), Text = "Close", DialogResult = DialogResult.Cancel };
            close.Click += delegate { obsSetup.Close(); };
            ok.Click += delegate {
                Uri uri;
                string where = host.Text.Trim();
                if (!Regex.IsMatch(where, @"^[^/\s]+:\d{1,5}$") || !Uri.TryCreate("ws://" + where, UriKind.Absolute, out uri))
                {
                    note.Text = "The address is like 127.0.0.1:4455.";
                    return;
                }
                // A saved password is only for the address it was given for.
                config.SetObs(where, pass.Text != "" ? pass.Text : where == config.ObsHost ? config.ObsPassword ?? "" : "");
                obs.Reconnect();
            };
            var timer = new System.Windows.Forms.Timer { Interval = 300, Enabled = true };
            timer.Tick += delegate { string s = "OBS: " + obs.Status; if (state.Text != s) state.Text = s; };
            obsSetup.AcceptButton = ok;
            obsSetup.CancelButton = close;
            obsSetup.Controls.AddRange(new Control[] { help, passLabel, pass, note, hostLabel, host, state, ok, close });
            Theme.Apply(obsSetup, "OBS setup", "Stream, record and switch scenes from your deck");
            obsSetup.FormClosed += delegate { timer.Dispose(); obsSetup = null; };
            obsSetup.Show();
            obsSetup.Activate();
        }

        void ShowSetup()
        {
            if (setup != null) { setup.Activate(); return; }
            setup = new Form {
                Text = "HoboDeck - Discord setup", ClientSize = new Size(470, 330), FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterScreen,
                Font = new Font("Segoe UI", 9f), TopMost = true
            };
            var help = new Label {
                Location = new Point(16, 14), Size = new Size(440, 130),
                Text = "Discord only lets an app registered to you change volumes.\r\n\r\n" +
                       "1.  Open the Developer Portal and click New Application (any name).\r\n" +
                       "2.  On its OAuth2 page, add the redirect  http://localhost  and save.\r\n" +
                       "3.  Copy the Client ID and Client Secret from that page into here.\r\n" +
                       "4.  Click Connect, then Authorise in the Discord window."
            };
            var link = new LinkLabel { Location = new Point(16, 146), AutoSize = true, Text = "Open the Discord Developer Portal" };
            link.LinkClicked += delegate { System.Diagnostics.Process.Start("https://discord.com/developers/applications"); };
            var idLabel = new Label { Location = new Point(16, 184), AutoSize = true, Text = "Client ID" };
            var id = new TextBox { Location = new Point(120, 181), Width = 330, Text = config.ClientId };
            var secretLabel = new Label { Location = new Point(16, 217), AutoSize = true, Text = "Client Secret" };
            var secret = new TextBox { Location = new Point(120, 214), Width = 330, UseSystemPasswordChar = true };
            var note = new Label {
                Location = new Point(117, 242), Size = new Size(340, 34), ForeColor = SystemColors.GrayText,
                Text = config.SecretEnc == null ? "Stored encrypted on this PC." : "Already saved. Leave blank to keep it."
            };
            var ok = new Button { Location = new Point(350, 284), Size = new Size(100, 30), Text = "Connect" };
            ok.Click += delegate {
                string clientId = id.Text.Trim(), key = secret.Text.Trim();
                if (!Regex.IsMatch(clientId, @"^\d{15,22}$")) { note.Text = "The Client ID is a long number."; return; }
                if (key == "" && config.SecretEnc == null) { note.Text = "The Client Secret is needed too."; return; }
                config.SetApp(clientId, key);
                setup.Close();
                activeTab = 0;   // the Discord page, to see it connect
                StartDiscord();
                if (tilesForm != null) tilesForm.ShowDiscord();
                deck.Refresh();
                discord.Reauthorise();
            };
            setup.AcceptButton = ok;
            setup.Controls.AddRange(new Control[] { help, link, idLabel, id, secretLabel, secret, note, ok });
            Theme.Apply(setup, "Discord setup", "Let HoboDeck set call volumes in your Discord app");
            setup.FormClosed += delegate { setup = null; };
            setup.Show();
            setup.Activate();
        }
    }
}
