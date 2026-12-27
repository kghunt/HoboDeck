// Alerts: something that needs seeing now fills the deck's screen until it is dismissed. Each can have up to three buttons,
// which do what a tile can do or send a reply in Discord. Also what smart tiles that act by themselves go by.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace HoboDeck
{
    class AlertRule
    {
        public string Id = Guid.NewGuid().ToString("N").Substring(0, 8);
        public string Kind = "calendar", Arg = "", Label = "";   // Label: the user's own words for the big line, or empty
        public int Colour = 3;
        public bool On = true, Sound = true, Flash = true;
        public List<TileDef> Buttons = new List<TileDef>();      // Kind may also be reply, whose Arg is what to say

        public AlertRule Copy()
        {
            var r = (AlertRule)MemberwiseClone();
            r.Buttons = Buttons.ConvertAll(b => b.Copy());
            return r;
        }

        public void Normalise()
        {
            if (string.IsNullOrEmpty(Id)) Id = Guid.NewGuid().ToString("N").Substring(0, 8);
            Arg = Arg ?? ""; Label = Label ?? "";
            if (Colour < 0 || Colour > 5) Colour = 3;
            if (Buttons == null) Buttons = new List<TileDef>();
            Buttons.RemoveAll(b => b == null);
            foreach (TileDef b in Buttons)
            {
                if (b.Kind == "reply") { b.Arg = b.Arg ?? ""; b.Label = b.Label ?? ""; continue; }
                b.Hold = b.Double = null;
                b.Normalise();
            }
            Buttons.RemoveAll(b => b.Kind == "" || (b.Kind != "reply" && Array.IndexOf(TileKinds.HoldKinds, b.Kind) < 0));
            if (Buttons.Count > Alerts.MostButtons) Buttons.RemoveRange(Alerts.MostButtons, Buttons.Count - Alerts.MostButtons);
        }
    }

    // A message Discord notifies of.
    class DiscordNote
    {
        public string Channel, Title = "", Body = "", Room = "", Server = "", Mention = "";   // Mention: you, everyone, a role, or nobody
        public bool Direct;                                                                   // to you or a group, rather than in a server

        // Says where it was sent. Discord's own title ends with the channel, such as "Sam (#general)", which is used when nothing else is known.
        public void Place(string room, string server, bool? direct)
        {
            Match m = Regex.Match(Title, @"^(.+?) \(#(.*)\)$", RegexOptions.Singleline);
            Direct = direct ?? !m.Success;
            Room = !string.IsNullOrEmpty(room) ? room : m.Success && !Direct ? m.Groups[2].Value.Split(',')[0] : "";
            Server = server ?? "";
            if (m.Success && !Direct) Title = m.Groups[1].Value;
        }
    }

    class ActiveAlert
    {
        public string Key, Title, Text, Channel;
        public AlertRule Rule;
        public DateTime Until;
        // For a program that waits: set when it has left the screen, with the label of the button that was tapped, if one was.
        public string Answer;
        public readonly ManualResetEvent Ended = new ManualResetEvent(false);
    }

    class Alerts
    {
        public const int Since = 22, MostButtons = 3;   // the first firmware that can show them
        public const double Settle = 5;   // seconds before a change counts, as OBS and the like take a moment to be asked
        public static readonly string[] Kinds = { "calendar", "dm", "countdown", "ctemp", "gtemp", "obs", "when" };
        public static readonly string[] Names = { "A calendar event is about to start", "A Discord message arrives", "A countdown finishes", "The CPU gets too hot", "The graphics card gets too hot",
                                                  "My stream or recording is in trouble", "Something else happens..." };

        public static string Name(string kind) { int i = Array.IndexOf(Kinds, kind); return i < 0 ? kind : Names[i]; }

        // The number a kind of alert goes by: minutes, or degrees.
        public static int Number(AlertRule r)
        {
            int n;
            bool minutes = r.Kind == "calendar";
            if (!int.TryParse(r.Arg, out n)) n = minutes ? 5 : r.Kind == "gtemp" ? 85 : 90;
            return minutes ? Math.Max(1, Math.Min(120, n)) : Math.Max(40, Math.Min(110, n));
        }

        // How the list names one.
        public static string Title(AlertRule r)
        {
            switch (r.Kind)
            {
                case "calendar": return "Event in " + Number(r) + (Number(r) == 1 ? " minute" : " minutes");
                case "dm": return "Discord message";
                case "countdown": return "Countdown finished";
                case "ctemp": return "CPU over " + Number(r) + " C";
                case "gtemp": return "Graphics card over " + Number(r) + " C";
                case "obs": return "Stream in trouble";
                default: return Condition(r.Arg);
            }
        }

        // A smart tile's If, in words.
        public static string Condition(string arg)
        {
            string what = Smart.What(arg), detail = Smart.Detail(arg);
            if (what == "app") return (detail == "" ? "An app" : detail) + " is open";
            if (what == "front") return (detail == "" ? "An app" : detail) + " is in front";
            if (what == "time") return "It is " + detail;
            if (what == "scene") return "OBS is showing " + detail;
            if (what == "ha") return detail.Substring(detail.IndexOf('|') + 1) + " is on";
            int i = Array.IndexOf(Smart.Args, arg);
            return i < 0 ? "Something happens" : Smart.Names[i];
        }

        // ---- What is on the deck's screen now ----

        readonly object gate = new object();
        readonly List<ActiveAlert> showing = new List<ActiveAlert>();
        int count;
        public Action Changed = delegate { };
        public Action Sound = delegate { ThreadPool.QueueUserWorkItem(delegate { System.Media.SystemSounds.Exclamation.Play(); }); };

        // The newest. Dismissing it shows the one before.
        public ActiveAlert Now(DateTime utc)
        {
            lock (gate)
            {
                Drop(a => a.Until <= utc);
                return showing.Count == 0 ? null : showing[showing.Count - 1];
            }
        }

        void Drop(Predicate<ActiveAlert> which)
        {
            foreach (ActiveAlert a in showing.FindAll(which)) { showing.Remove(a); a.Ended.Set(); }
        }

        public ActiveAlert Raise(AlertRule rule, string title, string text, string channel, TimeSpan stays)
        {
            ActiveAlert now;
            lock (gate)
            {
                // Another message in the same chat takes the place of the last, and so does another from a program with the same title.
                Drop(a => a.Rule.Id == rule.Id && a.Channel == channel);
                // Programs that send a lot push out their own first.
                if (showing.Count >= 5) { ActiveAlert old = showing.Find(a => a.Rule.Kind == "program") ?? showing[0]; Drop(a => a == old); }
                showing.Add(now = new ActiveAlert { Key = "a" + ++count, Rule = rule, Title = rule.Label.Trim() != "" ? rule.Label : title, Text = text, Channel = channel, Until = DateTime.UtcNow + stays });
            }
            Log.Write("alert: " + rule.Kind);   // never what it says
            if (rule.Sound) Sound();
            Changed();
            return now;
        }

        // Takes one off the screen and returns it, or null if it had already gone.
        public ActiveAlert Dismiss(string key, int button = -1)
        {
            lock (gate)
            {
                ActiveAlert a = showing.Find(x => x.Key == key);
                if (a == null) return null;
                if (button >= 0 && button < a.Rule.Buttons.Count) a.Answer = ButtonLabel(a.Rule.Buttons[button]);
                Drop(x => x == a);
                return a;
            }
        }

        public static string ButtonLabel(TileDef b) { return b.Label.Trim() != "" ? b.Label : b.Kind == "reply" ? b.Arg : TileKinds.Label(b); }

        public static string Line(ActiveAlert a)
        {
            string title = Text.Field(a.Title, 62), text = Text.Field(a.Text, 94);
            string line = "ALERT\t" + a.Key + "\t" + a.Rule.Colour + (a.Rule.Flash ? "" : "s") + "\t" + (title == "" ? "Alert" : title) + "\t" + text;
            foreach (TileDef b in a.Rule.Buttons) { string label = Text.Field(ButtonLabel(b), 19); line += "\t" + (label == "" ? "OK" : label); }
            return line;
        }

        // ---- Looking for things to tell of ----

        // Where each reading comes from. A temperature below zero is not known.
        public Func<double> Cpu = () => -1, Gpu = () => -1;
        public Func<string, bool> Holds = arg => false;
        public Func<List<CalendarEvent>> Events = () => null;
        public Func<TileView> Stream = () => null;          // null unless it is live or recording

        class Watch
        {
            public string Arg;
            public DateTime Bad = DateTime.MaxValue, Last = DateTime.MinValue, Born = DateTime.MaxValue;
            public bool Told;
            public HashSet<string> Seen = new HashSet<string>();
        }
        readonly Dictionary<string, Watch> watches = new Dictionary<string, Watch>();   // by rule id; only used by Check

        // True once, when something has been wrong for long enough. It has to be right again, and some time pass, to be told again.
        static bool Trip(Watch w, bool wrong, bool right, double seconds, double rest, DateTime now)
        {
            if (!wrong) w.Bad = DateTime.MaxValue;
            else if (w.Bad == DateTime.MaxValue) w.Bad = now;
            if (right && w.Told && (now - w.Last).TotalSeconds >= rest) w.Told = false;
            if (!wrong || w.Told || (now - w.Bad).TotalSeconds < seconds) return false;
            w.Told = true;
            w.Last = now;
            return true;
        }

        // Called every second or so.
        public void Check(List<AlertRule> rules, DateTime now)
        {
            foreach (string gone in new List<string>(watches.Keys)) if (!rules.Exists(r => r.Id == gone && r.On && r.Arg == watches[gone].Arg)) watches.Remove(gone);
            foreach (AlertRule r in rules)
            {
                if (!r.On) continue;
                Watch w;
                if (!watches.TryGetValue(r.Id, out w)) watches[r.Id] = w = new Watch { Arg = r.Arg };
                TimeSpan stays = TimeSpan.FromMinutes(5);
                switch (r.Kind)
                {
                    case "calendar":
                        List<CalendarEvent> events = Events();
                        if (events == null) break;
                        foreach (CalendarEvent e in events)
                        {
                            double wait = (e.Start - now).TotalMinutes;
                            if (e.AllDay || wait <= 0 || wait > Number(r) || !w.Seen.Add(e.Start.Ticks + e.Title)) continue;
                            int left = (int)Math.Ceiling(wait);
                            Raise(r, e.Title, "Starts in " + left + (left == 1 ? " minute" : " minutes") + ", at " + e.Start.ToString("HH:mm", CultureInfo.InvariantCulture), null, TimeSpan.FromMinutes(wait + 2));
                        }
                        break;
                    case "ctemp":
                    case "gtemp":
                        double t = r.Kind == "ctemp" ? Cpu() : Gpu();
                        if (t < 0) break;
                        if (Trip(w, t >= Number(r), t < Number(r) - 5, 10, 300, now)) Raise(r, r.Kind == "ctemp" ? "CPU is hot" : "Graphics card is hot", Math.Round(t) + " C, and your limit is " + Number(r) + " C", null, stays);
                        break;
                    case "obs":
                        TileView v = Stream();
                        if (Trip(w, v != null && v.Lit, v == null || !v.Lit, 5, 60, now)) Raise(r, "Stream: " + v.Value, v.Detail, null, stays);
                        break;
                    case "when":
                        bool yes = Holds(r.Arg);
                        if (w.Born == DateTime.MaxValue) w.Born = now;
                        if ((now - w.Born).TotalSeconds < Settle) w.Told = yes;   // it was so already
                        else if (Trip(w, yes, !yes, 1, 0, now)) Raise(r, Condition(r.Arg), "", null, stays);
                        break;
                }
            }
        }

        public void CountdownDone(List<AlertRule> rules, string label)
        {
            foreach (AlertRule r in rules) if (r.On && r.Kind == "countdown") Raise(r, label, "Time is up", null, TimeSpan.FromMinutes(5));
        }

        // A message rule's setting: <hide, and which: mentions, dms or only>|<servers, channels or people, with commas between>
        public static readonly string[] Which = { "", "mentions", "only", "dms" };
        public static readonly string[] WhichNames = { "All that Discord notifies me of", "Mentions and direct messages", "Only mentions", "Only direct messages" };

        public static string WhichOf(string arg) { return Array.Find(Which, w => w != "" && (arg ?? "").Split('|')[0].Split(' ').Contains(w)) ?? ""; }
        public static bool Hides(string arg) { return (arg ?? "").Split('|')[0].Split(' ').Contains("hide"); }
        public static string From(string arg) { int i = (arg ?? "").IndexOf('|'); return i < 0 ? "" : arg.Substring(i + 1); }
        public static string MessageSetting(string which, bool hides, string from) { return ((hides ? "hide " : "") + which).Trim() + (from.Trim() == "" ? "" : "|" + from.Trim()); }

        public static bool Wants(string arg, DiscordNote n)
        {
            string which = WhichOf(arg);
            bool mention = n.Mention != "";
            if (which == "dms" ? !n.Direct : which == "only" ? !mention : which == "mentions" && !mention && !n.Direct) return false;
            string[] from = From(arg).Split(',').Select(f => f.Trim().TrimStart('#', '@')).Where(f => f != "").ToArray();
            return from.Length == 0 || from.Any(f => new[] { n.Server, n.Room, n.Title }.Any(x => (x ?? "").IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0));
        }

        // "Sam mentioned you" over "My server #general: are you on?"
        public void Message(AlertRule r, DiscordNote n, int seconds)
        {
            string who = Text.Ascii(n.Title).Trim() == "" ? "Discord message" : n.Title, where = Text.Field(n.Server, 24);
            if (n.Room != "") where = (where + (n.Direct ? " " : " #") + Text.Field(n.Room, 22)).Trim();
            string body = Hides(r.Arg) ? "" : n.Body;
            Raise(r, who + (n.Mention != "" && !n.Direct ? " mentioned " + n.Mention : ""), where + (where != "" && body != "" ? ": " : "") + body, n.Channel, TimeSpan.FromSeconds(seconds));
        }

        public void Message(List<AlertRule> rules, DiscordNote n)
        {
            foreach (AlertRule r in rules) if (r.On && r.Kind == "dm" && Wants(r.Arg, n)) Message(r, n, 45);
        }
    }

    // Smart tiles that act by themselves: which part to do now, if any.
    class SelfActing
    {
        class Seen { public bool Was, Next; public DateTime Since, Born; public List<DateTime> Ran = new List<DateTime>(); public bool Stopped; }
        readonly Dictionary<string, Seen> seen = new Dictionary<string, Seen>();
        public const int Most = 6;   // changes in a minute before it is taken to be going round in circles

        // A tile that has gone, or been changed, starts afresh, so nothing happens just because it was edited.
        public void Keep(HashSet<string> keys) { foreach (string k in new List<string>(seen.Keys)) if (!keys.Contains(k)) seen.Remove(k); }

        // null for nothing to do; otherwise what the If has become.
        public bool? Look(string key, bool holds, DateTime now, out bool stopped)
        {
            Seen s;
            stopped = false;
            if (!seen.TryGetValue(key, out s)) { seen[key] = new Seen { Was = holds, Next = holds, Since = now, Born = now }; return null; }
            if ((now - s.Born).TotalSeconds < Alerts.Settle) { s.Was = s.Next = holds; return null; }
            if (s.Next != holds) { s.Next = holds; s.Since = now; }
            // Steady for a moment, so that passing over a window changes nothing.
            if (s.Stopped || s.Was == holds || (now - s.Since).TotalSeconds < 1) return null;
            s.Was = holds;
            s.Ran.RemoveAll(t => (now - t).TotalSeconds > 60);
            s.Ran.Add(now);
            if (s.Ran.Count <= Most) return holds;
            s.Stopped = stopped = true;
            return null;
        }
    }
}
