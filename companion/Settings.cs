// The Settings tab: each deck and its screen, sounds, firmware, starting up and updates.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace HoboDeck
{
    class DeckInfo { public string Id, Name; }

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
        public Func<List<string>> ObsScenes = () => new List<string>(), ObsInputs = () => new List<string>();
        public Action ScreenChanged = delegate { };
        public Action<string, string> TilesSwapped = delegate { };   // the ids of two tiles that changed places
        public Action<int, int> SubmenuShown = delegate { };         // page, and the square whose submenu is being edited, or -1
    }

    class SettingsPage : Panel
    {
        static readonly int[] Rotations = { 1, 3, 0, 2 };
        static readonly string[] RotationNames = { "Landscape", "Landscape, upside down", "Portrait", "Portrait, upside down" };
        // In the order of the firmware's gamma modes.
        static readonly string[] GammaNames = { "Standard", "Washed-out fix", "Washed-out fix, darker", "Washed-out fix, lighter", "Washed-out fix, lightest" };

        readonly Config config;
        readonly AppActions app;
        bool loading;

        readonly ComboBox rotation = List(), gamma = List(), main = List(), also = List(), deck = List(), start = List();
        readonly CheckBox invert = new CheckBox { Text = "Invert colours (if black shows as white)", AutoSize = true };
        readonly TrackBar brightness = new TrackBar { Minimum = 1, Maximum = 20, TickFrequency = 5, AutoSize = false, AccessibleName = "Brightness" };
        readonly Label level = new Label { AutoSize = true };
        readonly Button rename = new Button { Text = "Rename..." };
        readonly CheckBox follow = new CheckBox { Text = "Change page to suit the app or game in use", AutoSize = true };
        readonly List<string> startArgs = new List<string>();
        string id;   // the deck on show
        readonly Label gameLine = new Label { AutoEllipsis = true };
        // Clicks go to the tray, which may ask or refuse, so the ticks follow what really happened.
        readonly CheckBox startup = new CheckBox { Text = "Start with Windows", AutoSize = true, AutoCheck = false };
        readonly CheckBox admin = new CheckBox { Text = "Start as administrator (for CPU temp and fans)", AutoSize = true, AutoCheck = false };
        readonly List<string> mainIds = new List<string>(), alsoIds = new List<string>();

        static ComboBox List() { return new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList }; }

        public SettingsPage(Config config, AppActions app)
        {
            this.config = config;
            this.app = app;
            const int left = 14, right = 494, wide = 452;

            Heading("Screen", left, 12);
            Caption("Which way up", left, 44);
            foreach (string n in RotationNames) rotation.Items.Add(n);
            Place(rotation, left + 110, 40, 336, 24);
            rotation.SelectedIndexChanged += delegate { SaveScreen(); };
            level.Location = new Point(left, 80);
            Controls.Add(level);
            Place(brightness, left + 104, 72, 348, 34);
            brightness.ValueChanged += delegate { ShowLevel(); SaveScreen(); };
            invert.Location = new Point(left + 110, 110);
            invert.CheckedChanged += delegate { SaveScreen(); };
            Controls.Add(invert);
            Caption("Colours", left, 142);
            foreach (string n in GammaNames) gamma.Items.Add(n);
            Place(gamma, left + 110, 138, 336, 24);
            gamma.SelectedIndexChanged += delegate { SaveScreen(); };
            Note("If colours look pale or muted, try the washed-out fix, then the others. Boards that need inverted colours often need it. Each deck keeps its own screen settings.",
                 left + 110, 168, 336, 64);

            Heading("Sounds", left, 286);
            Caption("Play through", left, 318);
            Place(main, left + 110, 314, 336, 24);
            main.SelectedIndexChanged += delegate { SaveSounds(); };
            Caption("Also play through", left, 350);
            Place(also, left + 110, 346, 336, 24);
            also.SelectedIndexChanged += delegate { SaveSounds(); };
            Note("Where you hear your sound tiles, and a second output if you want one, such as speakers as well as a headset. To let friends in a call hear them, use the Call audio tab.",
                 left + 110, 376, 336, 100);

            Heading("Deck", right, 12);
            Caption("Setting up", right, 44);
            Place(deck, right + 90, 40, 250, 24);
            deck.SelectedIndexChanged += delegate { if (!loading && deck.SelectedIndex >= 0 && deck.SelectedIndex < decks.Count) { app.ChooseDeck(decks[deck.SelectedIndex].Id); app.EditDeck(decks[deck.SelectedIndex].Id); Reload(); } };
            Place(rename, right + 348, 39, 104, 26);
            rename.Click += delegate {
                string name = TilesForm.Ask(FindForm(), "Name for this deck:", config.ScreenOf(id).Name);
                if (name == null) return;
                config.ChangeDeck(id, s => s.Name = name);
                Reload();
            };
            Caption("Starts on", right, 76);
            Place(start, right + 90, 72, 250, 24);
            start.SelectedIndexChanged += delegate { if (!loading && start.SelectedIndex >= 0) config.ChangeDeck(id, s => s.Start = startArgs[start.SelectedIndex]); };
            follow.Location = new Point(right, 106);
            follow.CheckedChanged += delegate { if (!loading) config.ChangeDeck(id, s => s.FollowApps = follow.Checked); };
            Controls.Add(follow);
            Note("Each deck has its own pages, name and screen settings. Choose a deck on the Tiles tab to change its pages.", right, 132, wide, 36);
            Place(gameLine, right + 200, 180, 252, 20);
            Link("Install firmware on deck...", right, 174, 190, app.InstallFirmware);

            Heading("Starting up", right, 266);
            startup.Location = new Point(right, 296);
            startup.Click += delegate { app.ToggleStartup(); ShowState(); };
            Controls.Add(startup);
            admin.Location = new Point(right, 322);
            admin.Click += delegate { app.ToggleAdmin(); ShowState(); };
            Controls.Add(admin);

            Heading("Updates", right, 398);
            Place(new Label { Text = "HoboDeck v" + Updater.Version + ", firmware " + Firmware.Version + ". Checked once a day." }, right, 430, wide, 20);
            Link("Check for updates...", right, 456, 190, app.CheckForUpdate);

            Reload();
            var timer = new Timer { Interval = 1000, Enabled = true };
            timer.Tick += delegate { if (Visible) ShowState(); };
            Disposed += delegate { timer.Dispose(); };
            // Another deck may have been plugged in, or a headset, since the tab was last open.
            VisibleChanged += delegate { if (Visible) Reload(); };
        }

        void Place(Control c, int x, int y, int w, int h) { c.SetBounds(x, y, w, h); Controls.Add(c); }
        void Caption(string text, int x, int y) { Controls.Add(new Label { Text = text, AutoSize = true, Location = new Point(x, y) }); }
        void Note(string text, int x, int y, int w, int h) { Place(new Label { Text = text, ForeColor = SystemColors.GrayText }, x, y, w, h); }
        void Heading(string text, int x, int y) { Controls.Add(new Label { Text = text, AutoSize = true, Location = new Point(x, y), Font = new Font("Segoe UI Semibold", 11f) }); }

        void Link(string text, int x, int y, int w, Action action)
        {
            var b = new Button { Text = text };
            b.Click += delegate { action(); };
            Place(b, x, y, w, 28);
        }

        void ShowLevel() { level.Text = "Brightness " + brightness.Value * 5 + "%"; }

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
            if (decks.Count == 0) deck.Items.Add("No deck found");
            deck.SelectedIndex = Math.Max(0, decks.FindIndex(d => d.Id == id));
            ScreenSettings s = config.ScreenOf(id);
            // A deck with firmware too old to say which one it is cannot have settings of its own.
            rename.Enabled = start.Enabled = follow.Enabled = id != null;
            start.Items.Clear();
            startArgs.Clear();
            start.Items.Add("The usual page");
            startArgs.Add("");
            string pages = config.ProfileOf(id);
            if (config.DiscordIn(pages)) { start.Items.Add("Discord"); startArgs.Add("discord"); }
            foreach (TilePage p in config.PagesCopy(pages)) if (!startArgs.Contains("go|" + p.Name)) { start.Items.Add(p.Name); startArgs.Add("go|" + p.Name); }
            start.SelectedIndex = Math.Max(0, startArgs.IndexOf(s.Start ?? ""));
            follow.Checked = s.FollowApps;
            rotation.SelectedIndex = Math.Max(0, Array.IndexOf(Rotations, s.Rotation));
            brightness.Value = Math.Max(1, Math.Min(20, s.Brightness / 5));
            invert.Checked = s.Invert;
            gamma.SelectedIndex = Math.Max(0, Math.Min(GammaNames.Length - 1, s.Gamma));
            ShowLevel();
            ListOutputs(main, mainIds, "Windows' default output", config.SoundOutput);
            ListOutputs(also, alsoIds, "Nothing else", config.SoundAlso);
            loading = false;
            ShowState();
        }

        void ShowState()
        {
            if (shown != Now()) { Reload(); return; }
            Set(gameLine, "Game: " + app.GameStatus());
            startup.Checked = app.StartsWithWindows();
            admin.Checked = app.StartsAsAdmin();
        }

        static void Set(Label l, string text) { if (l.Text != text) l.Text = text; }

        void SaveScreen()
        {
            if (loading) return;
            config.ChangeDeck(id, s => { s.Rotation = Rotations[rotation.SelectedIndex]; s.Invert = invert.Checked; s.Brightness = brightness.Value * 5; s.Gamma = gamma.SelectedIndex; });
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
