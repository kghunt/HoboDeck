// The Connections tab: the other apps and accounts HoboDeck can work with, and the windows that set them up.
using System;
using System.Drawing;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace HoboDeck
{
    class ConnectionsPage : CardPage
    {
        class Link { public Label State; public Func<string> Status; }
        readonly System.Collections.Generic.List<Link> links = new System.Collections.Generic.List<Link>();
        readonly Card card;

        public ConnectionsPage(Config config, AppActions app)
        {
            Services s = app.Services ?? new Services(config);
            card = Group(Across, "Other apps and accounts");
            Add("Discord", "Call volumes, whisper and your Discord mic.", app.DiscordStatus, app.DiscordSetup, () => app.ShowHelp("setting-up-discord"));
            Add("OBS", "Stream, record, switch scenes and mute sources.", app.ObsStatus, app.ObsSetup, () => app.ShowHelp("obs"));
            Add("Lights", "Philips Hue, Elgato Key Light, WLED and Govee.", () => s.Lights.Status, () => new LightsSetup(s.Lights).ShowDialog(FindForm()), () => app.ShowHelp("lights"));
            Add("Home Assistant", "Lights, switches, scenes, sensors and more, picked from a list.", () => s.Home.Status, () => new HomeSetup(config, s.Home).ShowDialog(FindForm()), () => app.ShowHelp("home-assistant"));
            Add("Twitch", "Viewers, followers, clips, stream markers and chat messages.", () => s.Twitch.Status, () => new TwitchSetup(config, s.Twitch).ShowDialog(FindForm()), () => app.ShowHelp("twitch"));
            Add("Calendar", "Your next event, from Google, Outlook, iCloud and others.", () => s.Calendar.Status, () => new CalendarSetup(config, s.Calendar).ShowDialog(FindForm()), () => app.ShowHelp("calendar"));
            Add("Tile packs", "More tiles, made by other people, from a GitHub link.", () => s.Packs.Status, () => new PacksSetup(config, s.Packs).ShowDialog(FindForm()), () => app.ShowHelp("tile-packs"));
            Add("Scripts", "Tiles and alerts from your own scripts, here or on other devices.", () => s.Scripts.Status, () => new ScriptsSetup(config, s.Scripts).ShowDialog(FindForm()), () => app.ShowHelp("tiles-from-scripts"));
            card.Add(null, "All of these are optional. Passwords and tokens are stored encrypted on this PC, and never go into page files.");
            Arrange();
            var timer = new System.Windows.Forms.Timer { Interval = 1000, Enabled = true };
            timer.Tick += delegate { if (Visible) ShowState(); };
            Disposed += delegate { timer.Dispose(); };
            VisibleChanged += delegate { if (Visible) ShowState(); };
        }

        void Add(string name, string what, Func<string> status, Action setup, Action help)
        {
            Label state = Value(210);
            var link = new LinkLabel { Text = "How to set it up", AutoSize = false, Size = new Size(104, 18), TextAlign = ContentAlignment.MiddleRight, AccessibleName = "How to set up " + name };
            link.LinkClicked += delegate { help(); };
            card.Add(name, what, state, link, Press(name + " setup...", 170, delegate { setup(); ShowState(); }));
            links.Add(new Link { State = state, Status = status });
        }

        void ShowState()
        {
            foreach (Link l in links)
            {
                string text = l.Status() ?? "";
                if (text != "") text = char.ToUpper(text[0]) + text.Substring(1);
                if (l.State.Text == text) continue;
                l.State.Text = text;
                l.State.ForeColor = Theme.Muted;
            }
        }
    }

    // What the setup windows share: a line that follows the connection, and Connect and Close buttons.
    class SetupForm : Form
    {
        protected readonly Label State = new Label { AutoEllipsis = true };
        protected readonly Button Go = new Button { Text = "Connect" };
        readonly Button close = new Button { Text = "Close", DialogResult = DialogResult.Cancel };
        protected Func<string> Status;

        protected SetupForm(string name, int height)
        {
            Text = "HoboDeck - " + name + " setup";
            ClientSize = new Size(500, height);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9f);
            State.SetBounds(16, height - 40, 250, 20);
            Go.SetBounds(272, height - 46, 100, 30);
            close.SetBounds(380, height - 46, 100, 30);
            Controls.AddRange(new Control[] { State, Go, close });
            AcceptButton = Go;
            CancelButton = close;
            var timer = new System.Windows.Forms.Timer { Interval = 400, Enabled = true };
            timer.Tick += delegate { string s = "Status: " + Status(); if (State.Text != s) State.Text = s; };
            FormClosed += delegate { timer.Dispose(); };
        }

        protected Label Say(string text, int y, int h, bool soft = false)
        {
            var l = new Label { Text = text, Location = new Point(16, y), Size = new Size(468, h) };
            if (soft) l.ForeColor = SystemColors.GrayText;
            Controls.Add(l);
            return l;
        }

        protected TextBox Ask(string caption, int y, string text, bool secret)
        {
            var box = new TextBox { Location = new Point(120, y), Width = 360, Text = text, UseSystemPasswordChar = secret };
            Controls.Add(new Label { Text = caption, AutoSize = true, Location = new Point(16, y + 3) });
            Controls.Add(box);
            return box;
        }

        protected void Link(string text, int y, string address)
        {
            var link = new LinkLabel { Text = text, AutoSize = true, Location = new Point(16, y) };
            link.LinkClicked += delegate { OpenPage(address); };
            Controls.Add(link);
        }

        public static void OpenPage(string address)
        {
            Uri u;
            if (!Uri.TryCreate(address, UriKind.Absolute, out u) || (u.Scheme != "https" && u.Scheme != "http")) return;
            try { System.Diagnostics.Process.Start(address); } catch (System.ComponentModel.Win32Exception) { }
        }
    }

    class HomeSetup : SetupForm
    {
        public HomeSetup(Config config, HomeAssistant home) : base("Home Assistant", 268)
        {
            Status = () => home.Status;
            Say("1.  In Home Assistant, click your name at the bottom left, then Security.\r\n" +
                "2.  Under Long-lived access tokens, click Create token and name it HoboDeck.\r\n" +
                "3.  Copy the token into here, with the address you open Home Assistant at.", 14, 56);
            TextBox host = Ask("Address", 82, config.HaHost == "" ? "http://homeassistant.local:8123" : config.HaHost, false);
            TextBox token = Ask("Token", 114, "", true);
            Label note = Say(config.HaEnc == null ? "The token is stored encrypted on this PC." : "Already saved. Leave blank to keep it.", 144, 20, true);
            Say("Then choose Home Assistant for a square on the Tiles tab, and pick a light or anything else from the list. Locks can be locked from the deck but not unlocked.", 170, 40, true);
            Go.Click += delegate {
                string where = HomeAssistant.Address(host.Text), key = token.Text.Trim();
                if (where == null) { note.Text = "The address is like http://homeassistant.local:8123."; return; }
                // A saved token is only for the address it was given for.
                if (key == "" && where == config.HaHost) key = config.HaToken ?? "";
                if (key == "") { note.Text = "The token is needed too."; return; }
                host.Text = where;
                home.Save(where, key);
                note.Text = "Saved.";
            };
            Theme.Apply(this, "Home Assistant setup", "Control your home from your deck");
        }
    }

    class TwitchSetup : SetupForm
    {
        volatile bool gone;
        Twitch.Code code;

        public TwitchSetup(Config config, Twitch twitch) : base("Twitch", 322)
        {
            Status = () => twitch.Status;
            Say("Twitch needs an app registered to you. It is free, but your account must have two-factor sign-in turned on.\r\n\r\n" +
                "1.  Open the Developer Console and click Register Your Application (any name).\r\n" +
                "2.  Set the redirect to  http://localhost , and the client type to Public.\r\n" +
                "3.  Click Manage on it, and copy its Client ID into here.\r\n" +
                "4.  Click Connect, then approve HoboDeck on the Twitch page that opens.", 14, 122);
            Link("Open the Twitch Developer Console", 140, "https://dev.twitch.tv/console/apps");
            TextBox id = Ask("Client ID", 168, config.TwitchId, false);
            Label note = Say("HoboDeck may then make clips and markers and chat as you, only when you tap a tile that does.", 200, 58, true);
            FormClosed += delegate { gone = true; };
            Go.Click += delegate {
                string client = id.Text.Trim();
                if (!Regex.IsMatch(client, "^[a-z0-9]{20,40}$")) { note.Text = "The Client ID is about 30 small letters and numbers."; return; }
                Go.Enabled = false;
                note.Text = "Asking Twitch...";
                ThreadPool.QueueUserWorkItem(delegate {
                    string said;
                    try
                    {
                        code = Twitch.Begin(client);
                        Ui(() => { note.Text = "Twitch has opened in your browser. Check that it shows this code, then approve it:   " + code.User; OpenPage(code.Page); });
                        said = "The code ran out. Click Connect to try again.";
                        while (!gone && DateTime.UtcNow < code.Ends)
                        {
                            Thread.Sleep(code.Every * 1000);
                            if (gone) return;
                            if (twitch.Finish(client, code)) { said = "Done. Choose Twitch for a square on the Tiles tab."; break; }
                        }
                    }
                    catch (Exception e)
                    {
                        Log.Write("twitch sign-in: " + Http.Why(e));
                        said = Http.Code(e) == 400 || Http.Code(e) == 403 ? "Twitch did not accept that Client ID. Check it, and that the client type is Public." : "That did not work: " + Http.Why(e);
                    }
                    Ui(() => { note.Text = said; Go.Enabled = true; });
                });
            };
            Theme.Apply(this, "Twitch setup", "Clips, markers, chat and viewers on your deck");
        }

        void Ui(Action a) { if (!gone) try { BeginInvoke(a); } catch (InvalidOperationException) { } }
    }

    class CalendarSetup : SetupForm
    {
        public CalendarSetup(Config config, Calendar calendar) : base("Calendar", 372)
        {
            Status = () => calendar.Status;
            Say("Paste your calendar's private iCal address, one to a line if you have several.\r\n\r\n" +
                "Google:  Settings, your calendar, Integrate calendar, Secret address in iCal format.\r\n" +
                "Outlook.com:  Settings, Calendar, Shared calendars, Publish a calendar, ICS link.\r\n" +
                "iCloud:  the share button beside the calendar, Public Calendar, Copy Link.", 14, 92);
            var box = new TextBox { Multiline = true, AcceptsReturn = true, WordWrap = false, ScrollBars = ScrollBars.Vertical, Bounds = new Rectangle(16, 112, 464, 90), Text = config.Calendars.Replace("\r", "").Replace("\n", "\r\n") };
            Controls.Add(box);
            Label note = Say("Anyone with one of these addresses can read that calendar, so they are stored encrypted on this PC. New events can take a while to show: Google updates these addresses every few hours at worst.", 210, 60, true);
            Go.Click += delegate {
                foreach (string a in Calendar.Addresses(box.Text))
                    if (a != "" && !Regex.IsMatch(a, "^(https?|webcal)://[^/]+", RegexOptions.IgnoreCase)) { note.Text = "Each line should begin with https:// or webcal://."; return; }
                calendar.Save(box.Text);
                note.Text = box.Text.Trim() == "" ? "Removed." : "Saved.";
            };
            AcceptButton = null;   // Enter starts a new line
            Theme.Apply(this, "Calendar setup", "See your next event on your deck");
        }
    }
}
