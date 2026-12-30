// Live pages: pages whose empty squares fill themselves from a list that comes and goes, such as downloads. The list is one from a
// tile pack, the Claude Code sessions on this PC, or whatever scripts send for that page. Tiles of the user's own keep their squares.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace HoboDeck
{
    // One thing in a list, as a tile.
    class LiveItem
    {
        public string Key = "", Label = "", Value = "", Detail = "", Icon = "";
        public int Bar = -1, Colour = -1;
        public bool Lit;
        public Func<string> Tap;     // returns a short note to show for a moment, or null; or there is nothing to tap
    }

    class Live
    {
        public const string Claude = "claude", Script = "script", More = "livemore";
        const string PackMark = "pack:", IdMark = "live:";

        readonly Packs packs;
        readonly Scripts scripts;
        public readonly ClaudeSessions Sessions;

        public Live(Packs packs, Scripts scripts) : this(packs, scripts, new ClaudeSessions()) { }
        public Live(Packs packs, Scripts scripts, ClaudeSessions sessions) { this.packs = packs; this.scripts = scripts; Sessions = sessions; }

        // What a page can be filled with: how the page names it, and what to call it.
        public List<KeyValuePair<string, string>> Sources()
        {
            var all = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("", "Nothing") };
            all.Add(new KeyValuePair<string, string>(Claude, "Claude Code sessions"));
            foreach (KeyValuePair<string, string> l in packs.AllLists()) all.Add(new KeyValuePair<string, string>(PackMark + l.Key, l.Value));
            all.Add(new KeyValuePair<string, string>(Script, "Tiles from scripts"));
            return all;
        }

        public string NameOf(string source)
        {
            KeyValuePair<string, string> s = Sources().Find(x => x.Key == source);
            return s.Value ?? "A tile pack that is not added";
        }

        // What there is now. When that is nothing, why says so.
        public List<LiveItem> Items(TilePage page, out string why)
        {
            if (page.Live == Claude) return Sessions.Items(out why);
            if (page.Live == Script) return scripts.Items(page.Name, out why);
            if (page.Live.StartsWith(PackMark)) return packs.Items(page.Live.Substring(PackMark.Length), out why);
            why = "Not in this version";
            return new List<LiveItem>();
        }

        // The deck has room for 23 letters. Going by the item rather than its place, a tap is never for the one that has just moved there.
        static string IdOf(string source, string key)
        {
            using (var md5 = MD5.Create()) return IdMark + BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(source + "\n" + key)), 0, 8).Replace("-", "").ToLowerInvariant();
        }

        public static bool Is(string id) { return id.StartsWith(IdMark) || id == More; }

        // The items to show: from is the first, and each how many. The last square turns to the rest when they do not all fit.
        public static void Turn(int items, int squares, int turn, out int from, out int each, out int at, out int turns)
        {
            each = items <= squares || squares < 2 ? squares : squares - 1;
            turns = squares < 2 ? 1 : Math.Max(1, (items + each - 1) / each);
            at = turn % turns;
            from = at * each;
        }

        // The deck's lines for a page's empty squares. covered are those under an open submenu, which keep their place. note is what a tap has just done.
        public List<string> Lines(TilePage page, int turn, ICollection<int> covered, Func<string, string> note)
        {
            var lines = new List<string>();
            List<int> free = Enumerable.Range(0, 6).Where(s => page.Tiles[s].Kind == "").ToList();
            if (string.IsNullOrEmpty(page.Live) || free.Count == 0) return lines;
            string why;
            List<LiveItem> items = Items(page, out why);
            if (items.Count == 0)
            {
                if (!covered.Contains(free[0])) lines.Add(Line(free[0], IdMark, new LiveItem { Label = page.Name, Detail = why ?? "Nothing here now" }, null));
                return lines;
            }
            int from, each, at, turns;
            Turn(items.Count, free.Count, turn, out from, out each, out at, out turns);
            for (int i = 0; i < each && from + i < items.Count; i++)
            {
                if (covered.Contains(free[i])) continue;
                string id = IdOf(page.Live, items[from + i].Key);
                lines.Add(Line(free[i], id, items[from + i], note(id)));
            }
            int last = free[free.Count - 1];
            if (turns > 1 && !covered.Contains(last)) lines.Add(Line(last, More, new LiveItem { Label = "More", Detail = (at + 1) + " of " + turns, Colour = 5 }, null));
            return lines;
        }

        static string Line(int slot, string id, LiveItem i, string note)
        {
            string label = Text.Field(i.Label, 30);
            IconData icon = i.Icon == "" ? null : Icons.Get(i.Icon);
            return string.Join("\t", "K", slot, id, label == "" ? "(no name)" : label, Text.Field(i.Value, 14), Text.Field(note ?? i.Detail, 22), i.Bar, i.Colour < 0 ? 0 : i.Colour, i.Lit || note != null ? 1 : 0, 0, icon == null ? "" : icon.Key, 0, 0);
        }

        // The item a tap was for, or null when it has gone.
        public LiveItem Find(TilePage page, string id)
        {
            string why;
            return string.IsNullOrEmpty(page.Live) ? null : Items(page, out why).Find(i => IdOf(page.Live, i.Key) == id);
        }
    }

    // ---- Claude Code: what its sessions on this PC are doing ----

    // Claude Code keeps a small file for each session that is running, with its name and whether it is busy, waiting or idle. These are the
    // same as "claude agents --json" says, but there without starting it every few seconds, or it having to be on the path. How far a session
    // has got is counted from its own list of steps, in its transcript. Only the steps' names and numbers are kept, and nothing is sent anywhere but to the deck.
    class ClaudeSessions
    {
        class ClaudeNow { public List<Session> Sessions = new List<Session>(); }
        class Session { public string Id, Name, Status, For; public double Since, Started; public int Done, Steps; public string Step; }

        readonly string home;
        readonly Func<int, bool> running;
        readonly Latest<ClaudeNow> latest;
        readonly Dictionary<string, Transcript> transcripts = new Dictionary<string, Transcript>();
        public Func<string> Show = () => { IntPtr w = AppWindows.Find("claude"); return w == IntPtr.Zero ? "No Claude window" : AppWindows.Bring(w) ? null : "Could not show it"; };

        public ClaudeSessions() : this(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), Running) { }

        public ClaudeSessions(string home, Func<int, bool> running)
        {
            this.home = home;
            this.running = running;
            latest = new Latest<ClaudeNow>(Read, 1.5, 10);
        }

        static bool Running(int pid) { try { using (Process p = Process.GetProcessById(pid)) return true; } catch (ArgumentException) { return false; } }

        ClaudeNow Read()
        {
            var now = new ClaudeNow();
            string folder = Path.Combine(home, "sessions");
            if (!Directory.Exists(folder)) return now;
            foreach (string file in Directory.GetFiles(folder, "*.json"))
            {
                int pid;
                if (!int.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.None, CultureInfo.InvariantCulture, out pid) || !running(pid)) continue;
                try
                {
                    object o;
                    using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var r = new StreamReader(f)) o = Http.Parse(r.ReadToEnd());
                    var s = new Session { Id = Http.Str(o, "sessionId"), Name = Http.Str(o, "name"), Status = Http.Str(o, "status"), For = Http.Str(o, "waitingFor"), Since = Number(o, "statusUpdatedAt"), Started = Number(o, "startedAt") };
                    if (s.Id == "" || s.Status == "" || now.Sessions.Exists(x => x.Id == s.Id)) continue;
                    if (s.Name == "") s.Name = Path.GetFileName(Http.Str(o, "cwd").TrimEnd('/', '\\'));
                    if (s.Status != "idle") Count(s);
                    now.Sessions.Add(s);
                }
                catch (IOException) { }      // it is just being written, or has just gone
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            foreach (string gone in transcripts.Keys.Where(k => !now.Sessions.Exists(s => s.Id == k)).ToList()) transcripts.Remove(gone);
            return now;
        }

        static double Number(object o, string name) { object v = Http.Get(o, name); return v is int || v is long || v is decimal || v is double ? Http.Num(v) : 0; }

        void Count(Session s)
        {
            Transcript t;
            if (!transcripts.TryGetValue(s.Id, out t))
            {
                if (!Regex.IsMatch(s.Id, @"^[A-Za-z0-9-]{8,64}\z")) return;
                string folder = Path.Combine(home, "projects");
                string file = !Directory.Exists(folder) ? null : Directory.GetDirectories(folder).Select(d => Path.Combine(d, s.Id + ".jsonl")).FirstOrDefault(File.Exists);
                if (file == null) return;
                transcripts[s.Id] = t = new Transcript(file);
            }
            t.Read();
            s.Done = t.Steps.Count(x => x.State == "completed");
            s.Steps = t.Steps.Count;
            Transcript.Item doing = t.Steps.Find(x => x.State == "in_progress");
            s.Step = doing == null ? null : doing.Name;
        }

        static string Ago(double since)
        {
            double m = (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMinutes - since / 60000;
            return since <= 0 || m < 1 ? "" : m < 60 ? (int)m + "m" : m < 1440 ? (int)m / 60 + "h " + (int)m % 60 + "m" : (int)m / 1440 + "d";
        }

        public List<LiveItem> Items(out string why)
        {
            ClaudeNow now = latest.Get(out why);
            var items = new List<LiveItem>();
            if (now == null) { why = why ?? "Loading"; return items; }
            // Those that need somebody come first. The rest stay in one order, so that they are easy to find again.
            foreach (Session s in now.Sessions.OrderBy(s => s.Status == "waiting" ? 0 : 1).ThenBy(s => s.Started).ThenBy(s => s.Id, StringComparer.Ordinal))
            {
                string ago = Ago(s.Since);
                var i = new LiveItem { Key = s.Id, Label = s.Name == "" ? "Claude" : s.Name, Tap = Show };
                if (s.Status == "waiting") { i.Value = "Needs you"; i.Detail = s.For == "" ? ago : char.ToUpperInvariant(s.For[0]) + s.For.Substring(1); i.Lit = true; i.Colour = 1; }
                else if (s.Status == "busy" && s.Steps > 0) { i.Value = s.Done + "/" + s.Steps; i.Detail = s.Step ?? "Working"; i.Colour = 0; }
                else if (s.Status == "busy") { i.Value = "Working"; i.Detail = ago; i.Colour = 0; }
                else { i.Value = "Ready"; i.Detail = ago == "" ? "" : "for " + ago; i.Colour = 2; }
                if (s.Steps > 0 && s.Status != "idle") i.Bar = s.Done * 100 / s.Steps;
                items.Add(i);
            }
            if (items.Count == 0) why = "No Claude sessions";
            return items;
        }
    }

    // The steps a session has set itself, followed as its transcript grows.
    class Transcript
    {
        public class Item { public string Id, Name, State; }

        const int Most = 8 << 20;      // how far back to look at first
        readonly string file;
        long at = -1;
        int made;                      // tasks so far, as they are numbered in the order they are made
        string turn;
        bool lasting;                  // tasks stay from one request to the next; the app's own list is for one
        public List<Item> Steps = new List<Item>();

        public Transcript(string file) { this.file = file; }

        public void Read()
        {
            byte[] fresh;
            using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bool first = at < 0 || f.Length < at;
                if (first) { at = Math.Max(0, f.Length - Most); Steps.Clear(); made = 0; }
                if (f.Length == at) return;
                f.Position = at;
                fresh = new byte[Math.Min(Most, f.Length - at)];
                int n = 0, got;
                while (n < fresh.Length && (got = f.Read(fresh, n, fresh.Length - n)) > 0) n += got;
                int whole = Array.LastIndexOf(fresh, (byte)'\n', n - 1 < 0 ? 0 : n - 1) + 1;
                if (whole == 0) { if (n == Most) at += n; return; }      // the line is not finished yet, or is far too long to be one of these
                at += whole;
                Array.Resize(ref fresh, whole);
            }
            foreach (string line in Encoding.UTF8.GetString(fresh).Split('\n')) Take(line);
        }

        public void Take(string line)
        {
            // Most lines are long and about something else, so only these are looked into.
            bool asked = line.Contains("\"type\":\"user\"") && !line.Contains("\"tool_result\"");
            bool steps = line.Contains("\"tool_use\"") && (line.Contains("__update_plan\"") || line.Contains("__wrap_up\"") || line.Contains("\"TodoWrite\"") || line.Contains("\"TaskCreate\"") || line.Contains("\"TaskUpdate\""));
            if ((!asked && !steps) || line.Length > 1 << 20) return;
            object o;
            try { o = Http.Parse(line); }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            if (true.Equals(Http.Get(o, "isSidechain"))) return;     // an agent's own
            string type = Http.Str(o, "type");
            var content = Http.Get(Http.Get(o, "message"), "content") as System.Collections.IList;
            if (type == "user")
            {
                string its = Http.Str(o, "promptId");
                if (its == "" || its == turn) return;
                turn = its;
                if (!lasting || Steps.TrueForAll(s => s.State == "completed")) Steps.Clear();
            }
            else if (type == "assistant" && content != null)
                foreach (object part in content) if (Http.Str(part, "type") == "tool_use") Use(Http.Str(part, "name"), Http.Get(part, "input"));
        }

        void Use(string tool, object input)
        {
            if (tool.EndsWith("__wrap_up")) { if (!lasting) Steps.Clear(); }
            else if (tool == "TodoWrite") { lasting = true; Replace(Http.Get(input, "todos")); }
            else if (tool == "TaskCreate") { lasting = true; Steps.Add(new Item { Id = (++made).ToString(CultureInfo.InvariantCulture), Name = Http.Str(input, "subject"), State = "pending" }); }
            else if (tool == "TaskUpdate")
            {
                Item i = Steps.Find(s => s.Id == Http.Str(input, "taskId"));
                string state = Http.Str(input, "status");
                if (i != null && state == "deleted") Steps.Remove(i);
                else if (i != null && state != "") i.State = state;
            }
            else if (tool.EndsWith("__update_plan"))
            {
                lasting = false;
                object items = Http.Get(input, "items");
                if (items != null) { Replace(items); return; }
                var done = Http.Get(input, "done") as System.Collections.IList;
                if (done != null) foreach (object d in done) Set(d, "completed");
                if (Http.Get(input, "start") != null) Set(Http.Get(input, "start"), "in_progress");
                if (true.Equals(Http.Get(input, "advance")))
                {
                    Steps.FindAll(s => s.State == "in_progress").ForEach(s => s.State = "completed");
                    Item next = Steps.Find(s => s.State == "pending");
                    if (next != null) next.State = "in_progress";
                }
            }
        }

        void Set(object number, string state) { int n; if (int.TryParse(Convert.ToString(number, CultureInfo.InvariantCulture), out n) && n >= 1 && n <= Steps.Count) Steps[n - 1].State = state; }

        void Replace(object items)
        {
            var list = items as System.Collections.IList;
            if (list != null) Steps = list.Cast<object>().Select(x => new Item { Id = "", Name = Http.Str(x, "content"), State = Http.Str(x, "status") }).ToList();
        }
    }
}
