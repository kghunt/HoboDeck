// The Settings tab: each deck and its screen, sounds, firmware, starting up and updates.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace HoboDeck
{
    class DeckInfo { public string Id, Name; public int Firmware; public bool OnWifi; }   // 0 while it is not connected

    // What the app window needs from the tray, which owns the deck and Discord.
    class AppActions
    {
        public Func<List<DeckInfo>> Decks = () => new List<DeckInfo>();   // the ones connected
        public Func<string> ChosenDeck = () => null;                      // the id of the one being set up
        public Action<string> ChooseDeck = delegate { };
        public Action<string> EditDeck = delegate { };                    // shows a deck's pages on the Tiles tab
        public Services Services;
        public Action<string> ShowHelp = delegate { };                    // opens the Help tab at a topic
        public Func<string> DiscordStatus = () => "", ObsStatus = () => "", GameStatus = () => "";
        public Func<bool> StartsWithWindows = () => false, StartsAsAdmin = () => false;
        public Action ToggleStartup = delegate { }, ToggleAdmin = delegate { };
        public Action DiscordSetup = delegate { }, InstallFirmware = delegate { }, CheckForUpdate = delegate { };
        public Action ObsSetup = delegate { };
        public Action<string, IWin32Window> WifiSetup = delegate { };     // the window that puts a deck on Wi-Fi
        public Action<string> UpdateDeck = delegate { };                  // puts this version's firmware on it
        public Func<List<string>> ObsScenes = () => new List<string>(), ObsInputs = () => new List<string>();
        public Action AlertsChanged = delegate { }, AllowMessages = delegate { };
        public Action<AlertRule> TryAlert = delegate { };
        public Func<string> MessagesStatus = () => "";
        public Action ScreenChanged = delegate { }, OfflineChanged = delegate { };
        public Action<string, string> TilesSwapped = delegate { };   // the ids of two tiles that changed places
        public Action<int, int> SubmenuShown = delegate { };         // page, and the square whose submenu is being edited, or -1
    }

    class SettingsPage : CardPage
    {
        static readonly int[] Rotations = { 1, 3, 0, 2 };
        static readonly string[] RotationNames = { "Landscape", "Landscape, upside down", "Portrait", "Portrait, upside down" };
        // In the order of the firmware's gamma modes.
        static readonly string[] GammaNames = { "Standard", "Washed-out fix", "Washed-out fix, darker", "Washed-out fix, lighter", "Washed-out fix, lightest" };

        // In the order of the firmware's volume modes.
        static readonly string[] VolumeNames = { "Tap top or bottom, hold mutes", "Hold repeats, middle mutes", "Vertical slider", "Horizontal slider" };

        readonly Config config;
        readonly AppActions app;
        bool loading;

        readonly ComboBox rotation = List(210), gamma = List(210), volumes = List(210), main = List(250), also = List(250), deck = List(240), start = List(250), offline = List(210);
        readonly CheckBox invert = Flip("Invert colours, if black shows as white"), follow = Flip("Change page to suit the app or game in use"), stay = Flip("Keep the screen on then");
        readonly TrackBar brightness = Slide(1, 20, 200, "Brightness");
        readonly Label level = Value(40), name = Value(200), wifiLine = Value(200);
        readonly List<string> startArgs = new List<string>(), offlineArgs = new List<string>();
        string id;   // the deck on show
        readonly Button wifiButton;
        // Clicks go to the tray, which may ask or refuse, so the switches follow what really happened.
        readonly CheckBox startup = Flip("Start with Windows", false), admin = Flip("Start as administrator", false);
        readonly List<string> mainIds = new List<string>(), alsoIds = new List<string>();
        readonly Card screenCard;
        readonly Row noDeck, whichDeck, naming, starts, follows, wifi, without, stays;

        public SettingsPage(Config config, AppActions app)
        {
            this.config = config;
            this.app = app;

            Card c = Group(First, "Deck");
            noDeck = c.Add("No deck is plugged in", "Its name, screen and start page can be set here once it is. A new board needs its firmware first.");
            whichDeck = c.Add("Setting up", null, deck, Press("Rename...", 90, Rename));
            deck.SelectedIndexChanged += delegate { if (!loading && deck.SelectedIndex >= 0 && deck.SelectedIndex < decks.Count) { app.ChooseDeck(decks[deck.SelectedIndex].Id); app.EditDeck(decks[deck.SelectedIndex].Id); Reload(); } };
            naming = c.Add("Name", null, name, Press("Rename...", 90, Rename));
            starts = c.Add("Starts on", null, start);
            start.SelectedIndexChanged += delegate { if (!loading && start.SelectedIndex >= 0) config.ChangeDeck(id, s => s.Start = startArgs[start.SelectedIndex]); };
            follows = c.Fill(follow, Follows);
            follow.CheckedChanged += delegate { if (!loading) { config.ChangeDeck(id, s => s.FollowApps = follow.Checked); ShowState(); } };
            wifi = c.Add("Wi-Fi", null, wifiLine, wifiButton = Press("Set up...", 90, delegate {
                DeckInfo d = decks.Find(x => x.Id == id);
                if (d == null) return;
                if (d.Firmware < Wifi.Since) { app.UpdateDeck(id); return; }
                app.WifiSetup(id, FindForm());
                ShowState();
            }));
            without = c.Add("With the PC off", " ", offline);
            offline.SelectedIndexChanged += delegate { if (!loading && offline.SelectedIndex >= 0) SaveOffline(); };
            stays = c.Fill(stay);
            stay.CheckedChanged += delegate { if (!loading) SaveOffline(); };

            c = screenCard = Group(First, "Screen");
            foreach (string n in RotationNames) rotation.Items.Add(n);
            c.Add("Which way up", null, rotation);
            rotation.SelectedIndexChanged += delegate { SaveScreen(); };
            c.Add("Brightness", null, brightness, level);
            brightness.ValueChanged += delegate { ShowLevel(); SaveScreen(); };
            c.Fill(invert);
            invert.CheckedChanged += delegate { SaveScreen(); };
            foreach (string n in GammaNames) gamma.Items.Add(n);
            c.Add("Colours, if they look pale", null, gamma);
            gamma.SelectedIndexChanged += delegate { SaveScreen(); };

            c = Group(Second, "Sounds");
            c.Add("Play through", null, main);
            main.SelectedIndexChanged += delegate { SaveSounds(); };
            c.Add("Also play through", null, also);
            also.SelectedIndexChanged += delegate { SaveSounds(); };
            c.Add(null, "Where you hear your sound tiles. To let friends in a call hear them, use the Call audio tab.");
            foreach (string n in VolumeNames) volumes.Items.Add(n);
            c.Add("Volume tiles", "On this deck. Needs firmware 24.", volumes);
            volumes.SelectedIndexChanged += delegate { SaveScreen(); };

            c = Group(Second, "Starting up");
            c.Fill(startup, "In the background, with its icon by the clock.");
            startup.Click += delegate { app.ToggleStartup(); ShowState(); };
            c.Fill(admin, "Only needed for CPU temperature and fan tiles, or to press keys in a game that runs as administrator.");
            admin.Click += delegate { app.ToggleAdmin(); ShowState(); };

            c = Group(Second, "Versions");
            c.Add("HoboDeck v" + Updater.Version, "Looks for a new version once a day.", Press("Check for updates...", 180, app.CheckForUpdate));
            c.Add("Firmware " + Firmware.Version, "For a new board, or to put it on again.", Press("Install firmware on deck...", 180, app.InstallFirmware));

            Reload();
            var timer = new Timer { Interval = 1000, Enabled = true };
            timer.Tick += delegate { if (Visible) ShowState(); };
            Disposed += delegate { timer.Dispose(); };
            // Another deck may have been plugged in, or a headset, since the tab was last open.
            VisibleChanged += delegate { if (Visible) Reload(); };
        }

        const string Follows = "Pages set to show with an app come up while you use it.";

        void Rename()
        {
            if (id == null) return;
            string to = TilesForm.Ask(FindForm(), "Name for this deck:", config.ScreenOf(id).Name);
            if (to == null) return;
            config.ChangeDeck(id, s => s.Name = to);
            Reload();
        }

        void ShowLevel() { level.Text = brightness.Value * 5 + "%"; }

        List<DeckInfo> decks = new List<DeckInfo>();
        string shown;   // the decks and screen settings on show, to notice when that changes

        string Now() { return string.Join("\n", app.Decks().ConvertAll(d => d.Id + d.Name)) + "\n" + app.ChosenDeck() + "\n" + config.ScreenLine(app.ChosenDeck()); }

        void Reload()
        {
            loading = true;
            shown = Now();
            id = app.ChosenDeck();
            decks = app.Decks();
            deck.Items.Clear();
            foreach (DeckInfo d in decks) deck.Items.Add(d.Name);
            if (decks.Count > 0) deck.SelectedIndex = Math.Max(0, decks.FindIndex(d => d.Id == id));
            ScreenSettings s = config.ScreenOf(id);
            // A deck with firmware too old to say which one it is cannot have settings of its own.
            Show(decks.Count == 0, noDeck);
            Show(decks.Count > 1, whichDeck);
            Show(decks.Count == 1 && id != null, naming);
            Show(decks.Count > 0 && id != null, starts, follows, wifi, without);
            if (decks.Count == 0 || id == null) Show(false, stays);
            Show(decks.Count > 0, screenCard);
            name.Text = string.IsNullOrWhiteSpace(s.Name) ? "None yet" : s.Name;
            start.Items.Clear();
            startArgs.Clear();
            start.Items.Add("The one marked on the Tiles tab");
            startArgs.Add("");
            string pages = config.ProfileOf(id);
            if (config.DiscordIn(pages)) { start.Items.Add("Discord"); startArgs.Add("discord"); }
            List<TilePage> own = config.PagesCopy(pages).FindAll(p => !p.Discord);
            foreach (TilePage p in own) if (!startArgs.Contains("go|" + p.Name)) { start.Items.Add(p.Name); startArgs.Add("go|" + p.Name); }
            start.SelectedIndex = Math.Max(0, startArgs.IndexOf(s.Start ?? ""));
            follow.Checked = s.FollowApps;
            offline.Items.Clear();
            offlineArgs.Clear();
            offline.Items.Add("Screen off");
            offlineArgs.Add("");
            offline.Items.Add("A clock");
            offlineArgs.Add(OfflineMode.Clock);
            foreach (TilePage p in own) if (!offlineArgs.Contains("go|" + p.Name)) { offline.Items.Add("Page: " + p.Name); offlineArgs.Add("go|" + p.Name); }
            int chosen = offlineArgs.IndexOf(s.Offline ?? "");
            offline.SelectedIndex = chosen < 0 ? 1 : chosen;   // a page that has gone leaves a clock
            stay.Checked = s.OfflineStay;
            rotation.SelectedIndex = Math.Max(0, Array.IndexOf(Rotations, s.Rotation));
            brightness.Value = Math.Max(1, Math.Min(20, s.Brightness / 5));
            invert.Checked = s.Invert;
            gamma.SelectedIndex = Math.Max(0, Math.Min(GammaNames.Length - 1, s.Gamma));
            volumes.SelectedIndex = Math.Max(0, Math.Min(VolumeNames.Length - 1, s.VolumeStyle));
            ShowLevel();
            ListOutputs(main, mainIds, "Windows' default output", config.SoundOutput);
            ListOutputs(also, alsoIds, "Nothing else", config.SoundAlso);
            loading = false;
            ShowState();
        }

        void ShowState()
        {
            if (shown != Now()) { Reload(); return; }
            string playing = app.GameStatus();
            Say(follows, playing == "" || playing == "none" ? Follows : "Game being played: " + (playing.Length > 40 ? playing.Substring(0, 39) + "…" : playing));
            DeckInfo now = app.Decks().Find(d => d.Id == id);
            if (now != null)
            {
                bool old = now.Firmware < Wifi.Since;
                string how = old ? "Needs firmware " + Wifi.Since : now.OnWifi ? "Connected" : config.ScreenOf(id).WifiEnc != null ? "Set up, using USB now" : "Off";
                if (wifiLine.Text != how) wifiLine.Text = how;
                string says = old ? "Update..." : "Set up...";
                if (wifiButton.Text != says) wifiButton.Text = says;
                ScreenSettings s = config.ScreenOf(id);
                Say(without, OfflineMode.Says(s.Offline, now.Firmware, s.WifiEnc != null, config.OfflineTiles(id, s.Offline), app.Services == null ? (Func<string, LightBox>)(b => null) : app.Services.Lights.Find));
                offline.Enabled = now.Firmware >= OfflineMode.Since;
                Show(now.Firmware >= OfflineMode.Since && !string.IsNullOrEmpty(s.Offline), stays);
            }
            startup.Checked = app.StartsWithWindows();
            admin.Checked = app.StartsAsAdmin();
            Arrange();
        }

        void SaveOffline()
        {
            config.ChangeDeck(id, s => { s.Offline = offlineArgs[offline.SelectedIndex]; s.OfflineStay = stay.Checked; });
            app.OfflineChanged();
            ShowState();
        }

        void SaveScreen()
        {
            if (loading) return;
            config.ChangeDeck(id, s => { s.Rotation = Rotations[rotation.SelectedIndex]; s.Invert = invert.Checked; s.Brightness = brightness.Value * 5; s.Gamma = gamma.SelectedIndex; s.VolumeStyle = volumes.SelectedIndex; });
            shown = Now();
            app.ScreenChanged();
        }

        void SaveSounds()
        {
            if (loading) return;
            config.SetSounds(mainIds[main.SelectedIndex], alsoIds[also.SelectedIndex]);
        }

        // The outputs plugged in now; one chosen earlier that is unplugged stays listed.
        static void ListOutputs(ComboBox box, List<string> ids, string none, string current)
        {
            box.Items.Clear();
            ids.Clear();
            box.Items.Add(none);
            ids.Add("");
            try
            {
                foreach (AudioOutputs.Device d in AudioOutputs.All()) { box.Items.Add(d.Name); ids.Add(d.Id); }
            }
            catch (Exception e) { Log.Write("audio outputs: " + e.Message); }
            if (!ids.Contains(current ?? "")) { box.Items.Add("The one chosen before (unplugged)"); ids.Add(current); }
            box.SelectedIndex = ids.IndexOf(current ?? "");
        }
    }
}
