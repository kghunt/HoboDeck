// Tray app: links the CYD deck (USB serial) to Discord, the current game's volume and the custom tile pages.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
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

    // One deck's own settings.
    class ScreenSettings
    {
        public int Rotation = 1, Brightness = 100, Gamma;
        public int VolumeStyle;            // how its volume tiles work, as the firmware's volumeMode
        public bool Invert = true;
        public string Name = "";           // what the user calls it
        public string Start = "";          // the page it starts on: discord, go|<page name>, or empty for the usual one
        public bool FollowApps = true;     // change page to suit the app or game in use
        public string Offline = "";        // what it does without a PC: nothing, OfflineMode.Clock, or go|<page name>
        public bool OfflineStay = true;    // and keep the screen on
        public string Profile = "";        // which set of pages is its own
        public string WifiEnc, WifiAddress;   // the key shared with it for Wi-Fi, if that is set up, and where it was last

        public ScreenSettings Copy() { return (ScreenSettings)MemberwiseClone(); }
    }

    // One deck's set of pages. The pages themselves are in Config.Pages, each with its profile's name. The names are
    // only used in the file: people choose a deck, not a profile.
    class DeckProfile
    {
        public string Name = "Default";
        public bool Discord = true;        // shows its Discord page. That page's own Hidden decides; this is for versions before 1.43
    }

    // What one deck can show: its own pages, by their place in the whole list, without its Discord page if that is hidden.
    class DeckPages
    {
        public List<TilePage> All;
        public List<int> At = new List<int>();
        public int Count { get { return At.Count; } }
        public int Discord { get { return Find(p => p.Discord); } }
        public TilePage this[int i] { get { return All[At[i]]; } }
        public int Find(Predicate<TilePage> test) { return At.FindIndex(i => test(All[i])); }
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
        public Dictionary<string, ScreenSettings> Screens = new Dictionary<string, ScreenSettings>();   // by deck id; the four above are for a new or old one
        public string SoundOutput = "", SoundAlso = "";   // output device ids for sound tiles: "" is the default one, and none
        public bool CallOn;                               // mix the microphone and sound tiles for calls
        public string CallMic = "";                       // "" is Windows' default
        public int CallMicLevel = 100, CallSoundLevel = 100;
        public bool CallMicMuted, CallSoundsMuted;
        public VoiceBefore CallBefore;                    // Discord's own settings, while they are changed
        public int WhisperVolume = 10; // percent the Whisper button turns everyone down to
        public bool DiscordEnabled = true;
        public string ObsHost = "127.0.0.1:4455", ObsEnc;   // OBS's WebSocket server, and its password
        public string HaHost = "", HaEnc;                   // Home Assistant's address, and the access token
        public bool ScriptsOn;                              // let other devices fill in tiles, with this key
        public string ScriptsKeyEnc;
        public string TwitchId = "", TwitchAccessEnc, TwitchRefreshEnc;
        public string CalendarEnc;                          // calendar addresses, one to a line; anyone with one can read the calendar
        public List<string> EpicPlayed = new List<string>();   // ids of Epic games, the last one played first
        public List<SavedPack> Packs = new List<SavedPack>();      // replaced, never changed in place
        public List<AlertRule> Alerts = new List<AlertRule>();     // replaced, never changed in place
        public List<LightBox> LightBoxes = new List<LightBox>();   // replaced, never changed in place
        public string SkipVersion = "";   // a release the user chose to skip, such as v1.8
        public List<DeckProfile> Profiles = new List<DeckProfile>();
        public List<TilePage> Pages = new List<TilePage>();   // of every deck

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
            if (c.EpicPlayed == null) c.EpicPlayed = new List<string>();
            if (c.Packs == null) c.Packs = new List<SavedPack>();
            c.Packs.RemoveAll(p => p == null || string.IsNullOrEmpty(p.Id) || p.Json == null);
            if (c.Alerts == null) c.Alerts = new List<AlertRule>();
            c.Alerts.RemoveAll(r => r == null || Array.IndexOf(HoboDeck.Alerts.Kinds, r.Kind) < 0);
            foreach (AlertRule r in c.Alerts) r.Normalise();
            if (c.LightBoxes == null) c.LightBoxes = new List<LightBox>();
            c.LightBoxes.RemoveAll(b => b == null || string.IsNullOrEmpty(b.Id));
            if (c.Profiles == null) c.Profiles = new List<DeckProfile>();
            c.Profiles.RemoveAll(p => p == null || string.IsNullOrWhiteSpace(p.Name));
            if (c.Profiles.Count == 0) c.Profiles.Add(new DeckProfile { Discord = c.DiscordEnabled });   // from before there were profiles
            foreach (TilePage p in c.Pages) if (!c.Profiles.Exists(x => x.Name == p.Profile)) p.Profile = c.Profiles[0].Name;
            c.IsNew = isNew;
            c.AddDiscordPages();
            // Without Discord there would be nothing on the deck, so begin with a page of PC readings.
            if (!c.Pages.Exists(p => !p.Hidden && (!p.Discord || c.DiscordReady))) c.SetPages(c.Profiles[0].Name, new List<TilePage> { TilesForm.StarterPage() });
            return c;
        }

        [ScriptIgnore] public bool IsNew { get; private set; }   // no settings file yet: the first time on this PC
        [ScriptIgnore] public bool DiscordReady { get { return !string.IsNullOrEmpty(ClientId); } }   // it has been set up
        [ScriptIgnore] public bool DiscordShown { get { lock (gate) return DiscordReady && Pages.Exists(p => p.Discord && !p.Hidden); } }   // on any deck

        // Once Discord is set up every deck has a page for it, first in its list until it is moved.
        public void AddDiscordPages()
        {
            lock (gate)
            {
                if (!DiscordReady) return;   // one from before stays in the file, and is left out everywhere
                foreach (DeckProfile p in Profiles)
                {
                    if (Pages.Exists(x => x.Discord && x.Profile == p.Name)) continue;
                    TilePage d = TilePage.ForDiscord();
                    d.Hidden = !p.Discord;
                    List<TilePage> its = PagesCopy(p.Name);
                    its.Insert(0, d);
                    Put(p.Name, its);
                }
            }
        }

        public List<string> EpicNow { get { lock (gate) return new List<string>(EpicPlayed); } }
        public void PlayedEpic(string id)
        {
            lock (gate)
            {
                if (EpicPlayed.Count > 0 && EpicPlayed[0] == id) return;
                EpicPlayed.Remove(id);
                EpicPlayed.Insert(0, id);
                if (EpicPlayed.Count > 20) EpicPlayed.RemoveRange(20, EpicPlayed.Count - 20);
                Save();
            }
        }

        // The list is replaced, never changed in place, so readers can keep the one they got.
        public List<AlertRule> AlertsNow { get { lock (gate) return Alerts; } }
        public void SetAlerts(List<AlertRule> rules) { lock (gate) { Alerts = rules.ConvertAll(r => { AlertRule c = r.Copy(); c.Normalise(); return c; }); Save(); } }

        public List<TilePage> PagesNow { get { lock (gate) return Pages; } }

        public List<TilePage> PagesCopy(string profile) { lock (gate) return Pages.FindAll(p => Has(profile, p)).ConvertAll(p => p.Copy()); }

        bool Has(string profile, TilePage p) { return p.Profile == profile && (!p.Discord || DiscordReady); }

        // Pages keep their places in the whole list, as the tiles' ids on the deck are made from those.
        public void SetPages(string profile, List<TilePage> pages) { lock (gate) { Put(profile, pages); Save(); } }

        // The Discord page stays whatever the list says, and there is never a second one.
        void Put(string profile, List<TilePage> pages)
        {
            List<TilePage> now = pages.ConvertAll(p => { TilePage c = p.Copy(); c.Normalise(); c.Profile = profile; return c; });
            TilePage had = Pages.Find(p => p.Discord && p.Profile == profile), its = now.Find(p => p.Discord);
            now.RemoveAll(p => p.Discord && p != its);
            if (its == null && had != null) now.Insert(0, its = had);
            DeckProfile owner = Profiles.Find(p => p.Name == profile);
            if (its != null && owner != null) owner.Discord = !its.Hidden;
            var fresh = new Queue<TilePage>(now);
            var all = new List<TilePage>();
            foreach (TilePage p in Pages)
                if (p.Profile != profile) all.Add(p);
                else if (fresh.Count > 0) all.Add(fresh.Dequeue());
            all.AddRange(fresh);
            Pages = all;
        }

        // Where a profile's page is in the whole list, or -1.
        public int PlaceOf(string profile, int page)
        {
            lock (gate)
            {
                for (int i = 0; i < Pages.Count; i++) if (Has(profile, Pages[i]) && page-- == 0) return i;
                return -1;
            }
        }

        // Every deck that has been plugged in, with the name the user gave it.
        public List<DeckInfo> KnownDecks()
        {
            var all = new List<DeckInfo>();
            lock (gate) foreach (KeyValuePair<string, ScreenSettings> s in Screens) if (s.Value != null) all.Add(new DeckInfo { Id = s.Key, Name = s.Value.Name });
            return all;
        }

        // The decks that start on a page, or show it without a PC, follow its new name. Both are as go|<page name>.
        public void PageRenamed(string profile, string was, string now)
        {
            lock (gate)
            {
                foreach (string id in new List<string>(Screens.Keys))
                {
                    ScreenSettings s = Screens[id];
                    if (s == null || ProfileOf(id) != profile || (s.Start != was && s.Offline != was)) continue;
                    s = s.Copy();
                    if (s.Start == was) s.Start = now;
                    if (s.Offline == was) s.Offline = now;
                    Screens[id] = s;
                }
                Save();
            }
        }

        // The tiles of the page a deck shows without a PC, or null for only a clock.
        public List<TileDef> OfflineTiles(string id, string choice)
        {
            if (choice == null || !choice.StartsWith("go|")) return null;
            lock (gate)
            {
                string its = ProfileOf(id);
                TilePage p = Pages.Find(x => x.Profile == its && !x.Discord && x.Name == choice.Substring(3));
                return p == null ? null : p.Tiles;
            }
        }

        // Unlike ChangeDeck, this leaves the settings a new deck starts with alone.
        public void RenameDeck(string id, string name)
        {
            lock (gate)
            {
                ScreenSettings s;
                if (id == null || !Screens.TryGetValue(id, out s) || s == null) return;
                s = s.Copy();
                s.Name = name;
                Screens[id] = s;
                Save();
            }
        }

        // Forgets a deck: its settings, its Wi-Fi key, and its pages unless another deck uses them too. The last one always stays.
        public bool RemoveDeck(string id)
        {
            lock (gate)
            {
                if (id == null || !Screens.ContainsKey(id) || Screens.Count < 2) return false;
                string its = ProfileOf(id);
                Screens.Remove(id);
                foreach (string other in Screens.Keys) if (ProfileOf(other) == its) { Save(); return true; }
                Pages = Pages.FindAll(p => p.Profile != its);
                Profiles.RemoveAll(p => p.Name == its);
                Save();
                return true;
            }
        }

        DeckProfile Profile(string name) { return Profiles.Find(p => p.Name == name) ?? Profiles[0]; }

        // The set of pages a deck has. One too old to say which it is shares the first deck's.
        public string ProfileOf(string id) { lock (gate) return Profile(ScreenOf(id).Profile).Name; }

        public DeckPages PagesOf(string id, bool alwaysDiscord)
        {
            lock (gate)
            {
                DeckProfile p = Profile(ScreenOf(id).Profile);
                var d = new DeckPages { All = Pages };
                for (int i = 0; i < Pages.Count; i++) if (Pages[i].Profile == p.Name && (!Pages[i].Discord || alwaysDiscord || (DiscordReady && !Pages[i].Hidden))) d.At.Add(i);
                if (alwaysDiscord && d.Discord < 0)
                {
                    // Only for show, so it goes after everybody's and is never saved.
                    d.All = new List<TilePage>(Pages) { TilePage.ForDiscord() };
                    d.At.Insert(0, Pages.Count);
                }
                return d;
            }
        }

        public bool DiscordIn(string profile) { lock (gate) return DiscordReady && Pages.Exists(p => p.Discord && !p.Hidden && p.Profile == profile); }

        public void SetDiscord(string profile, bool on)
        {
            lock (gate)
            {
                Profile(profile).Discord = on;
                if (DiscordReady) AddDiscordPages();
                Pages = Pages.ConvertAll(p => { if (!p.Discord || p.Profile != profile) return p; TilePage c = p.Copy(); c.Hidden = !on; return c; });
                Save();
            }
        }

        public void SetSkipVersion(string tag)
        {
            lock (gate) { SkipVersion = tag ?? ""; Save(); }
        }

        // Gives a deck pages of its own: the ones already here for the first deck, and a copy of those for any other.
        void OwnPages(string id, ScreenSettings s)
        {
            if (Profiles.Exists(p => p.Name == s.Profile)) return;
            DeckProfile first = Profiles[0];
            bool taken = false;
            foreach (ScreenSettings other in Screens.Values) if (other != null && other.Profile == first.Name) taken = true;
            s.Profile = taken ? id : first.Name;
            if (!taken) return;
            Profiles.Add(new DeckProfile { Name = id, Discord = first.Discord });
            SetPages(id, PagesCopy(first.Name));
        }

        void Save()
        {
            if (Profiles.Count > 0) DiscordEnabled = Profiles.Exists(p => p.Discord);   // for versions without profiles
            File.WriteAllText(path, new JavaScriptSerializer().Serialize(this));
        }

        [ScriptIgnore] public string ClientSecret { get { return Decrypt(SecretEnc); } }
        [ScriptIgnore] public string ObsPassword { get { return Decrypt(ObsEnc); } }
        [ScriptIgnore] public string HaToken { get { return Decrypt(HaEnc); } }
        [ScriptIgnore] public string ScriptsKey { get { return Decrypt(ScriptsKeyEnc); } }
        [ScriptIgnore] public string TwitchAccess { get { return Decrypt(TwitchAccessEnc); } }
        [ScriptIgnore] public string TwitchRefresh { get { return Decrypt(TwitchRefreshEnc); } }
        [ScriptIgnore] public string Calendars { get { return Decrypt(CalendarEnc) ?? ""; } }
        [ScriptIgnore] public string AccessToken { get { return Decrypt(AccessEnc); } }
        [ScriptIgnore] public string RefreshToken { get { return Decrypt(RefreshEnc); } }

        public void SetApp(string id, string secret)
        {
            lock (gate)
            {
                ClientId = id;
                if (!Profiles.Exists(p => p.Discord)) SetDiscord(Profiles[0].Name, true);
                AddDiscordPages();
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

        // A deck's own settings. One whose firmware is too old to have an id shares the four above.
        public ScreenSettings ScreenOf(string id)
        {
            lock (gate)
            {
                ScreenSettings s;
                return id != null && Screens.TryGetValue(id, out s) && s != null ? s.Copy() : new ScreenSettings { Rotation = Rotation, Invert = Invert, Brightness = Brightness, Gamma = Gamma };
            }
        }

        public void ChangeDeck(string id, Action<ScreenSettings> edit)
        {
            lock (gate)
            {
                ScreenSettings s = ScreenOf(id);
                edit(s);
                if (id != null) Screens[id] = s;
                Rotation = s.Rotation; Invert = s.Invert; Brightness = s.Brightness; Gamma = s.Gamma;
                Save();
            }
        }

        // A deck has said hello: CYDDECK, firmware version, id, rotation, invert, brightness, gamma. Returns its id, if it has one.
        public string UseDeck(string[] hello)
        {
            string id = hello.Length >= 7 && hello[2] != "" ? hello[2] : null;
            lock (gate)
            {
                ScreenSettings s;
                if (id == null) return id;
                if (Screens.TryGetValue(id, out s) && s != null)
                {
                    string had = s.Profile;
                    OwnPages(id, s);
                    if (s.Profile != had) Save();
                    return id;
                }
                // A deck not seen before keeps what it remembers itself. The very first one takes the
                // settings saved here before decks had ids.
                s = ScreenOf(null);
                int r, b, g;
                if (Screens.Count > 0 && int.TryParse(hello[3], out r) && int.TryParse(hello[5], out b) && int.TryParse(hello[6], out g))
                    s = new ScreenSettings { Rotation = r & 3, Invert = hello[4] == "1", Brightness = b, Gamma = g };
                s.Profile = "";
                Screens[id] = s;
                OwnPages(id, s);
                Save();
                return id;
            }
        }

        public void Change(Action<Config> edit) { lock (gate) { edit(this); Save(); } }

        public void SetSounds(string output, string also)
        {
            lock (gate) { SoundOutput = output ?? ""; SoundAlso = also ?? ""; Save(); }
            SoundBoard.Main = SoundOutput;
            SoundBoard.Also = SoundAlso;
        }

        // The decks set up for Wi-Fi with this PC.
        public List<PairedDeck> Paired()
        {
            var list = new List<PairedDeck>();
            lock (gate)
                foreach (KeyValuePair<string, ScreenSettings> s in Screens)
                    if (s.Value != null && s.Value.WifiEnc != null)
                        try { list.Add(new PairedDeck { Id = s.Key, Address = s.Value.WifiAddress, Key = Convert.FromBase64String(Decrypt(s.Value.WifiEnc)) }); }
                        catch (Exception e) { if (!(e is CryptographicException || e is FormatException)) throw; }   // the file came from another PC or user
            return list;
        }

        public void DeckMoved(string id, string address)
        {
            lock (gate)
            {
                ScreenSettings s;
                if (id == null || !Screens.TryGetValue(id, out s) || s == null || s.WifiEnc == null || s.WifiAddress == address) return;
                s.WifiAddress = address;
                Save();
            }
        }

        // The CFG command for a deck.
        public string ScreenLine(string id)
        {
            ScreenSettings s = ScreenOf(id);
            return "CFG\t" + s.Rotation + "\t" + (s.Invert ? 1 : 0) + "\t" + s.Brightness + "\t" + s.Gamma + "\t" + s.VolumeStyle;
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

        public static string Encrypt(string s)
        {
            return s == null ? null : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
        }

        public static string Decrypt(string s)
        {
            return s == null ? null : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser));
        }
    }

    static class Program
    {
        // What a volume can be told: + or - for a step, m to mute, or from one of the deck's sliders the level itself.
        const char ToLevel = '\u1000';

        // The action in a deck's message, such as + or =45. '\0' if it is not one.
        public static char ActionIn(string s)
        {
            int level;
            if (s.Length == 1) return s[0];
            return s.StartsWith("=") && int.TryParse(s.Substring(1), out level) && level >= 0 && level <= 200 ? (char)(ToLevel + level) : '\0';
        }

        public static bool IsLevel(char action) { return action >= ToLevel && action <= ToLevel + 200; }
        public static bool IsVolume(char action) { return action == '+' || action == '-' || action == 'm' || IsLevel(action); }

        public static int Step(int volume, char action, int max)
        {
            if (IsLevel(action)) return Math.Min(max, action - ToLevel);
            int delta = action == '+' ? 10 : action == '-' ? -10 : 0;
            return Math.Max(0, Math.Min(max, volume + delta));
        }

        [STAThread]
        static void Main(string[] args)
        {
            Libraries.Hook();
            if (Array.IndexOf(args, "--tile") >= 0) { Environment.Exit(Push.RunTile(args)); return; }   // a script has a tile to fill in
            if (Array.IndexOf(args, "--alert") >= 0) { Environment.Exit(Push.Run(args)); return; }   // another program has something to say
            // The installer calls these.
            if (Array.IndexOf(args, "--quit") >= 0) { Copies.Quit(); return; }
            if (Array.IndexOf(args, "--uninstall") >= 0) { Setup.Remove(); return; }
            bool first, installed = Array.IndexOf(args, "--installed") >= 0;
            using (Mutex only = Copies.Only(out first))
            {
                // Started as administrator: the copy that asked for it is closing, so wait for it.
                // ...or after an update, when the old copy is closing.
                if (!first && only != null && (Array.IndexOf(args, "--elevated") >= 0 || Array.IndexOf(args, "--updated") >= 0))
                    try { first = only.WaitOne(15000); } catch (AbandonedMutexException) { first = true; }
                if (!first && installed) { Application.EnableVisualStyles(); first = Setup.WaitForOther(only); }
                else if (!first) { Copies.Show(); return; }   // opens the window of the one that is running
                if (!first) return;
                System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12;
                Application.EnableVisualStyles();
                if (installed && !Setup.MoveIn()) return;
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
        readonly Decks decks = new Decks();
        readonly Dictionary<string, DeckView> views = new Dictionary<string, DeckView>();   // by deck id
        readonly Services services;
        readonly NotifyIcon icon;
        readonly List<Participant> demo;
        readonly Apps apps = new Apps();
        bool demoWhisper, demoMuted;
        readonly Stats stats = new Stats();
        readonly Pinger pinger = new Pinger();
        readonly Extras extras = new Extras();
        readonly Alerts alerts = new Alerts();
        readonly SelfActing self = new SelfActing();
        volatile string chosenId;         // the deck being set up in the app window
        bool discordStarted;
        // What a hold or double tap has just done, by the tile it was on, which shows it for a moment.
        class Flash { public TileDef Tile; public string Id; public DateTime Until; }
        readonly Dictionary<string, Flash> flashes = new Dictionary<string, Flash>();
        const int FlashMs = 1500;
        readonly Dictionary<string, KeyValuePair<string, DateTime>> notes = new Dictionary<string, KeyValuePair<string, DateTime>>();

        public Tray(bool demoMode, bool flashNow)
        {
            discord = new Discord(config);
            call = new CallAudio(config, demoMode ? null : discord);
            obs = new Obs(config, () => obsSetup != null || ObsTiles);
            services = new Services(config);
            games = new Games(config);
            if (demoMode) demo = DemoPeople();

            alerts.Changed = decks.Refresh;
            alerts.Cpu = () => stats.CpuTempC;
            alerts.Gpu = () => stats.GpuTemp;
            alerts.Holds = arg => Holds(new TileDef { Kind = "smart", Arg = arg }, false);
            alerts.Events = services.Calendar.Coming;
            alerts.Stream = obs.Live;
            discord.WantsCall = () => config.PagesNow.Exists(p => p.Has(t => t.Kind == "dcall" && DiscordCall.Extra(t.Arg)));
            discord.WantsNotes = () => config.AlertsNow.Exists(r => r.On && r.Kind == "dm");
            discord.Notified += n => alerts.Message(config.AlertsNow, n);
            decks.Render = Render;
            decks.Touched = OnTouch;
            decks.Paired = config.Paired;
            decks.Moved = config.DeckMoved;
            discord.Changed += decks.Refresh;
            discord.Changed += call.Follow;
            discord.SpeakingChanged += decks.Speaking;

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
            menu.Items.Add("Alerts...", null, delegate { ShowApp(5); });
            menu.Items.Add("Settings...", null, delegate { ShowApp(1); });
            menu.Items.Add("Help...", null, delegate { ShowApp(4); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { Leave(); });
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
            SoundBoard.Changed = decks.Refresh;
            decks.Hello = hello => {
                string id = config.UseDeck(hello);
                DeckView v;
                lock (views) if (!views.TryGetValue(id ?? "", out v)) views[id ?? ""] = v = new DeckView { Id = id };
                if (v.AppTab < 0) v.Tab = FirstTab(id);
                return v;
            };
            decks.Linked = d => {
                if (d.Version < Firmware.Version)
                {
                    bool overUsb = d.Version >= UsbUpdate.Since;   // starts at once when there are no buttons to press
                    string port = d.Port;
                    balloonClick = () => ShowFlash(overUsb, port);
                    icon.ShowBalloonTip(10000, "HoboDeck update available", "Click here to update the firmware on your deck.", ToolTipIcon.Info);
                }
            };
            if (flashNow) OnceRunning(() => ShowFlash(true, null));

            new Thread(PollGame) { IsBackground = true, Name = "game" }.Start();
            new Thread(PollTiles) { IsBackground = true, Name = "tiles" }.Start();
            new Thread(PollAlerts) { IsBackground = true, Name = "alerts" }.Start();
            new Thread(PollApps) { IsBackground = true, Name = "apps" }.Start();
            ThreadPool.QueueUserWorkItem(delegate { adminStart = AdminStart.Enabled; });
            Updater.CleanUp(Application.ExecutablePath);
            ui.CreateControl();
            SecondScreen.Ui = ui;
            if (demo == null) Copies.Listen(() => ui.BeginInvoke((Action)Leave), () => ui.BeginInvoke((Action)delegate { ShowApp(0); }));
            services.Scripts.Changed = decks.Refresh;
            services.Scripts.Show = Pushed;
            if (demo == null) { Push.Listen(Pushed, services.Scripts.Set); services.Scripts.Listen(); }
            if (demo == null && Libraries.Missing(Copies.Folder)) ThreadPool.QueueUserWorkItem(delegate { FetchLibraries(); });
            if (demo == null)
            {
                // A minute after starting, then once a day.
                var daily = new System.Windows.Forms.Timer { Interval = 60000, Enabled = true };
                daily.Tick += delegate { daily.Interval = 24 * 60 * 60 * 1000; CheckForUpdate(false); };
            }
            Log.Write(CpuTemp.IsAdmin ? "running as administrator" : "running without admin rights");
            decks.Start();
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
            services.Fps.Stop();
            services.Scripts.Save();
            base.ExitThreadCore();
        }

        void SetCall(bool on)
        {
            call.Set(on);
            if (DiscordNeeded) StartDiscord();
        }

        string DeckStatus()
        {
            List<Deck> now = decks.Now;
            return now.Count == 0 ? "not found" : now.Count == 1 ? "connected on " + now[0].Where : now.Count + " connected (" + string.Join(", ", now.ConvertAll(d => d.Where)) + ")";
        }

        // The deck being set up in the app window: the one picked there, otherwise the first.
        Deck Chosen()
        {
            List<Deck> now = decks.Now;
            return now.Find(d => d.View.Id != null && d.View.Id == chosenId) ?? (now.Count > 0 ? now[0] : null);
        }

        List<DeckInfo> ListDecks()
        {
            var list = new List<DeckInfo>();
            foreach (Deck d in decks.Now)
            {
                string name = config.ScreenOf(d.View.Id).Name;
                list.Add(new DeckInfo { Id = d.View.Id, Name = (string.IsNullOrWhiteSpace(name) ? "Deck" : name) + " on " + d.Where, Firmware = d.Version, OnWifi = d.OnWifi });
            }
            return list;
        }

        string DiscordStatus() { return demo == null && !config.DiscordReady ? "not set up (optional)" : !DiscordOn ? "page turned off" : discord.ChannelName ?? discord.Status; }
        string GameStatus() { GameState g = games.Current; return g == null ? "none" : g.Name; }

        void ToggleStartup()
        {
            if (adminStart) { if (AdminStart.Set(false, false)) adminStart = false; }
            else SetStartup(!File.Exists(StartupLink));
        }

        bool DiscordOn { get { return demo != null || config.DiscordShown; } }

        DeckPages PagesOf(DeckView view) { return config.PagesOf(view.Id, demo != null); }

        // The deck to show a page on while it is edited: the one it belongs to, or null while that is
        // not plugged in.
        Deck DeckFor(int page)
        {
            Deck chosen = Chosen();
            if (chosen != null && PagesOf(chosen.View).At.Contains(page)) return chosen;
            return decks.Now.Find(d => PagesOf(d.View).At.Contains(page));
        }

        // The page a deck starts on: its own choice, the one marked in the editor, otherwise the first there is.
        int FirstTab(string id)
        {
            string own = config.ScreenOf(id).Start ?? "";
            DeckPages pages = config.PagesOf(id, demo != null);
            int page = own == "discord" ? pages.Discord : own.StartsWith("go|") ? pages.Find(p => !p.Discord && "go|" + p.Name == own) : -1;
            if (page < 0) page = pages.Find(p => p.First);
            int at = Math.Max(0, page);
            return Closed(pages, at) ? Turn(pages, at, 1) : at;
        }

        // ---- Pages that are skipped while their apps are closed ----

        volatile HashSet<string> openApps;   // the programs and games open now, or null until the first look

        // Is this one to skip?
        bool Closed(DeckPages pages, int tab)
        {
            HashSet<string> open = openApps;
            if (open == null || tab >= pages.Count) return false;
            TilePage p = pages[tab];
            return p.OnlyOpen && !string.IsNullOrWhiteSpace(p.Games) && !open.Any(p.Plays);
        }

        // The page after this one (by is 1) or before it (-1). It is the same one if all the others are skipped. If every page would be, none is.
        int Turn(DeckPages pages, int from, int by)
        {
            int count = pages.Count;
            for (int i = 1; i <= count; i++)
            {
                int to = ((from + by * i) % count + count) % count;
                if (!Closed(pages, to)) return to;
            }
            return ((from + by) % count + count) % count;
        }

        // Sees what is open, and redraws the decks if that changes which pages they skip.
        void LookOpen(List<TilePage> pages, params string[] playing)
        {
            HashSet<string> open = null;
            if (pages.Exists(p => p.OnlyOpen))
            {
                open = AppWindows.WithWindows();
                foreach (string p in playing) if (p != null) open.Add(p);
            }
            HashSet<string> was = openApps;
            openApps = open;
            Func<HashSet<string>, string> skipped = o => string.Join(",", pages.Select(p => o != null && p.OnlyOpen && !o.Any(p.Plays) ? "1" : "0"));
            if (skipped(was) != skipped(open)) decks.Refresh();
        }

        // Leaves a page whose app has closed.
        void LeaveClosed(Deck deck)
        {
            DeckView v = deck.View;
            DeckPages pages = PagesOf(v);
            if (pages.Count == 0) return;
            int at = v.Tab % pages.Count;
            if (at == v.Asked || !Closed(pages, at)) return;
            int to = FirstTab(v.Id);
            if (to == at) return;
            v.Tab = to;
            v.Sub = null;
            deck.Refresh();
        }

        // Whisper and Discord mic tiles work with the Discord page turned off too.
        bool DiscordNeeded
        {
            get { return DiscordOn || (config.DiscordReady && config.CallOn) || (config.DiscordReady && config.PagesNow.Exists(p => p.Has(t => TileKinds.NeedsDiscord(t.Kind) || Smart.NeedsDiscord(t)))) || (config.DiscordReady && config.AlertsNow.Exists(r => r.On && (r.Kind == "dm" || Smart.NeedsDiscord(AlertIf(r))))); }
        }

        // An alert's condition, as a smart tile would have it.
        static TileDef AlertIf(AlertRule r) { return new TileDef { Kind = r.Kind == "when" ? "smart" : "", Arg = r.Arg }; }

        bool ObsTiles { get { return config.PagesNow.Exists(p => p.Has(t => t.Kind == "obs" || t.Kind == "obshealth" || Smart.NeedsObs(t))) || config.AlertsNow.Exists(r => r.On && (r.Kind == "obs" || Smart.NeedsObs(AlertIf(r)))); } }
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

        void Leave()
        {
            icon.Visible = false;
            ExitThread();
        }

        // Versions up to 1.24 update only the exe, so the DLLs beside it are fetched on the first run after that.
        void FetchLibraries()
        {
            try
            {
                if (!Updater.FetchLibraries(Copies.Folder)) return;
                Log.Write("libraries added");
                ui.BeginInvoke((Action)delegate { Restart(Application.ExecutablePath); });   // .NET remembers not finding them
            }
            catch (Exception e) { Log.Write("libraries: " + e.Message); }   // tried again at the next start
        }

        // The new copy waits for this one to close, then takes over (with the same rights, if started as administrator).
        void Restart(string exe)
        {
            Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
            Leave();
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
                    Restart(exe);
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

        // Opens the app window on its Tiles (0), Settings (1) or Help (4) tab.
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
                Decks = ListDecks, ChosenDeck = () => { Deck d = Chosen(); return d == null ? null : d.View.Id; }, ChooseDeck = id => chosenId = id, Services = services,
                DiscordStatus = DiscordStatus, ObsStatus = ObsStatus, GameStatus = GameStatus,
                StartsWithWindows = () => adminStart || File.Exists(StartupLink), StartsAsAdmin = () => adminStart,
                ToggleStartup = ToggleStartup, ToggleAdmin = ToggleAdmin,
                ObsSetup = ShowObsSetup, ObsScenes = () => obs.Scenes, ObsInputs = () => obs.Inputs,
                UpdateDeck = id => { Deck d = decks.ById(id); if (d != null) ShowFlash(d.Version >= UsbUpdate.Since, d.Port); },
                WifiSetup = SetUpWifi,
                DiscordSetup = ShowSetup, InstallFirmware = () => { Deck d = Chosen(); ShowFlash(false, d == null ? null : d.Port); }, CheckForUpdate = () => CheckForUpdate(true),
                OfflineChanged = decks.Refresh,
                ScreenChanged = () => { Deck d = Chosen(); if (d != null) d.Send(config.ScreenLine(d.View.Id)); },
                TilesSwapped = SwapState,
                AlertsChanged = () => { if (DiscordNeeded) StartDiscord(); decks.Refresh(); }, TryAlert = TryAlert,
                MessagesStatus = () => !config.DiscordReady ? "Set up Discord first" : discord.NotesStatus,
                AllowMessages = () => { if (!config.DiscordReady) { ShowSetup(); return; } StartDiscord(); if (!discord.NotesOn) discord.Reauthorise(); },
                SubmenuShown = (page, square) => { Deck d = DeckFor(page); if (d != null) { d.View.Sub = square < 0 ? null : "p" + page + "s" + square; d.Refresh(); } }
            };
            tilesForm = new TilesForm(config, page => {
                if (DiscordNeeded) StartDiscord();
                // Show the page being edited, so changes can be seen on the deck.
                Deck d = page < 0 ? null : DeckFor(page);
                if (d != null) { DeckPages p = PagesOf(d.View); if (p.At.Contains(page)) d.View.Tab = p.At.IndexOf(page); }
                decks.Refresh();
            }, actions, call);
            tilesForm.ShowTab(tab);
            tilesForm.CurrentGame = CurrentGame;
            tilesForm.FormClosed += delegate { tilesForm = null; };
            tilesForm.Show();
            tilesForm.Activate();
        }

        // Two tiles changed places: what they were showing goes with them, as does anything in their submenus.
        void SwapState(string a, string b)
        {
            bool page = !a.Contains("k");
            if (page) lock (views) foreach (DeckView v in views.Values) if (v.Sub == a || v.Sub == b) v.Sub = null;
            for (int i = -1; i < (page ? 5 : 0); i++)
            {
                string more = i < 0 ? "" : "k" + i;
                extras.Swap(a + more, b + more);
                lock (notes) Extras.Swap(notes, a + more, b + more);
            }
        }

        // What each of a page's six squares holds now, by tile id: p<page>s<square>, then k<button> inside a submenu.
        KeyValuePair<string, TileDef>[] Squares(DeckView view, int index, TilePage page)
        {
            var all = new KeyValuePair<string, TileDef>[6];
            for (int s = 0; s < 6; s++) all[s] = new KeyValuePair<string, TileDef>("p" + index + "s" + s, page.Tiles[s]);
            int opener = Array.FindIndex(all, x => x.Key == view.Sub);
            if (opener < 0 || !TileKinds.IsMenu(all[opener].Value.Kind)) return all;
            KeyValuePair<string, TileDef> menu = all[opener];
            List<int> slots = Submenu.Slots(opener, menu.Value.Arg, Portrait(view));
            // People in a call are not tiles of the page's, so their squares are left for CallMenu.
            if (menu.Value.Kind == "callmenu") slots.ForEach(s => all[s] = new KeyValuePair<string, TileDef>("", new TileDef()));
            else for (int k = 0; k < slots.Count; k++) all[slots[k]] = new KeyValuePair<string, TileDef>(menu.Key + "k" + k, menu.Value.Sub[k]);
            return all;
        }

        // What a tap on one of a live page's tiles has just done, or null.
        string NoteOn(string id)
        {
            KeyValuePair<string, DateTime> note;
            lock (notes)
            {
                if (!notes.TryGetValue(id, out note)) return null;
                if (note.Value > DateTime.UtcNow) return note.Key;
                notes.Remove(id);
                return null;
            }
        }

        void TapLive(DeckView view, string id)
        {
            if (id == Live.More) { view.LiveTurn++; return; }
            int index;
            TilePage page = ActivePage(view, out index);
            LiveItem item = page == null ? null : services.Live.Find(page, id);
            if (item == null || item.Tap == null) return;
            Log.Write("live tile " + (page.Live == Live.Claude || page.Live == Live.Script ? page.Live : "pack"));
            ThreadPool.QueueUserWorkItem(delegate {
                string note;
                try { note = item.Tap(); }
                catch (Exception e) { note = Http.Why(e); Log.Write("live tile: " + note); }
                if (note != null) lock (notes) notes[id] = new KeyValuePair<string, DateTime>(note, DateTime.UtcNow.AddSeconds(2));
                decks.Refresh();
            });
        }

        // The squares of an open call menu: everyone's volume, then the mic and whisper if there is room.
        bool Portrait(DeckView view) { return config.ScreenOf(view.Id).Rotation % 2 == 0; }

        List<string> CallMenu(DeckView view, int index, TilePage page)
        {
            var lines = new List<string>();
            int opener = page.Tiles.FindIndex(t => t.Kind == "callmenu" && view.Sub == "p" + index + "s" + page.Tiles.IndexOf(t));
            string channel = demo != null ? "Demo channel" : discord.ChannelName;
            if (opener < 0 || channel == null) return lines;
            List<int> slots = Submenu.Slots(opener, page.Tiles[opener].Arg, Portrait(view));
            List<Participant> people = demo ?? discord.People();
            int each = people.Count <= slots.Count ? slots.Count : slots.Count - 1;   // the last square is for More
            int pages = Math.Max(1, (people.Count + each - 1) / each), at = view.CallPage % pages;
            for (int i = 0; i < each && at * each + i < people.Count; i++)
            {
                lines.Add(PersonLine(slots[i], people[at * each + i]));
            }
            int last = slots.Count - 1, free = slots.Count - people.Count;
            if (pages > 1) lines.Add(string.Join("\t", "K", slots[last], "callmore", "More", "", (at + 1) + " of " + pages, -1, 5, 0));
            if (free >= 1) lines.Add(CallButton(slots[last], "dmic"));
            if (free >= 2 && (people.Count > 0 || discord.Whispering)) lines.Add(CallButton(slots[last - 1], "whisper"));
            return lines;
        }

        // The page on show, with its place in the whole list, or null when there are none.
        TilePage ActivePage(DeckView view, out int index)
        {
            DeckPages pages = PagesOf(view);
            index = -1;
            if (pages.Count == 0) return null;
            index = pages.At[view.Tab % pages.Count];
            return pages.All[index];
        }

        // Keeps custom pages current: readings every second, and lit buttons such as the mic.
        void PollTiles()
        {
            bool quick = false;   // speed and revs are no use a second late
            for (int tick = 1; ; tick++)
            {
                Thread.Sleep(quick ? 200 : 1000);
                bool second = !quick || tick % 5 == 0;
                try
                {
                    var kinds = new List<string>();
                    var on = new List<Deck>();
                    foreach (Deck d in decks.Now)
                    {
                        int index;
                        TilePage page = ActivePage(d.View, out index);
                        if (page == null || (page.Discord && page.Tiles[TilePage.Own].Kind == "")) continue;
                        on.Add(d);
                        foreach (KeyValuePair<string, TileDef> x in Squares(d.View, index, page)) kinds.Add(x.Value.Kind);
                    }
                    if (kinds.Contains("gamedata")) services.Data.Playing = games.Current;
                    quick = kinds.Contains("gamedata") && services.Data.Now() != null;
                    if (second)
                        foreach (AlertRule r in config.AlertsNow) if (r.On && (r.Kind == "ctemp" || r.Kind == "gtemp") && !kinds.Contains(r.Kind)) kinds.Add(r.Kind);
                    if (kinds.Count == 0) continue;
                    if (!second) { foreach (Deck d in on) d.Look(); continue; }
                    if (kinds.Contains("fps")) { GameState g = games.Current; services.Fps.Want(g == null ? null : g.Path); }
                    stats.WantCpuTemp = kinds.Contains("ctemp");
                    if (kinds.Exists(TileKinds.IsStat)) stats.Sample();
                    if (kinds.Contains("net")) extras.Net.Sample();
                    foreach (Deck d in on) d.Look();
                }
                catch (Exception e) { Log.Write("tiles: " + e.Message); }
            }
        }

        // next (empty), prev, discord, or go|<page name>.
        void GoToPage(DeckView view, string to)
        {
            DeckPages pages = PagesOf(view);
            int count = pages.Count, at = view.Tab;
            if (count == 0) return;
            if (to == "discord") at = pages.Discord >= 0 ? pages.Discord : at;
            else if (to.StartsWith("go|"))
            {
                int page = pages.Find(p => !p.Discord && p.Name == to.Substring(3));
                if (page >= 0) at = page;
            }
            else at = Turn(pages, at % count, to == "prev" ? -1 : 1);
            view.Tab = at % count;
            view.LiveTurn = 0;
            view.Asked = to.StartsWith("go|") ? view.Tab : -1;
            view.Sub = null;
        }

        void RunTile(DeckView view, string id, char action)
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
            string tile = id;   // where a note is shown
            bool held = action == 'h';
            if (held)
            {
                if (t.Hold == null || !TileKinds.CanHold(t)) return;
                t = t.Hold;
                id += "h";
            }
            bool twice = action == 'd';
            if (twice)
            {
                if (t.Double == null || !TileKinds.CanHold(t)) return;
                t = t.Double;
                id += "d";
            }
            if (t.Kind == "smart")
            {
                bool yes = Holds(t, true);
                Log.Write("smart tile: " + Smart.What(t.Arg) + (yes ? " yes" : " no"));
                t = Smart.Part(t, yes);
                id += yes ? "t" : "e";
            }
            if (t.Kind == "page") { GoToPage(view, t.Arg); return; }
            if (TileKinds.IsMenu(t.Kind)) { view.CallPage = 0; view.Sub = view.Sub == id ? null : id; return; }
            if (t.Kind == "appvol") { apps.Apply(t.Arg.Split('|')[0], action); return; }
            if (t.Kind == "gamevol") { games.Apply(action); return; }
            if (Lights.IsLevel(t)) { services.Lights.Slide(t.Arg, action); return; }
            if (t.Kind == "callmic" || t.Kind == "callsnd") { call.Tap(t.Kind == "callmic", action); return; }
            if (Asks(id, t, held)) menu = null;   // stay open for the second tap
            if (t.Kind == "" || t.Kind == "ping" || t.Kind == "fan" || t.Kind == "obshealth" || TileKinds.IsStat(t.Kind)) return;
            bool extra = Extras.IsExtra(t.Kind);
            if (extra && !Extras.Tappable(t.Kind)) return;
            bool service = Services.Has(t.Kind);
            if (service && !Services.Tappable(t)) return;
            Log.Write("tile " + t.Kind);
            if (held || twice) ShowDone(menu ?? tile, id, t);
            if (menu != null && view.Sub == menu) view.Sub = null;
            bool game = t.Kind == "steam" || t.Kind == "epic";
            Func<bool> stillOpen = () => t.Kind == "epic" ? services.Epic.StillOpen() : services.Steam.StillOpen();
            ThreadPool.QueueUserWorkItem(delegate {
                string note;
                try { note = Do(id, t, held); }
                catch (Exception e) { Log.Write("tile " + t.Kind + " failed: " + e.Message); note = "Failed"; }
                if (note != null && held) note = note.Replace("Tap again", "Hold again");
                if (note != null && twice) note = note.Replace("Tap again to", "Double-tap to");
                lock (notes)
                    if (note != null) notes[menu ?? tile] = new KeyValuePair<string, DateTime>(note, DateTime.UtcNow.AddSeconds(note.EndsWith(" to join") ? GameServers.AskFor : game && note.EndsWith(" to close") ? GameCloser.AskFor : 2));
                    else notes.Remove(tile);   // such as "Tap again", now that it has been
                Thread.Sleep(150);   // give Windows a moment, so a mute shows its new state
                decks.Refresh();
                if (!game || note != "Closing") return;
                // Some games take their time, and some ask or ignore it: say so, as the next try forces them.
                for (int i = 0; i < 16 && stillOpen(); i++) Thread.Sleep(500);
                bool open = stillOpen();
                Log.Write(t.Kind + ": the game " + (open ? "is still open" : "has closed"));
                lock (notes) notes[menu ?? tile] = new KeyValuePair<string, DateTime>(!open ? "Closed" : held ? "Hold to force it" : twice ? "Double-tap to force" : "Tap to force it", DateTime.UtcNow.AddSeconds(open ? GameCloser.ForceFor - 10 : 2));
                decks.Refresh();
            });
        }

        // Does what a tap on such a tile does. Returns a short note to show for a moment, or null.
        string Do(string id, TileDef t, bool held)
        {
            bool extra = Extras.IsExtra(t.Kind), service = Services.Has(t.Kind);
            return TileKinds.IsDiscord(t.Kind) ? TapDiscord(t.Kind) : t.Kind == "dcall" ? TapDiscordCall(t.Arg) : extra ? extras.Tap(id, t) : t.Kind == "steam" ? services.Steam.Tap(id, t.Arg, held) : t.Kind == "epic" ? services.Epic.Tap(id, t.Arg, held) : t.Kind == "server" ? services.Servers.Tap(id, t.Arg) : service ? services.Tap(t) : t.Kind == "obs" ? obs.Tap(id, t.Arg) : t.Kind == "calllive" ? TapCall() : TileActions.Run(t);
        }

        // Would this only ask for a second tap?
        bool Asks(string id, TileDef t, bool held)
        {
            return (t.Kind == "obs" && obs.Asks(id, t.Arg)) || (t.Kind == "steam" && services.Steam.Asks(id, t.Arg, held)) || (t.Kind == "epic" && services.Epic.Asks(id, t.Arg, held)) || (t.Kind == "server" && services.Servers.Asks(id));
        }

        // The tile becomes the one its hold or double tap stands for, so nobody has to remember which that was.
        void ShowDone(string tile, string id, TileDef does)
        {
            TileDef look = does.Copy();
            if (look.Icon == "") look.Icon = "auto";
            lock (flashes) flashes[tile] = new Flash { Tile = look, Id = id, Until = DateTime.UtcNow.AddMilliseconds(FlashMs) };
            decks.Refresh();
            var back = new System.Threading.Timer(delegate { decks.Refresh(); });
            back.Change(FlashMs + 30, Timeout.Infinite);
        }

        string TileLine(DeckView view, string id, int slot, TileDef t)
        {
            Flash f;
            lock (flashes)
                if (flashes.TryGetValue(id, out f) && DateTime.UtcNow >= f.Until) { flashes.Remove(id); f = null; }
            if (f == null) return TileLine(view, id, slot, t, t, id, false);
            f.Tile.Colour = t.Colour;
            return TileLine(view, id, slot, f.Tile, t, f.Id, true);
        }

        // Is a smart tile's If true now? fresh: do not make do with a look from up to a second ago.
        bool Holds(TileDef t, bool fresh)
        {
            string detail = Smart.Detail(t.Arg);
            switch (Smart.What(t.Arg))
            {
                case "app": return Smart.Running(detail, fresh);
                case "front": return Smart.Same(AppWindows.Front(), detail);
                case "game": return games.Current != null;
                case "playing": return services.Playing.Playing;
                case "mic": return AudioEndpoint.Muted(true) == true;
                case "mute": return AudioEndpoint.Muted(false) == true;
                case "time": return Smart.Between(detail, DateTime.Now.TimeOfDay);
                case "call": return demo != null || discord.ChannelName != null;
                case "dmic": return demo != null ? demoMuted : discord.SelfMuted == true;
                case "obs": return obs.Is(detail, false);
                case "scene": return obs.Is(detail, true);
                case "ha": return services.Home.On(detail) == true;
                default: return false;
            }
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

        readonly HashSet<string> demoCall = new HashSet<string>();

        // null while it is not known, or for something with no on and off.
        bool? DiscordCallOn(string what)
        {
            what = DiscordCall.Same(what);
            return demo != null ? demoCall.Contains(what) : what == "deafen" ? discord.SelfDeafened : what == "stream" ? discord.Streaming : what == "camera" ? discord.Filming : (bool?)null;
        }

        // The program to stream: the game if there is one, else 0 to be asked in Discord, or -1 for a tile that is only for games.
        public static int StreamOf(string what, bool starting, int game) { return !starting ? 0 : game != 0 ? game : what == "game" ? -1 : 0; }

        // Streaming, the camera, deafening or leaving, from a tile. Returns a short note, or null.
        string TapDiscordCall(string what)
        {
            if (demo != null) { what = DiscordCall.Same(what); if (what != "leave" && !demoCall.Remove(what)) demoCall.Add(what); return null; }
            if (discord.SelfMuted == null) return "No Discord";
            if (what == "deafen") return discord.ToggleDeafen() ? null : "No Discord";
            if (discord.ChannelName == null) return "Not in a call";
            if (what == "leave") return discord.LeaveCall() ? null : "Discord said no";
            if (!discord.Allowed(what))
            {
                discord.Reauthorise();
                AppWindows.Bring(AppWindows.Find("Discord"));   // the question is asked there
                return "Allow in Discord";
            }
            if (what == "camera") return discord.ToggleCamera() ? null : "Discord said no";
            bool on = discord.Streaming != true;
            GameState g = on ? games.Current : null;
            int pid = StreamOf(what, on, g == null || g.Path == null ? 0 : Games.PidOf(g.Path));
            if (pid < 0) return "No game";
            if (!discord.ToggleStream(pid)) return "Discord said no";
            if (on && pid == 0) AppWindows.Bring(AppWindows.Find("Discord"));   // it asks what to show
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

        // Where the extras go on the Discord page: { mic, whisper, app volume, game }, -1 for no room or not wanted.
        // They take the last free squares, so they stay put as people join. Whisper is the first to give way, as
        // it has a place in the top bar, then the app, then the mic. The game has the sixth square to itself, and no
        // place here, unless the user has put a tile of their own there: then it takes the next, before the others.
        public static int[] CallButtons(int people, bool game, bool mic, bool whisper, bool app, bool own = false)
        {
            bool last = game || own;
            int next = last ? 4 : 5, free = people > 5 ? (last ? 0 : 1) : next - people + 1;   // the sixth square is never a person's
            if (people == 0) free = Math.Min(free, next - 2);   // the message has the top row
            int moved = -1;
            if (game && own && free >= 1) { moved = next--; free--; }
            mic &= free >= 1;
            app &= free >= (mic ? 2 : 1);
            whisper &= free >= 1 + (mic ? 1 : 0) + (app ? 1 : 0);
            var at = new[] { -1, -1, -1, moved };
            if (mic) at[0] = next--;
            if (whisper) at[1] = next--;
            if (app) at[2] = next;
            return at;
        }

        // A tile that works like the game's: louder, quieter and mute, or a slider, as the deck is set.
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

        // t is what to show in the square; own is the tile that lives there.
        string TileLine(DeckView view, string id, int slot, TileDef t, TileDef own, string acts, bool flash)
        {
            string value = "", detail = "", label = null;
            IconData picture = null;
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
            if (Lights.IsLevel(t) && !flash)
            {
                bool shining;
                int bright;
                string why = services.Lights.Level(t.Arg, out shining, out bright);
                if (why != null) return string.Join("\t", "K", slot, id, Text.Field(TileKinds.Label(t), 30), "", why, -1, t.Colour % 6, 0);
                return string.Join("\t", "K", slot, id, Text.Field(TileKinds.Label(t), 30), shining ? bright + "%" : "OFF", "", bright, t.Colour % 6, 0, 17 + (shining ? 0 : 2));
            }
            if (t.Kind == "gamevol")
            {
                GameState g = games.Current;
                label = g == null || !string.IsNullOrWhiteSpace(t.Label) ? TileKinds.Label(t) : g.Name;
                if (g == null || g.Volume < 0)
                    return string.Join("\t", "K", slot, id, Text.Field(label, 30), "", g == null ? "No game" : "No sound yet", -1, t.Colour % 6, 0);
                return VolumeLine(slot, id, label, new AppVolume { Volume = g.Volume, Muted = g.Muted }, t.Colour % 6);
            }
            int colour = t.Colour;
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
                    lit = view.Sub == id;
                    if (t.Kind == "callmenu" && demo == null && discord.ChannelName == null) detail = "Not in a call";
                    else if (lit) detail = "Tap to close";
                    else if (t.Kind == "callmenu") detail = (demo ?? discord.People()).Count + " in call";
                    break;
                case "calllive": detail = call.Short(out lit); break;
                case "smart":
                    // Shows what a tap would do now: as its label, or under the label it has been given.
                    lit = Holds(t, false);
                    TileDef does = Smart.Part(t, lit);
                    string will = does.Kind == "" ? "Nothing to do" : TileKinds.Label(does);
                    if (string.IsNullOrWhiteSpace(t.Label)) label = will; else detail = will;
                    if (t.Icon == "auto" && does.Kind != "") picture = Icons.Get(Icons.For(does));
                    break;
                case "obs": obs.Describe(t.Arg, out detail, out lit); break;
                case "obshealth":
                    TileView health = obs.Health(t.Arg);
                    value = health.Value;
                    detail = health.Detail;
                    lit = health.Lit;
                    break;
                case "whisper":
                case "dmic":
                    DescribeDiscord(t.Kind, out detail, out lit);
                    break;
                case "dcall":
                    bool? going = DiscordCallOn(t.Arg);
                    lit = going == true;
                    detail = demo == null && discord.SelfMuted == null ? "No Discord" : t.Arg != "deafen" && demo == null && discord.ChannelName == null ? "Not in a call"
                           : demo == null && DiscordCall.Extra(t.Arg) && !discord.Allowed(t.Arg) ? "Tap to allow" : t.Arg == "leave" ? "" : lit ? "On" : "Off";
                    break;
                case "keys":
                    if (!string.IsNullOrWhiteSpace(t.Label)) detail = t.Arg;
                    break;
                case "fan":
                    string fanWhy = null;
                    double duty = -1;
                    int split = t.Arg.IndexOf('|');
                    double rpm = split < 0 ? -1 : Sensors.FanRpm(t.Arg.Substring(0, split), out duty, out fanWhy);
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
            if (lit && t.Icon == "auto") picture = Icons.Get(Icons.Muted(t));
            if (Extras.IsExtra(t.Kind) || Services.Has(t.Kind))
            {
                TileView v = Extras.IsExtra(t.Kind) ? extras.Describe(acts, t) : services.Describe(t);
                label = v.Label;
                if (t.Icon == "auto") picture = v.Icon;
                value = v.Value;
                detail = v.Detail;
                bar = v.Bar;
                lit = v.Lit;
                if (v.Colour >= 0) colour = v.Colour;
            }
            if (flash)
            {
                if (value == "--") value = "";
                if (detail == "Loading") detail = "";
                lit |= detail == "";   // with no on or off to tell, just stand out
            }
            string icon = Icons.Resolve(t), full = Pictures.Is(icon) && view.Firmware >= Pictures.Since ? Pictures.Key(icon) : "";
            if (full != "") detail = "";   // over a picture there is only a reading, or what a tap has just done
            KeyValuePair<string, DateTime> note;
            lock (notes)
                if (notes.TryGetValue(id, out note))
                {
                    if (note.Value > DateTime.UtcNow) { detail = note.Key; lit = true; if (full != "") value = ""; }
                    else notes.Remove(id);
                }
            if (picture == null && full == "") picture = Icons.Get(icon);
            return string.Join("\t", "K", slot, id, Text.Field(label ?? TileKinds.Label(t), 30), Text.Field(value, 14),
                               Text.Field(detail, 22), bar, colour % 6, lit ? 1 : 0, 0, full != "" ? full : picture == null ? "" : picture.Key, own.Hold != null && TileKinds.CanHold(own) ? 1 : 0, own.Double != null && TileKinds.CanHold(own) ? 1 : 0);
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

        // The exe that the Startup shortcut opens, or null if there is none.
        internal static string StartupTarget
        {
            get
            {
                if (!File.Exists(StartupLink)) return null;
                try
                {
                    Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                    object link = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, Activator.CreateInstance(shellType), new object[] { StartupLink });
                    return link.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, link, null) as string;
                }
                catch (Exception e) { Log.Write("startup: " + e.Message); return null; }
            }
        }

        internal static void SetStartup(bool on)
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

        void SetUpWifi(string id, IWin32Window owner)
        {
            string name = config.ScreenOf(id).Name;
            using (var form = new WifiSetup(string.IsNullOrWhiteSpace(name) ? "For the deck on USB" : name,
                () => decks.Now.Find(d => d.View.Id == id && !d.OnWifi && d.Version >= Wifi.Since),
                () => config.ScreenOf(id).WifiEnc != null,
                key => config.ChangeDeck(id, s => { s.WifiEnc = key == null ? null : Config.Encrypt(Convert.ToBase64String(key)); s.WifiAddress = null; })))
                form.ShowDialog(owner);
        }

        void ShowFlash(bool startNow, string port)
        {
            if (flash != null) { flash.Activate(); return; }
            flash = new FlashForm(decks, startNow, port);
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
                    if (games.Poll(sessions) | apps.Poll(sessions)) decks.Refresh();
                    GameState playing = games.Current;
                    services.Epic.Saw(playing == null ? null : playing.Path);
                }
                catch (Exception e) { Log.Write("game: " + e.Message); }
                Thread.Sleep(1500);
            }
        }

        string CurrentGame()
        {
            GameState g = games.Current;
            return g == null || g.Path == null ? null : Path.GetFileName(g.Path);
        }

        // Pages for apps and games: shows a page while one of its programs is in front, or its game is
        // being played, then goes back to the page before.
        void PollApps()
        {
            for (int tick = 0; ; tick++)
            {
                Thread.Sleep(500);
                try
                {
                    List<TilePage> pages = config.PagesNow;
                    string front = null, game = CurrentGame(), steam = Steam.InPages(pages) ? services.Steam.NowPlaying() : null, epic = Epic.InPages(pages) ? services.Epic.NowPlaying() : null;
                    if (tick % 2 == 0) LookOpen(pages, game, steam, epic);
                    if (pages.Exists(p => !string.IsNullOrWhiteSpace(p.Games)))
                    {
                        front = AppWindows.Front();
                        // Setting HoboDeck up should not change the page being set up.
                        if (front == null || string.Equals(front, AppWindows.Own, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    foreach (Deck d in decks.Now)
                    {
                        DeckView v = d.View;
                        DeckPages own = PagesOf(v);
                        string exe = !config.ScreenOf(v.Id).FollowApps ? null : own.Find(p => p.Plays(front)) >= 0 ? front : own.Find(p => p.Plays(game)) >= 0 ? game : own.Find(p => p.Plays(steam)) >= 0 ? steam : own.Find(p => p.Plays(epic)) >= 0 ? epic : null;
                        // Seen twice running, so that passing through the taskbar or Alt+Tab changes nothing.
                        bool steady = string.Equals(exe, v.AppSeen, StringComparison.OrdinalIgnoreCase);
                        v.AppSeen = exe;
                        if (steady) { FollowApp(d, exe); LeaveClosed(d); }
                    }
                }
                catch (Exception e) { Log.Write("apps: " + e.Message); }
            }
        }

        void FollowApp(Deck deck, string exe)
        {
            DeckView view = deck.View;
            if (string.Equals(exe, view.App, StringComparison.OrdinalIgnoreCase)) return;
            view.App = exe;
            view.Asked = -1;
            DeckPages pages = PagesOf(view);
            int page = exe == null ? -1 : pages.Find(p => p.Plays(exe));
            if (page >= 0)
            {
                if (view.AppTab < 0) view.TabBefore = view.Tab;
                view.AppTab = view.Tab = page;
                view.Sub = null;
                Log.Write("app page " + (page + 1) + " on " + deck.Where);
            }
            else if (view.AppTab >= 0)
            {
                // Back where it was, unless the page was changed by hand meanwhile.
                if (view.Tab == view.AppTab) { view.Tab = view.TabBefore; view.Sub = null; }
                view.AppTab = view.TabBefore = -1;
            }
            deck.Refresh();
        }

        void OnTouch(Deck deck, string id, char action)
        {
            DeckView view = deck.View;
            if (!Program.IsLevel(action)) Log.Write("touch " + id + " " + action);   // a slider sends many
            try
            {
                if (id == "tab")
                {
                    GoToPage(view, action == 'b' ? "prev" : "");
                }
                else if (id.StartsWith("alert:")) TapAlert(view, id.Substring(6), action);
                else if (id.StartsWith("p") && id.Contains("s")) RunTile(view, id, action);
                else if (id == "app") apps.Apply("", action);
                else if (id == "callmore") view.CallPage++;
                else if (Live.Is(id)) { if (action == 'p') TapLive(view, id); }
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
            decks.Refresh();
        }

        // The page, with any alert over it.
        List<string> Render(Deck deck)
        {
            List<string> lines = RenderPage(deck);
            ActiveAlert a = deck.View.Firmware >= Alerts.Since ? alerts.Now(DateTime.UtcNow) : null;
            if (a != null) lines.Insert(lines.Count - 1, Alerts.Line(a));
            if (deck.View.Firmware >= OfflineMode.Since) lines.AddRange(TellOffline(deck));
            return lines;
        }

        // What the deck should do without this PC, when that has changed. Also now and then for the time, as the deck's own clock drifts.
        List<string> TellOffline(Deck deck)
        {
            ScreenSettings s = config.ScreenOf(deck.View.Id);
            bool on = !string.IsNullOrEmpty(s.Offline);
            var lines = new List<string>();
            if (on) lines = OfflineMode.Tiles(config.OfflineTiles(deck.View.Id, s.Offline), services.Lights.Find);
            lines.Add("OFFE");
            string told = on + " " + s.OfflineStay + "\n" + string.Join("\n", lines);
            if (told == deck.OfflineTold && (!on || Math.Abs((DateTime.UtcNow - deck.OfflineAt).TotalMinutes) < 30)) return new List<string>();
            deck.OfflineTold = told;
            deck.OfflineAt = DateTime.UtcNow;
            lines.Insert(0, OfflineMode.Head(on, s.OfflineStay, DateTime.UtcNow));
            return lines;
        }

        // Looks for things to tell of, and does what smart tiles set to act by themselves should.
        void PollAlerts()
        {
            string shown = null;
            while (true)
            {
                Thread.Sleep(1000);
                try
                {
                    List<AlertRule> rules = config.AlertsNow;
                    alerts.Check(rules, DateTime.Now);
                    extras.Announced = rules.Exists(r => r.On && r.Kind == "countdown");
                    if (extras.Announced) foreach (string label in extras.JustDone()) alerts.CountdownDone(rules, label);
                    // One that has run out leaves the screen.
                    ActiveAlert a = alerts.Now(DateTime.UtcNow);
                    if (shown != (a == null ? null : a.Key)) { shown = a == null ? null : a.Key; decks.Refresh(); }
                    ActAlone(DateTime.UtcNow);
                }
                catch (Exception e) { Log.Write("alerts: " + e.Message); }
            }
        }

        void TryAlert(AlertRule r)
        {
            if (r.Kind == "dm")
            {
                string which = Alerts.WhichOf(r.Arg);
                bool direct = which == "dms";
                alerts.Message(r, new DiscordNote { Title = "A friend", Body = "Hello! Are you playing later?", Direct = direct, Server = direct ? "" : "My server", Room = direct ? "" : "general", Mention = which == "mentions" || which == "only" ? "you" : "" }, 30);
                return;
            }
            string text = r.Kind == "calendar" ? "Starts in " + Alerts.Number(r) + " minutes" : r.Kind == "countdown" ? "Time is up" : "This is how it will look";
            alerts.Raise(r, r.Kind == "calendar" ? "Team meeting" : r.Kind == "countdown" ? "Countdown" : Alerts.Title(r), text, null, TimeSpan.FromSeconds(30));
        }

        // An alert another program sent.
        ActiveAlert Pushed(PushedAlert p, out string problem)
        {
            problem = null;
            List<Deck> now = decks.Now;
            if (now.Count == 0) problem = "No deck is connected";
            else if (!now.Exists(d => d.Version >= Alerts.Since)) problem = "The deck needs newer firmware";
            return problem != null ? null : alerts.Raise(Push.Rule(p), p.Title, p.Text, null, TimeSpan.FromSeconds(p.Seconds));
        }

        void TapAlert(DeckView view, string key, char action)
        {
            int i = action - '1';
            ActiveAlert a = alerts.Dismiss(key, i);
            if (a == null || i < 0 || i >= a.Rule.Buttons.Count) return;
            TileDef b = a.Rule.Buttons[i];
            Log.Write("alert button " + b.Kind);
            string id = "alert" + a.Rule.Id + i;
            if (b.Kind == "answer") return;   // for the program that sent it
            if (b.Kind == "page") { GoToPage(view, b.Arg); return; }
            if (b.Kind == "reply") { string channel = a.Channel, say = b.Arg; ThreadPool.QueueUserWorkItem(delegate { string why = Reply(channel, say); if (why != null) Problem(why); }); return; }
            ThreadPool.QueueUserWorkItem(delegate {
                string note;
                try
                {
                    if (b.Kind == "smart") { bool yes = Holds(b, true); b = Smart.Part(b, yes); }
                    // Tapping the button was already a choice, but going live or closing a game still asks, and there is nothing left here to ask on.
                    note = Asks(id, b, false) ? "That needs its own tile, as it asks first" : Do(id, b, false);
                }
                catch (Exception e) { Log.Write("alert button failed: " + e.Message); note = "Failed"; }
                if (note == "Failed" || (note != null && note.StartsWith("That needs"))) Problem(note);
                Thread.Sleep(150);
                decks.Refresh();
            });
        }

        // Says on the deck why an alert's button did nothing.
        void Problem(string why) { Log.Write("alert button: " + why); alerts.Raise(new AlertRule { Kind = "note", Sound = false, Colour = 1 }, "That did not work", why, null, TimeSpan.FromSeconds(8)); }

        // Discord lets nobody send messages for you, so this types it as you would: only once Discord says it is showing that
        // chat, and only while it is the window in front. Then it goes back to what you were doing. Returns what went wrong, or null.
        string Reply(string channel, string say)
        {
            say = Regex.Replace(say ?? "", @"\s+", " ").Trim();
            if (say == "") return "There is nothing to send";
            if (string.IsNullOrEmpty(channel)) return "This alert is only a test, so there is no chat to reply in";
            if (!discord.OpenChannel(channel)) return "Discord did not open the chat";
            IntPtr before = AppWindows.FrontWindow(), window = AppWindows.Find("Discord");
            if (!AppWindows.Bring(window)) return "Discord could not be brought to the front";
            Thread.Sleep(350);
            if (AppWindows.FrontWindow() != window) return "Another window got in the way";
            Macro.Run("type " + say);
            Thread.Sleep(150);
            if (AppWindows.FrontWindow() != window) return "It was typed but not sent";
            Keyboard.Send("Enter");
            Thread.Sleep(250);
            if (before != window && before != IntPtr.Zero) AppWindows.Bring(before);
            return null;
        }

        // Whether something with an on and an off is on now. null for anything else, or while that is not known.
        bool? IsOn(TileDef t, out bool switches)
        {
            string detail;
            bool lit;
            switches = true;
            switch (t.Kind)
            {
                case "mute": return AudioEndpoint.Muted(false);
                case "mic": return AudioEndpoint.Muted(true);
                case "dmic": return demo != null ? demoMuted : discord.SelfMuted;
                case "whisper": return demo != null ? demoWhisper : discord.Whispering;
                case "calllive": return config.CallOn;
                case "dcall":
                    switches = Smart.Switches(t);
                    return switches ? DiscordCallOn(t.Arg) : null;
                case "obs":
                    switches = Smart.Switches(t);
                    if (!switches || !obs.Connected) return null;
                    obs.Describe(t.Arg, out detail, out lit);
                    return lit;
                case "light":
                    switches = Smart.Switches(t);
                    if (!switches) return null;
                    TileView v = services.Lights.Describe(t.Arg);
                    return v.Lit ? true : v.Detail == "Off" ? false : (bool?)null;
                case "ha":
                    switches = Smart.Switches(t);
                    return switches ? services.Home.On(t.Arg) : null;
            }
            switches = false;
            return null;
        }

        class Waiting { public string Id; public TileDef Does; public bool On; public DateTime Until; }
        readonly List<Waiting> waiting = new List<Waiting>();   // only used by ActAlone

        // Smart tiles set to act by themselves, on the pages of the decks connected now.
        void ActAlone(DateTime now)
        {
            List<TilePage> pages = config.PagesNow;
            var used = new HashSet<int>();
            foreach (Deck d in decks.Now) foreach (int i in PagesOf(d.View).At) used.Add(i);
            var keys = new HashSet<string>();
            foreach (int p in used)
            {
                if (p >= pages.Count) continue;
                for (int s = 0; s < pages[p].Tiles.Count; s++)
                {
                    TileDef tile = pages[p].Tiles[s];
                    LookAt("p" + p + "s" + s, tile, keys, now);
                    if (tile.Kind == "submenu" && tile.Sub != null) for (int k = 0; k < tile.Sub.Count; k++) LookAt("p" + p + "s" + s + "k" + k, tile.Sub[k], keys, now);
                }
            }
            self.Keep(keys);
            foreach (Waiting w in waiting.ToArray()) if (now >= w.Until || TryAlone(w)) waiting.Remove(w);
        }

        void LookAt(string id, TileDef t, HashSet<string> keys, DateTime now)
        {
            if (t.Kind != "smart" || !t.Auto) return;
            string key = id + "\n" + t.Arg;
            for (int i = 0; i < 2; i++) { TileDef part = t.Sub[i]; key += "\n" + part.Kind + "\n" + part.Arg + part.Flip; }
            keys.Add(key);
            bool stopped;
            bool? yes = self.Look(key, Holds(t, false), now, out stopped);
            if (stopped)
            {
                Log.Write("a smart tile kept changing, so it has stopped acting by itself");
                alerts.Raise(new AlertRule { Sound = false, Colour = 1 }, TileKinds.Label(t), "It kept setting itself off, so it no longer acts by itself. Change it, or restart HoboDeck.", null, TimeSpan.FromMinutes(5));
            }
            if (yes == null) return;
            waiting.RemoveAll(w => w.Id.StartsWith(id + "a"));   // the other part no longer matters
            TileDef does = Smart.Part(t, yes.Value);
            if (does.Kind == "") return;
            Log.Write("smart tile by itself: " + Smart.What(t.Arg) + (yes.Value ? " yes, " : " no, ") + does.Kind);
            var next = new Waiting { Id = id + "a" + (yes.Value ? "t" : "e"), Does = does, On = yes.Value != does.Flip, Until = now.AddSeconds(30) };
            if (!TryAlone(next)) waiting.Add(next);   // such as OBS, still starting
        }

        // False if it should be tried again shortly.
        bool TryAlone(Waiting w)
        {
            TileDef t = w.Does;
            if (!Smart.Alone(t)) return true;
            if (t.Kind == "page")
            {
                int page = int.Parse(Regex.Match(w.Id, @"^p(\d+)").Groups[1].Value);
                foreach (Deck d in decks.Now) if (PagesOf(d.View).At.Contains(page)) { GoToPage(d.View, t.Arg); d.Refresh(); }
                return true;
            }
            bool switches;
            bool? on = IsOn(t, out switches);
            if (switches && on == null) return false;
            if (switches && on.Value == w.On) return true;   // it is that way already
            if (Asks(w.Id, t, false)) return true;           // nobody is there to answer
            ThreadPool.QueueUserWorkItem(delegate {
                try { Do(w.Id, t, false); }
                catch (Exception e) { Log.Write("smart tile by itself failed: " + e.Message); }
                Thread.Sleep(150);
                decks.Refresh();
            });
            return true;
        }

        List<string> RenderPage(Deck deck)
        {
            DeckView view = deck.View;
            string screen = config.ScreenLine(view.Id);
            DeckPages pages = PagesOf(view);
            int count = pages.Count;
            if (count == 0)
                return new List<string> { screen, "BEGIN\tHoboDeck\tAdd tiles in the HoboDeck app\t0\t\tD", "END" };
            int index;
            TilePage page = ActivePage(view, out index);
            // The pages before and after are named on the deck's back and forward buttons.
            Func<int, string> name = i => Text.Field(pages[i].Name, 22);
            int here = view.Tab % count, before = Turn(pages, here, -1), after = Turn(pages, here, 1);
            bool alone = after == here;
            string tab = alone ? "" : name(here), around = alone ? "\t\t" : "\t" + name(before) + "\t" + name(after);
            if (!page.Discord)
            {
                var custom = new List<string> { screen, "BEGIN\t" + (alone ? name(here) : "") + "\t\t0\t" + tab + "\tC" + around };
                KeyValuePair<string, TileDef>[] shown = Squares(view, index, page);
                for (int s = 0; s < 6; s++)
                    if (shown[s].Value.Kind != "") custom.Add(TileLine(view, shown[s].Key, s, shown[s].Value));
                custom.AddRange(CallMenu(view, index, page));
                if (page.Live != "") custom.AddRange(services.Live.Lines(page, view.LiveTurn, Enumerable.Range(0, 6).Where(s => shown[s].Key != "p" + index + "s" + s).ToList(), NoteOn));
                custom.Add("END");
                return custom;
            }
            // While a submenu of its own square is open it is drawn as a page of tiles, as those can cover people.
            if (page.Tiles[TilePage.Own].Kind != "" && TileKinds.IsMenu(page.Tiles[TilePage.Own].Kind) && view.Sub == "p" + index + "s" + TilePage.Own)
            {
                var open = new List<string> { screen, "BEGIN\t" + (alone ? name(here) : "") + "\t\t0\t" + tab + "\tC" + around };
                List<int> covered = Submenu.Slots(TilePage.Own, page.Tiles[TilePage.Own].Arg, Portrait(view));
                KeyValuePair<string, TileDef>[] squares = Squares(view, index, page);
                for (int s = 0; s < 6; s++)
                    if (squares[s].Value.Kind != "") open.Add(TileLine(view, squares[s].Key, s, squares[s].Value));
                List<Participant> all = demo ?? discord.People();
                for (int s = 0; s < 5 && s < all.Count; s++) if (!covered.Contains(s)) open.Add(PersonLine(s, all[s]));
                foreach (KeyValuePair<int, string> x in CallExtras(page, all.Count)) if (!covered.Contains(x.Key)) open.Add(x.Value);
                open.AddRange(CallMenu(view, index, page));
                open.Add("END");
                return open;
            }
            string channel = demo != null ? "Demo channel" : discord.ChannelName;
            string message = channel != null ? "Nobody else is here yet" : discord.Status;
            bool whisper = demo != null ? demoWhisper : discord.Whispering;
            var lines = new List<string> { screen,
                "BEGIN\t" + Text.Field(channel ?? "Discord", 46) + "\t" + Text.Field(message, 44) + "\t" + (whisper ? 1 : 0) + "\t" + tab + "\tD" + around };
            List<Participant> people = demo ?? discord.People();
            foreach (Participant p in people)
                lines.Add(string.Join("\t", "U", p.Id, Text.Field(p.Name, 30), p.Volume, p.Muted ? 1 : 0, p.Speaking ? 1 : 0));
            TileDef mine = page.Tiles[TilePage.Own];
            GameState g = games.Current;
            if (g != null && page.Shows("game") && mine.Kind == "") lines.Add(string.Join("\t", "G", Text.Field(g.Name, 30), g.Volume, g.Muted ? 1 : 0));
            foreach (KeyValuePair<int, string> x in CallExtras(page, people.Count)) lines.Add(x.Value);
            if (mine.Kind != "") lines.Add(TileLine(view, "p" + index + "s" + TilePage.Own, TilePage.Own, mine));
            lines.Add("END");
            return lines;
        }

        // The mic, whisper, music and moved game tiles of the Discord page, by square.
        List<KeyValuePair<int, string>> CallExtras(TilePage page, int people)
        {
            bool inCall = demo != null || discord.ChannelName != null, whisper = demo != null ? demoWhisper : discord.Whispering;
            GameState g = page.Shows("game") ? games.Current : null;
            AppVolume playing = page.Shows("music") ? apps.Find("") : null;
            int[] at = CallButtons(people, g != null, inCall && page.Shows("mic"), inCall && page.Shows("whisper") && (people > 0 || whisper), playing != null, page.Tiles[TilePage.Own].Kind != "");
            var lines = new List<KeyValuePair<int, string>>();
            if (at[0] >= 0) lines.Add(new KeyValuePair<int, string>(at[0], CallButton(at[0], "dmic")));
            if (at[1] >= 0) lines.Add(new KeyValuePair<int, string>(at[1], CallButton(at[1], "whisper")));
            if (at[2] >= 0) lines.Add(new KeyValuePair<int, string>(at[2], VolumeLine(at[2], "app", playing.Name, playing, 4)));
            if (at[3] >= 0) lines.Add(new KeyValuePair<int, string>(at[3], VolumeLine(at[3], "game", g.Name, new AppVolume { Volume = g.Volume, Muted = g.Muted }, 1)));
            return lines;
        }

        // Somebody in the call, as a tile. It has their Discord id, so taps and the green speaking border work as on the Discord page.
        static string PersonLine(int slot, Participant p)
        {
            return string.Join("\t", "K", slot, p.Id, Text.Field(p.Name, 30), "", "", p.Volume, 0, 0, 5 + (p.Muted ? 2 : 0) + (p.Speaking ? 8 : 0));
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
                lock (views) foreach (DeckView v in views.Values) { v.Tab = Math.Max(0, PagesOf(v).Discord); v.Sub = null; }   // the Discord page, to see it connect
                StartDiscord();
                if (tilesForm != null) tilesForm.ShowDiscord();
                decks.Refresh();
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
