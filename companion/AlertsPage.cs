// The Alerts tab: what to be told of, how it looks, and what its buttons do.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace HoboDeck
{
    class AlertsPage : CardPage
    {
        readonly Config config;
        readonly AppActions app;
        readonly List<AlertRule> rules;
        readonly Func<List<TilePage>> pages;
        bool loading;

        readonly ListBox list = new ListBox { Height = 160, IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 30, BorderStyle = BorderStyle.None, AccessibleName = "Alerts" };
        readonly NumericUpDown number = new NumericUpDown { Width = 64, AccessibleName = "Limit" };
        readonly Label unit = Value(90);
        readonly ComboBox kinds = List(230), condition = List(270), colour = List(140);
        readonly TextBox detail = new TextBox { Width = 200, AccessibleName = "Which" }, from = new TextBox { Width = 200, MaxLength = 200, AccessibleName = "Only from" }, words = new TextBox { Width = 200, MaxLength = 60, AccessibleName = "Own words" };
        readonly CheckBox on = Flip("Turned on"), sound = Flip("Make a sound on the PC"), flash = Flip("Flash the screen"), hide = Flip("Show what the message says");
        readonly Label discordState = Value(130);
        readonly Label[] does = new Label[Alerts.MostButtons];
        readonly Button remove, tryIt;
        readonly Row empty, old, limit, when, which, own, allow, about, only, shows;
        readonly Row[] buttons = new Row[Alerts.MostButtons];
        readonly Card chosen, acts;
        string[] conditions = new string[0];

        public AlertsPage(Config config, AppActions app, Func<List<TilePage>> pages)
        {
            this.config = config;
            this.app = app;
            this.pages = pages;
            rules = config.AlertsNow.ConvertAll(r => r.Copy());

            Card c = Group(First, "Alerts");
            c.Add(null, "An alert fills the deck's screen, whatever page it is on. Tap it and it goes away. It can also have buttons.");
            old = c.Add("Your deck needs new firmware", "It shows alerts from firmware " + Alerts.Since + ".", Press("Update...", 90, delegate { DeckInfo d = Old(); if (d != null) app.UpdateDeck(d.Id); }));
            list.DrawItem += (s, e) => {
                if (e.Index < 0 || e.Index >= rules.Count) return;
                AlertRule r = rules[e.Index];
                e.Graphics.FillRectangle(Brushes.White, e.Bounds);
                if ((e.State & DrawItemState.Selected) != 0) using (var fill = new SolidBrush(Color.FromArgb(228, 231, 255))) e.Graphics.FillRectangle(fill, e.Bounds);
                TextRenderer.DrawText(e.Graphics, Alerts.Title(r), e.Font, new Rectangle(e.Bounds.X + 8, e.Bounds.Y, e.Bounds.Width - 50, e.Bounds.Height), r.On ? Theme.Ink : Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                if (!r.On) TextRenderer.DrawText(e.Graphics, "Off", e.Font, new Rectangle(e.Bounds.Right - 42, e.Bounds.Y, 38, e.Bounds.Height), Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
            };
            list.SelectedIndexChanged += delegate { if (!loading) ShowRule(); };
            c.Fill(list);
            Button add = null;
            add = Press("Add an alert...", 130, delegate {
                var menu = new ContextMenuStrip();
                foreach (string k in Alerts.Kinds) { string kind = k; menu.Items.Add(Alerts.Name(k), null, delegate { AddRule(kind); }); }
                menu.Show(add, new Point(0, add.Height));
            });
            remove = Press("Remove", 90, delegate {
                if (list.SelectedIndex < 0) return;
                int at = list.SelectedIndex;
                rules.RemoveAt(at);
                Save();
                Fill(Math.Min(at, rules.Count - 1));
            });
            tryIt = Press("Show it now", 110, delegate { AlertRule r = Now; if (r != null) app.TryAlert(r.Copy()); });
            c.Add(null, null, tryIt, add, remove);

            c = acts = Group(First, "Its buttons");
            for (int i = 0; i < buttons.Length; i++)
            {
                int n = i;
                buttons[i] = c.Add("Button " + (i + 1), null, does[i] = Value(190), Press("Set...", 70, delegate { SetButton(n); }));
            }

            c = chosen = Group(Second, "This alert");
            c.Fill(on);
            on.CheckedChanged += delegate { Edit(r => r.On = on.Checked); };
            limit = c.Add("When it reaches", null, number, unit);
            number.ValueChanged += delegate { Edit(r => r.Arg = ((int)number.Value).ToString()); };
            when = c.Add("When", null, condition);
            condition.SelectedIndexChanged += delegate { if (condition.SelectedIndex >= 0) { Edit(r => r.Arg = conditions[condition.SelectedIndex]); if (!loading) ShowRule(); } };
            which = c.Add("Which", "", detail);
            detail.TextChanged += delegate { Edit(r => r.Arg = Smart.What(r.Arg) + "|" + detail.Text.Trim()); };
            allow = c.Add("Discord", "Discord asks you once to let HoboDeck see your notifications. They are shown and forgotten, never saved.", discordState, Press("Allow...", 80, delegate { app.AllowMessages(); }));
            foreach (string n in Alerts.WhichNames) kinds.Items.Add(n);
            about = c.Add("Tell me about", null, kinds);
            kinds.SelectedIndexChanged += delegate { EditMessages(); };
            only = c.Add("Only from", "Servers, channels or people, with commas between. Blank is all.", from);
            from.TextChanged += delegate { EditMessages(); };
            shows = c.Fill(hide);
            hide.CheckedChanged += delegate { EditMessages(); };
            own = c.Add("Your own words", "Shown large. Blank says what happened.", words);
            words.TextChanged += delegate { Edit(r => r.Label = words.Text); };
            foreach (string n in TileKinds.ColourNames) colour.Items.Add(n);
            c.Add("Colour", null, colour);
            colour.SelectedIndexChanged += delegate { Edit(r => r.Colour = colour.SelectedIndex); };
            c.Fill(flash);
            flash.CheckedChanged += delegate { Edit(r => r.Flash = flash.Checked); };
            c.Fill(sound);
            sound.CheckedChanged += delegate { Edit(r => r.Sound = sound.Checked); };
            empty = Group(Second, null).Add("No alert chosen", "Add one on the left. None of them is on until you do.");

            Fill(0);
            var timer = new Timer { Interval = 1000, Enabled = true };
            timer.Tick += delegate { if (Visible) ShowState(); };
            Disposed += delegate { timer.Dispose(); };
            VisibleChanged += delegate { if (Visible) ShowRule(); };
        }

        AlertRule Now { get { return list.SelectedIndex >= 0 && list.SelectedIndex < rules.Count ? rules[list.SelectedIndex] : null; } }
        DeckInfo Old() { return app.Decks().Find(d => d.Firmware > 0 && d.Firmware < Alerts.Since); }

        void Save() { config.SetAlerts(rules); app.AlertsChanged(); }

        void Edit(Action<AlertRule> change)
        {
            AlertRule r = Now;
            if (loading || r == null) return;
            change(r);
            Save();
            list.Invalidate();
        }

        void EditMessages() { Edit(r => r.Arg = Alerts.MessageSetting(Alerts.Which[Math.Max(0, kinds.SelectedIndex)], !hide.Checked, from.Text)); }

        internal void AddRule(string kind)
        {
            var r = new AlertRule { Kind = kind, Arg = kind == "when" ? Smart.Args[0] : "", Colour = kind == "dm" || kind == "calendar" ? 0 : kind == "countdown" ? 2 : 3 };
            if (kind != "when" && kind != "dm" && kind != "obs" && kind != "countdown") r.Arg = Alerts.Number(r).ToString();
            rules.Add(r);
            Save();
            Fill(rules.Count - 1);
        }

        void Fill(int select)
        {
            loading = true;
            list.Items.Clear();
            foreach (AlertRule r in rules) list.Items.Add(Alerts.Title(r));
            if (select >= 0 && select < rules.Count) list.SelectedIndex = select;
            loading = false;
            ShowRule();
        }

        void ShowRule()
        {
            AlertRule r = Now;
            Show(r != null, chosen, acts);
            Show(r == null, empty);
            remove.Enabled = tryIt.Enabled = r != null;
            if (r != null)
            {
                loading = true;
                on.Checked = r.On;
                sound.Checked = r.Sound;
                flash.Checked = r.Flash;
                words.Text = r.Label;
                colour.SelectedIndex = r.Colour;
                bool counts = r.Kind == "calendar" || r.Kind == "ctemp" || r.Kind == "gtemp";
                Show(counts, limit);
                if (counts)
                {
                    number.Minimum = r.Kind == "calendar" ? 1 : 40;
                    number.Maximum = r.Kind == "calendar" ? 120 : 110;
                    number.Value = Alerts.Number(r);
                    unit.Text = r.Kind == "calendar" ? "minutes before" : "degrees C";
                    limit.Title.Text = r.Kind == "calendar" ? "Tell me" : "When it reaches";
                }
                Show(r.Kind == "when", when);
                bool typed = r.Kind == "when" && Smart.Typed(r.Arg);
                Show(typed, which);
                if (r.Kind == "when")
                {
                    string[] names = TilesForm.Conditions(r.Arg, app, out conditions);
                    condition.Items.Clear();
                    condition.Items.AddRange(names);
                    condition.SelectedIndex = Array.IndexOf(conditions, r.Arg);
                    if (typed && !detail.Focused) detail.Text = Smart.Detail(r.Arg);
                    if (typed) Say(which, Smart.What(r.Arg) == "time" ? "Two times, such as 18:00-23:00. It tells you at the first." : "The app's program, such as obs64.exe.");
                }
                Show(r.Kind == "dm", allow, about, only, shows);
                if (r.Kind == "dm")
                {
                    hide.Checked = !Alerts.Hides(r.Arg);
                    kinds.SelectedIndex = Array.IndexOf(Alerts.Which, Alerts.WhichOf(r.Arg));
                    if (!from.Focused) from.Text = Alerts.From(r.Arg);
                }
                for (int i = 0; i < buttons.Length; i++)
                {
                    Show(i <= r.Buttons.Count, buttons[i]);
                    does[i].Text = i < r.Buttons.Count ? Alerts.ButtonLabel(r.Buttons[i]) : "None";
                }
                loading = false;
            }
            ShowState();
        }

        void ShowState()
        {
            Show(Old() != null, old);
            string state = app.MessagesStatus();
            if (discordState.Text != state) discordState.Text = state;
            Arrange();
        }

        void SetButton(int i)
        {
            AlertRule r = Now;
            if (r == null) return;
            TileDef was = i < r.Buttons.Count ? r.Buttons[i] : null;
            using (var f = new AlertButtonForm(was, r.Kind == "dm", pages()))
            {
                if (f.ShowDialog(FindForm()) != DialogResult.OK) return;
                if (was != null) r.Buttons.RemoveAt(i);
                if (f.Result != null) r.Buttons.Insert(Math.Min(i, r.Buttons.Count), f.Result);
            }
            Save();
            ShowRule();
        }
    }

    // What one of an alert's buttons does.
    class AlertButtonForm : Form
    {
        static readonly string[] Kinds = { "", "reply", "open", "webhook", "keys", "macro", "tile" };
        static readonly string[] Names = { "Nothing (no button)", "Reply in Discord", "Open an app, file or website", "Call a web address", "Press a keyboard shortcut", "Several steps, one to a line", "The same as one of my tiles" };

        public TileDef Result { get; private set; }
        readonly ComboBox kind = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList }, tile = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly TextBox label = new TextBox { MaxLength = 19 }, arg = new TextBox { Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical };
        readonly Label caption = new Label { AutoSize = true }, hint = new Label(), labelCaption = new Label { Text = "On the button", AutoSize = true };
        readonly List<string> kinds = new List<string>();
        readonly List<TileDef> tiles = new List<TileDef>();

        public AlertButtonForm(TileDef was, bool reply, List<TilePage> pages)
        {
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(440, 330);
            for (int i = 0; i < Kinds.Length; i++) if (Kinds[i] != "reply" || reply) { kinds.Add(Kinds[i]); kind.Items.Add(Names[i]); }
            bool known = was == null || kinds.Contains(was.Kind);
            if (!known) { tiles.Add(was.Copy()); tile.Items.Add(TileKinds.Label(was) + " (now)"); }
            foreach (TilePage p in pages)
                foreach (TileDef t in p.Tiles)
                {
                    foreach (TileDef one in t.Kind == "submenu" && t.Sub != null ? t.Sub : new List<TileDef> { t })
                        if (one.Kind != "" && Array.IndexOf(TileKinds.HoldKinds, one.Kind) >= 0) { tiles.Add(one.Copy()); tile.Items.Add(p.Name + ": " + TileKinds.Label(one)); }
                }
            kind.SetBounds(16, 16, 408, 24);
            caption.Location = new Point(13, 52);
            arg.SetBounds(16, 73, 408, 92);
            tile.SetBounds(16, 73, 408, 24);
            hint.SetBounds(13, 170, 411, 64);
            labelCaption.Location = new Point(13, 238);
            label.SetBounds(16, 258, 200, 24);
            var ok = new Button { Text = "OK", Bounds = new Rectangle(248, 288, 84, 30) };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(340, 288, 84, 30) };
            Controls.AddRange(new Control[] { kind, caption, arg, tile, hint, labelCaption, label, ok, cancel });
            CancelButton = cancel;
            kind.SelectedIndexChanged += delegate { ShowKind(); };
            tile.SelectedIndexChanged += delegate { if (label.Text == "" && tile.SelectedIndex >= 0) label.Text = Text_(TileKinds.Label(tiles[tile.SelectedIndex])); };
            ok.Click += delegate {
                string why = Take();
                if (why != null) { hint.Text = why; return; }
                DialogResult = DialogResult.OK;
            };
            if (was != null) { label.Text = Text_(was.Label); if (known) arg.Text = was.Arg.Replace("\r", "").Replace("\n", "\r\n"); }
            if (tile.Items.Count > 0) { string keep = label.Text; tile.SelectedIndex = 0; label.Text = keep; }
            kind.SelectedIndex = was == null ? (reply ? 1 : 2) : kinds.IndexOf(known ? was.Kind : "tile");
            Theme.Apply(this, "Alert button", null);
        }

        static string Text_(string s) { return s.Length > 19 ? s.Substring(0, 19) : s; }

        void ShowKind()
        {
            string k = kinds[kind.SelectedIndex];
            bool typed = k != "" && k != "tile";
            arg.Visible = typed;
            tile.Visible = k == "tile";
            caption.Visible = labelCaption.Visible = label.Visible = k != "";
            caption.Text = k == "reply" ? "What to say" : k == "open" ? "The app, file or address" : k == "webhook" ? "The address, on a line of its own" : k == "keys" ? "The shortcut, such as Ctrl+Shift+M" : k == "macro" ? "Steps" : "Which tile";
            hint.Text = k == "" ? "" : k == "reply" ? "Discord lets no other app send messages for you. So this opens the chat, types your words, presses Enter and goes back to what you were doing. A full-screen game may minimise for a moment."
                      : k == "webhook" ? "Sends a POST. Put GET in front of the address for that, headers on the lines under it, then a blank line and the body, as in a webhook tile."
                      : k == "macro" ? Macro.Help : k == "tile" ? "It is copied, so changing the tile later leaves the button as it is. For something not listed, make a tile for it first." : "";
        }

        // Makes the result. Returns what is wrong, or null.
        internal string Take()
        {
            string k = kinds[kind.SelectedIndex], text = arg.Text.Replace("\r", "").Trim();
            Result = null;
            if (k == "") return null;
            if (k == "tile")
            {
                if (tile.SelectedIndex < 0) return "None of your tiles can be used. Make one on the Tiles tab first.";
                Result = tiles[tile.SelectedIndex].Copy();
                Result.Hold = Result.Double = null;
            }
            else
            {
                if (text == "") return "Fill in the box first.";
                if (k == "keys" && Keyboard.Parse(text) == null) return "That shortcut is not understood. Write it like Ctrl+Shift+M.";
                string bad = k == "macro" ? Macro.Problem(text) : null;
                if (bad != null) return "This step is not understood: " + bad;
                if (k == "reply") text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
                Result = new TileDef { Kind = k, Arg = text };
            }
            Result.Label = label.Text.Trim();
            return null;
        }
    }
}
