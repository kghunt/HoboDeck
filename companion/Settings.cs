// The Settings tab: the deck's screen, sounds, firmware, Discord, starting up and updates.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace HoboDeck
{
    // What the app window needs from the tray, which owns the deck and Discord.
    class AppActions
    {
        public Func<string> DeckStatus = () => "", DiscordStatus = () => "", ObsStatus = () => "", GameStatus = () => "";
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

        readonly ComboBox rotation = List(), gamma = List(), main = List(), also = List();
        readonly CheckBox invert = new CheckBox { Text = "Invert colours (if black shows as white)", AutoSize = true };
        readonly TrackBar brightness = new TrackBar { Minimum = 1, Maximum = 20, TickFrequency = 5, AutoSize = false, AccessibleName = "Brightness" };
        readonly Label level = new Label { AutoSize = true };
        readonly Label deckLine = new Label { AutoEllipsis = true }, discordLine = new Label { AutoEllipsis = true }, obsLine = new Label { AutoEllipsis = true }, gameLine = new Label { AutoEllipsis = true };
        // Clicks go to the tray, which may ask or refuse, so the ticks follow what really happened.
        readonly CheckBox startup = new CheckBox { Text = "Start with Windows", AutoSize = true, AutoCheck = false };
        readonly CheckBox admin = new CheckBox { Text = "Start as administrator (for CPU temp and fans)", AutoSize = true, AutoCheck = false };
        readonly List<string> mainIds = new List<string>(), alsoIds = new List<string>();

        static ComboBox List() { return new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList }; }

        public SettingsPage(Config config, AppActions app)
        {
            this.config = config;
            this.app = app;
            const int left = 14, right = 424, wide = 376;

            Heading("Screen", left, 12);
            Caption("Which way up", left, 44);
            foreach (string n in RotationNames) rotation.Items.Add(n);
            Place(rotation, left + 110, 40, 266, 24);
            rotation.SelectedIndexChanged += delegate { SaveScreen(); };
            level.Location = new Point(left, 80);
            Controls.Add(level);
            Place(brightness, left + 104, 72, 278, 34);
            brightness.ValueChanged += delegate { ShowLevel(); SaveScreen(); };
            invert.Location = new Point(left + 110, 110);
            invert.CheckedChanged += delegate { SaveScreen(); };
            Controls.Add(invert);
            Caption("Colours", left, 142);
            foreach (string n in GammaNames) gamma.Items.Add(n);
            Place(gamma, left + 110, 138, 266, 24);
            gamma.SelectedIndexChanged += delegate { SaveScreen(); };
            Note("If colours look pale or muted, try the washed-out fix, then the others. Boards that need inverted colours often need it. Each deck keeps its own screen settings.",
                 left + 110, 168, 270, 64);

            Heading("Sounds", left, 246);
            Caption("Play through", left, 278);
            Place(main, left + 110, 274, 266, 24);
            main.SelectedIndexChanged += delegate { SaveSounds(); };
            Caption("Also play through", left, 310);
            Place(also, left + 110, 306, 266, 24);
            also.SelectedIndexChanged += delegate { SaveSounds(); };
            Note("To let friends in a call hear sound tiles, install a virtual audio cable, pick it here, and make it your microphone in Discord. So they still hear you too, open your real microphone's properties in Windows, go to Listen, and play it through the cable.",
                 left + 110, 336, 270, 100);

            Heading("Deck", right, 12);
            Place(deckLine, right, 44, wide, 20);
            Place(gameLine, right, 66, wide, 20);
            Link("Install firmware on deck...", right, 92, 190, app.InstallFirmware);

            Heading("Discord", right, 140);
            Place(discordLine, right, 172, 184, 20);
            Link("Discord setup...", right, 198, 178, app.DiscordSetup);
            Heading("OBS", right + 192, 140);
            Place(obsLine, right + 192, 172, 184, 20);
            Link("OBS setup...", right + 192, 198, 178, app.ObsSetup);

            Heading("Starting up", right, 246);
            startup.Location = new Point(right, 276);
            startup.Click += delegate { app.ToggleStartup(); ShowState(); };
            Controls.Add(startup);
            admin.Location = new Point(right, 302);
            admin.Click += delegate { app.ToggleAdmin(); ShowState(); };
            Controls.Add(admin);

            Heading("Updates", right, 340);
            Place(new Label { Text = "HoboDeck v" + Updater.Version + ", firmware " + Firmware.Version + ". Checked once a day." }, right, 372, wide, 20);
            Link("Check for updates...", right, 398, 190, app.CheckForUpdate);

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

        string shown;   // the screen settings on show, to notice when another deck brings its own

        void Reload()
        {
            loading = true;
            shown = config.ScreenLine();
            rotation.SelectedIndex = Math.Max(0, Array.IndexOf(Rotations, config.Rotation));
            brightness.Value = Math.Max(1, Math.Min(20, config.Brightness / 5));
            invert.Checked = config.Invert;
            gamma.SelectedIndex = Math.Max(0, Math.Min(GammaNames.Length - 1, config.Gamma));
            ShowLevel();
            ListOutputs(main, mainIds, "Windows' default output", config.SoundOutput);
            ListOutputs(also, alsoIds, "Nothing else", config.SoundAlso);
            loading = false;
            ShowState();
        }

        void ShowState()
        {
            if (shown != config.ScreenLine()) { Reload(); return; }
            Set(deckLine, "Deck: " + app.DeckStatus());
            Set(gameLine, "Game: " + app.GameStatus());
            Set(discordLine, "Status: " + app.DiscordStatus());
            Set(obsLine, "Status: " + app.ObsStatus());
            startup.Checked = app.StartsWithWindows();
            admin.Checked = app.StartsAsAdmin();
        }

        static void Set(Label l, string text) { if (l.Text != text) l.Text = text; }

        void SaveScreen()
        {
            if (loading) return;
            config.SetScreen(Rotations[rotation.SelectedIndex], invert.Checked, brightness.Value * 5, gamma.SelectedIndex);
            shown = config.ScreenLine();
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
