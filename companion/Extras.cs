// More tiles: clock, date, stopwatch, countdown, network speed, audio output switch, macros, toggles and web/file values.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace HoboDeck
{
    // What a tile shows, filled in by Extras.Describe.
    class TileView
    {
        public string Value = "", Detail = "";
        public int Bar = -1;
        public bool Lit;
        public string Label;      // instead of the tile's own, such as a song's name
        public IconData Icon;     // instead of the usual one, such as album art
        public int Colour = -1;   // instead of the tile's own
    }

    class Extras
    {
        public static readonly string[] Kinds = { "clock", "date", "timer", "countdown", "net", "audioout", "macro", "toggle", "web", "webhook", "sound", "soundstop", "monitor" };

        // Stopwatches, countdowns and toggles, by tile id. They start afresh when HoboDeck restarts.
        class Timing { public DateTime Started; public TimeSpan Before, Length; public string Label; public bool Running, Done, Beeped; }
        readonly Dictionary<string, Timing> timing = new Dictionary<string, Timing>();
        readonly Dictionary<string, bool> toggles = new Dictionary<string, bool>();
        public readonly NetSpeed Net = new NetSpeed();
        readonly Fetcher fetcher = new Fetcher();

        public static bool IsExtra(string kind) { return Array.IndexOf(Kinds, kind) >= 0; }
        public static bool Tappable(string kind) { return kind == "timer" || kind == "countdown" || kind == "audioout" || kind == "macro" || kind == "toggle" || kind == "webhook" || kind == "sound" || kind == "soundstop" || kind == "monitor"; }

        // Two tiles have changed places: a running stopwatch or a lit toggle goes with its tile.
        public void Swap(string a, string b)
        {
            lock (timing) Swap(timing, a, b);
            lock (toggles) Swap(toggles, a, b);
            SoundBoard.Stop(a);
            SoundBoard.Stop(b);
        }

        public static void Swap<T>(Dictionary<string, T> d, string a, string b)
        {
            T x, y;
            bool hadA = d.TryGetValue(a, out x), hadB = d.TryGetValue(b, out y);
            d.Remove(a);
            d.Remove(b);
            if (hadA) d[b] = x;
            if (hadB) d[a] = y;
        }

        // With an alert for countdowns, that makes the sound instead, whether or not the tile is on show.
        public volatile bool Announced;

        // The names of the countdowns that have finished since the last look.
        public List<string> JustDone()
        {
            var done = new List<string>();
            lock (timing)
                foreach (Timing t in timing.Values)
                {
                    if (t.Length <= TimeSpan.Zero || t.Beeped || !(t.Done || (t.Running && Elapsed(t) >= t.Length))) continue;
                    t.Running = false;
                    t.Done = t.Beeped = true;
                    done.Add(t.Label);
                }
            return done;
        }

        Timing Get(string id)
        {
            Timing t;
            if (!timing.TryGetValue(id, out t)) timing[id] = t = new Timing();
            return t;
        }

        static TimeSpan Elapsed(Timing t) { return t.Before + (t.Running ? DateTime.UtcNow - t.Started : TimeSpan.Zero); }

        // Runs a tap. Returns a short note to show for a moment, or null.
        public string Tap(string id, TileDef d)
        {
            switch (d.Kind)
            {
                case "timer":
                    lock (timing)
                    {
                        // Tap to start, tap to pause, tap again to reset.
                        Timing t = Get(id);
                        if (t.Running) { t.Before = Elapsed(t); t.Running = false; }
                        else if (t.Before > TimeSpan.Zero) t.Before = TimeSpan.Zero;
                        else { t.Started = DateTime.UtcNow; t.Running = true; }
                    }
                    return null;
                case "countdown":
                    lock (timing)
                    {
                        // Tap to start, tap to cancel; once done, tap to reset.
                        Timing t = Get(id);
                        if (t.Running || t.Done) { t.Running = t.Done = false; t.Before = TimeSpan.Zero; }
                        else { t.Started = DateTime.UtcNow; t.Running = true; t.Beeped = false; t.Length = Duration(d.Arg); t.Label = TileKinds.Label(d); }
                    }
                    return null;
                case "audioout": return AudioOutputs.Next(d.Arg);
                case "macro": Macro.Run(d.Arg); return null;
                case "webhook": return Webhook.Send(d.Arg);
                case "sound": return SoundBoard.Tap(id, d.Arg);
                case "soundstop": SoundBoard.StopAll(); return null;
                case "monitor": return SecondScreen.Tap(d.Arg);
                case "toggle":
                    bool on;
                    lock (toggles) { toggles.TryGetValue(id, out on); on = !on; toggles[id] = on; }
                    string[] halves = Macro.Halves(d.Arg);
                    Macro.Run(on ? halves[0] : halves[1]);
                    return null;
            }
            return null;
        }

        public TileView Describe(string id, TileDef d)
        {
            var v = new TileView();
            DateTime now = DateTime.Now;
            switch (d.Kind)
            {
                case "clock":
                    v.Value = d.Arg == "12h" ? now.ToString("h:mm tt", CultureInfo.InvariantCulture) : now.ToString("HH:mm");
                    v.Detail = now.ToString("ddd d MMM", CultureInfo.InvariantCulture);
                    break;
                case "date":
                    v.Value = now.ToString("d MMM", CultureInfo.InvariantCulture);
                    v.Detail = now.ToString("yyyy");
                    break;
                case "timer":
                    lock (timing)
                    {
                        Timing t = Get(id);
                        v.Value = Clock(Elapsed(t));
                        v.Detail = t.Running ? "Tap to pause" : t.Before > TimeSpan.Zero ? "Tap to reset" : "Tap to start";
                        v.Lit = t.Running;
                    }
                    break;
                case "countdown":
                    TimeSpan length = Duration(d.Arg);
                    lock (timing)
                    {
                        Timing t = Get(id);
                        TimeSpan left = length - Elapsed(t);
                        if (t.Running && left <= TimeSpan.Zero) { t.Running = false; t.Done = true; }
                        if (t.Done)
                        {
                            v.Value = "0:00";
                            v.Detail = "Done! Tap to reset";
                            v.Bar = 0;
                            v.Lit = true;
                            if (!t.Beeped && !Announced) { t.Beeped = true; ThreadPool.QueueUserWorkItem(delegate { Beep(); }); }
                        }
                        else
                        {
                            if (!t.Running) left = length;
                            // Rounded up, so it shows 0:01 until the very end.
                            v.Value = Clock(TimeSpan.FromSeconds(Math.Ceiling(left.TotalSeconds)));
                            v.Detail = t.Running ? "Tap to cancel" : "Tap to start";
                            v.Bar = length.TotalSeconds > 0 ? (int)Math.Round(100 * left.TotalSeconds / length.TotalSeconds) : 0;
                        }
                    }
                    break;
                case "net":
                    double down, up;
                    if (!Net.Latest(out down, out up)) { v.Value = "--"; break; }
                    if (d.Arg == "up") { v.Value = Mbits(up); v.Detail = "Mb/s up"; }
                    else if (d.Arg == "down") { v.Value = Mbits(down); v.Detail = "Mb/s down"; }
                    else { v.Value = Mbits(down); v.Detail = "Mb/s down, " + Mbits(up) + " up"; }
                    break;
                case "audioout":
                    string name = AudioOutputs.CurrentName();
                    v.Detail = name ?? "No output";
                    break;
                case "sound":
                    v.Lit = SoundBoard.IsPlaying(id);
                    v.Detail = v.Lit ? "Playing" : "";
                    break;
                case "monitor":
                    v.Detail = SecondScreen.Detail(d.Arg);
                    break;
                case "webhook":
                    v.Detail = Webhook.Describe(d.Arg);
                    break;
                case "toggle":
                    bool on;
                    lock (toggles) toggles.TryGetValue(id, out on);
                    v.Detail = on ? "On" : "Off";
                    v.Lit = on;
                    break;
                case "web":
                    string[] lines = Lines(d.Arg);
                    string detail, error;
                    string value = fetcher.Latest(lines[0], lines[1], lines[2], out detail, out error);
                    if (value == null) { v.Value = "--"; v.Detail = error ?? "Loading"; v.Lit = error != null; }
                    else { v.Value = value; v.Detail = detail ?? ""; }
                    break;
            }
            return v;
        }

        // Up to three lines of a tile's setting, missing ones empty.
        public static string[] Lines(string arg)
        {
            string[] got = (arg ?? "").Replace("\r", "").Split('\n');
            var lines = new string[3];
            for (int i = 0; i < 3; i++) lines[i] = i < got.Length ? got[i].Trim() : "";
            return lines;
        }

        static string Clock(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            return t.TotalHours >= 1 ? string.Format("{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
                                     : string.Format("{0}:{1:00}", t.Minutes, t.Seconds);
        }

        static string Mbits(double bytesPerSecond)
        {
            double mb = bytesPerSecond * 8 / 1000000;
            return mb.ToString(mb < 10 ? "0.0" : "0", CultureInfo.InvariantCulture);
        }

        // "5:00", "1:30:00", "90" (seconds) or "10m"; five minutes if it cannot be read.
        public static TimeSpan Duration(string text)
        {
            text = (text ?? "").Trim().ToLowerInvariant();
            double n;
            if (text.EndsWith("m") && double.TryParse(text.TrimEnd('m'), NumberStyles.Float, CultureInfo.InvariantCulture, out n)) return TimeSpan.FromMinutes(n);
            if (text.EndsWith("h") && double.TryParse(text.TrimEnd('h'), NumberStyles.Float, CultureInfo.InvariantCulture, out n)) return TimeSpan.FromHours(n);
            if (text.EndsWith("s")) text = text.TrimEnd('s');
            string[] parts = text.Split(':');
            int total = 0;
            foreach (string p in parts)
            {
                int k;
                if (!int.TryParse(p.Trim(), out k) || k < 0) return TimeSpan.FromMinutes(5);
                total = total * 60 + k;
            }
            return total > 0 ? TimeSpan.FromSeconds(total) : TimeSpan.FromMinutes(5);
        }

        static void Beep()
        {
            for (int i = 0; i < 3; i++) { System.Media.SystemSounds.Exclamation.Play(); Thread.Sleep(700); }
        }
    }

    // Bytes per second in and out, over every network adapter, as Task Manager counts them.
    class NetSpeed
    {
        Dictionary<string, CounterSample> lastIn = new Dictionary<string, CounterSample>(), lastOut = new Dictionary<string, CounterSample>();
        double down = -1, up = -1;

        public bool Latest(out double down, out double up)
        {
            down = this.down;
            up = this.up;
            return down >= 0;
        }

        public void Sample()
        {
            InstanceDataCollectionCollection data = new PerformanceCounterCategory("Network Interface").ReadCategory();
            down = Sum(data, "Bytes Received/sec", ref lastIn);
            up = Sum(data, "Bytes Sent/sec", ref lastOut);
        }

        static double Sum(InstanceDataCollectionCollection data, string counter, ref Dictionary<string, CounterSample> last)
        {
            if (!data.Contains(counter)) return -1;
            var now = new Dictionary<string, CounterSample>();
            double total = 0;
            bool any = false;
            foreach (InstanceData d in data[counter].Values)
            {
                now[d.InstanceName] = d.Sample;
                CounterSample before;
                if (!last.TryGetValue(d.InstanceName, out before)) continue;
                total += Math.Max(0, CounterSample.Calculate(before, d.Sample));
                any = true;
            }
            last = now;
            return any ? total : -1;
        }
    }

    // Fetches a web address or reads a file in the background: every 10 seconds for the web, every 2 for a file.
    class Fetcher
    {
        class Result { public string Text, Error; public DateTime Started; public bool Busy; }
        readonly Dictionary<string, Result> results = new Dictionary<string, Result>();

        // .NET Framework only offers old TLS versions unless told otherwise, and most sites refuse those.
        static Fetcher() { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; }

        // The value (and a second value for the detail line) at the JSON paths given, or the first line of text.
        public string Latest(string address, string valuePath, string detailPath, out string detail, out string error)
        {
            detail = null;
            error = null;
            if (address == "") { error = "No address"; return null; }
            bool web = address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            Result r;
            string text;
            lock (results)
            {
                if (!results.TryGetValue(address, out r)) results[address] = r = new Result();
                if (!r.Busy && DateTime.UtcNow - r.Started >= TimeSpan.FromSeconds(web ? 10 : 2))
                {
                    r.Busy = true;
                    r.Started = DateTime.UtcNow;
                    ThreadPool.QueueUserWorkItem(delegate { Fetch(address, web, r); });
                }
                text = r.Text;
                error = r.Error;
            }
            if (text == null) return null;
            if (valuePath == "" && detailPath == "")
            {
                // Plain text: the first line, and the second as the detail. "value|detail" also works.
                string[] lines = text.Replace("\r", "").Trim().Split('\n');
                string first = lines[0].Trim();
                int bar = first.IndexOf('|');
                if (bar >= 0) { detail = first.Substring(bar + 1).Trim(); return first.Substring(0, bar).Trim(); }
                if (lines.Length > 1) detail = lines[1].Trim();
                return first;
            }
            object json;
            try { json = new JavaScriptSerializer().DeserializeObject(text); }
            catch (ArgumentException) { error = "Not JSON"; return null; }
            if (detailPath != "") detail = Format(Find(json, detailPath));
            string value = valuePath == "" ? null : Format(Find(json, valuePath));
            if (value == null && valuePath != "") { error = "Not found"; return null; }
            return value ?? "";
        }

        void Fetch(string address, bool web, Result r)
        {
            string text = null, error = null;
            try
            {
                if (web)
                {
                    var request = (HttpWebRequest)WebRequest.Create(address);
                    request.Timeout = request.ReadWriteTimeout = 8000;
                    request.UserAgent = "HoboDeck";
                    request.Accept = "application/json, text/plain, */*";
                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        var buffer = new char[1 << 20];   // a megabyte is plenty for one value
                        int n = reader.ReadBlock(buffer, 0, buffer.Length);
                        text = new string(buffer, 0, n);
                    }
                }
                else
                {
                    string path = Environment.ExpandEnvironmentVariables(address.Trim('"'));
                    using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(s, Encoding.UTF8))
                    {
                        var buffer = new char[1 << 20];
                        int n = reader.ReadBlock(buffer, 0, buffer.Length);
                        text = new string(buffer, 0, n);
                    }
                }
            }
            catch (WebException e)
            {
                var response = e.Response as HttpWebResponse;
                error = response != null ? "Error " + (int)response.StatusCode : e.Status == WebExceptionStatus.Timeout ? "Timeout" : "Offline";
            }
            catch (FileNotFoundException) { error = "No such file"; }
            catch (DirectoryNotFoundException) { error = "No such file"; }
            catch (UriFormatException) { error = "Bad address"; }
            catch (Exception e) { error = "Failed"; Log.Write("web tile: " + e.GetType().Name); }
            lock (results)
            {
                // A failure shows its reason rather than a value that may be stale.
                r.Text = text;
                r.Error = error;
                r.Busy = false;
            }
        }

        // Follows a path such as current.temperature_2m, items[0].name or items.0.name.
        internal static object Find(object json, string path)
        {
            object at = json;
            foreach (string raw in path.Replace("[", ".").Replace("]", "").Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string part = raw.Trim();
                var map = at as IDictionary<string, object>;
                if (map != null)
                {
                    object next;
                    if (!map.TryGetValue(part, out next)) return null;
                    at = next;
                    continue;
                }
                var list = at as IList;
                int index;
                if (list != null && int.TryParse(part, out index) && index >= 0 && index < list.Count) { at = list[index]; continue; }
                return null;
            }
            return at;
        }

        internal static string Format(object o)
        {
            if (o == null) return null;
            if (o is bool) return (bool)o ? "Yes" : "No";
            if (o is decimal || o is double || o is float)
            {
                double d = Convert.ToDouble(o, CultureInfo.InvariantCulture);
                return d.ToString(Math.Abs(d) >= 100 ? "0" : Math.Abs(d) >= 10 ? "0.#" : "0.##", CultureInfo.InvariantCulture);
            }
            if (o is IDictionary<string, object> || (o is IList && !(o is string))) return "...";
            return Convert.ToString(o, CultureInfo.InvariantCulture);
        }
    }

    // A web request written like an HTTP message: "POST https://...", then headers, a blank line and the body.
    static class Webhook
    {
        class Request { public string Method = "POST", Url, Body = ""; public List<KeyValuePair<string, string>> Headers = new List<KeyValuePair<string, string>>(); }

        static Request Parse(string arg)
        {
            string[] lines = (arg ?? "").Replace("\r", "").Split('\n');
            var r = new Request();
            int i = 0;
            while (i < lines.Length && lines[i].Trim() == "") i++;
            if (i == lines.Length) return null;
            string first = lines[i++].Trim();
            int sp = first.IndexOf(' ');
            if (sp > 0 && !first.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                r.Method = first.Substring(0, sp).ToUpperInvariant();
                first = first.Substring(sp + 1).Trim();
            }
            r.Url = first;
            for (; i < lines.Length && lines[i].Trim() != ""; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0) r.Headers.Add(new KeyValuePair<string, string>(lines[i].Substring(0, colon).Trim(), lines[i].Substring(colon + 1).Trim()));
            }
            if (i < lines.Length) r.Body = string.Join("\n", lines, i + 1, lines.Length - i - 1).Trim();
            Uri uri;
            if (!Uri.TryCreate(r.Url, UriKind.Absolute, out uri) || (uri.Scheme != "http" && uri.Scheme != "https")) return null;
            return r;
        }

        // Its parts, if it is simple enough for the deck to send by itself: not encrypted, and with no headers of its own, as those are often keys.
        public static bool Plain(string arg, out string method, out string address, out string path, out string body)
        {
            Request r = Parse(arg);
            method = address = path = body = "";
            if (r == null) return false;
            Uri u = new Uri(r.Url);
            string usual = r.Body.StartsWith("{") || r.Body.StartsWith("[") ? "application/json" : "text/plain";
            foreach (KeyValuePair<string, string> h in r.Headers)
                if (!h.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase) || !h.Value.StartsWith(usual, StringComparison.OrdinalIgnoreCase)) return false;
            if (u.Scheme != "http" || u.UserInfo != "" || u.HostNameType == UriHostNameType.IPv6 || !System.Text.RegularExpressions.Regex.IsMatch(r.Method, "^[A-Z]{3,7}\\z")) return false;
            method = r.Method;
            address = u.IsDefaultPort ? u.Host : u.Host + ":" + u.Port;
            path = u.PathAndQuery;
            body = r.Method == "GET" ? "" : r.Body;
            return true;
        }

        // What the tile shows under its label: the method and the site, such as "POST homeassistant.local".
        public static string Describe(string arg)
        {
            Request r = Parse(arg);
            return r == null ? "No address" : r.Method + " " + new Uri(r.Url).Host;
        }

        // Sends it; returns "Sent", or why not, for the tile to show for a moment.
        public static string Send(string arg)
        {
            Request r = Parse(arg);
            if (r == null) return "No address";
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(r.Url);
                request.Method = r.Method;
                request.ServicePoint.Expect100Continue = false;   // send the body straight away
                request.Timeout = request.ReadWriteTimeout = 8000;
                request.UserAgent = "HoboDeck";
                string type = null;
                foreach (KeyValuePair<string, string> h in r.Headers)
                {
                    // HttpWebRequest wants these through its own properties.
                    switch (h.Key.ToLowerInvariant())
                    {
                        case "content-type": type = h.Value; break;
                        case "accept": request.Accept = h.Value; break;
                        case "user-agent": request.UserAgent = h.Value; break;
                        default: request.Headers[h.Key] = h.Value; break;
                    }
                }
                if (r.Body != "" && r.Method != "GET")
                {
                    if (type == null) type = r.Body.StartsWith("{") || r.Body.StartsWith("[") ? "application/json" : "text/plain; charset=utf-8";
                    request.ContentType = type;
                    byte[] body = Encoding.UTF8.GetBytes(r.Body);
                    request.ContentLength = body.Length;
                    using (Stream s = request.GetRequestStream()) s.Write(body, 0, body.Length);
                }
                else if (r.Method == "POST" || r.Method == "PUT") request.ContentLength = 0;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    Log.Write("webhook " + r.Method + " " + new Uri(r.Url).Host + ": " + (int)response.StatusCode);
                    return "Sent";
                }
            }
            catch (WebException e)
            {
                var response = e.Response as HttpWebResponse;
                string why = response != null ? "Error " + (int)response.StatusCode : e.Status == WebExceptionStatus.Timeout ? "Timeout" : "Offline";
                Log.Write("webhook " + r.Method + " " + new Uri(r.Url).Host + ": " + why);
                return why;
            }
            catch (ArgumentException) { return "Bad header"; }
            catch (ProtocolViolationException) { return "Bad request"; }
        }
    }

    // Steps such as "keys Ctrl+C", "wait 500", "type hello", "open notepad", one per line.
    static class Macro
    {
        public static readonly string Help =
            "One step per line: keys Ctrl+Shift+M, wait 500 (ms), type some text, open notepad, media Next, hold W 800 (ms), mute, mic, screenshot, snip.";

        // A toggle's steps: those before a line of --- turn it on, those after turn it off.
        public static string[] Halves(string arg)
        {
            string text = (arg ?? "").Replace("\r", "");
            int at = text.IndexOf("\n---", StringComparison.Ordinal);
            if (text.StartsWith("---")) return new[] { "", text.Substring(3) };
            if (at < 0) return new[] { text, text };   // the same steps both ways, such as one mute shortcut
            int end = text.IndexOf('\n', at + 1);
            return new[] { text.Substring(0, at), end < 0 ? "" : text.Substring(end + 1) };
        }

        // Checks the steps, returning the first line it cannot run, or null if all are fine.
        public static string Problem(string steps)
        {
            foreach (string line in (steps ?? "").Replace("\r", "").Split('\n'))
            {
                string l = line.Trim();
                if (l == "" || l == "---") continue;
                string word, rest;
                Split(l, out word, out rest);
                switch (word)
                {
                    case "keys": if (Keyboard.Parse(rest) == null) return l; break;
                    case "hold": string held; int length; if (!Hold(rest, out held, out length)) return l; break;
                    case "wait": int ms; if (!int.TryParse(rest, out ms) || ms < 0 || ms > 60000) return l; break;
                    case "media": if (Array.IndexOf(TileKinds.Media, rest) < 0) return l; break;
                    case "type": case "open": if (rest == "") return l; break;
                    case "mute": case "mic": case "screenshot": case "snip": break;
                    default: return l;
                }
            }
            return null;
        }

        // "W 800": a key and how long to hold it down, in thousandths of a second.
        static bool Hold(string rest, out string keys, out int ms)
        {
            int at = rest.LastIndexOf(' ');
            ms = 0;
            keys = at < 0 ? "" : rest.Substring(0, at).Trim();
            return at > 0 && int.TryParse(rest.Substring(at + 1), out ms) && ms > 0 && ms <= 60000 && Keyboard.Parse(keys) != null;
        }

        static void Split(string line, out string word, out string rest)
        {
            int sp = line.IndexOf(' ');
            word = (sp < 0 ? line : line.Substring(0, sp)).ToLowerInvariant();
            rest = sp < 0 ? "" : line.Substring(sp + 1).Trim();
        }

        public static void Run(string steps)
        {
            foreach (string line in (steps ?? "").Replace("\r", "").Split('\n'))
            {
                string l = line.Trim();
                if (l == "" || l == "---") continue;
                string word, rest;
                Split(l, out word, out rest);
                switch (word)
                {
                    case "keys": Keyboard.Send(rest); Thread.Sleep(30); break;
                    case "hold": string held; int length; if (Hold(rest, out held, out length)) Keyboard.Send(held, length); Thread.Sleep(30); break;
                    case "wait": int ms; if (int.TryParse(rest, out ms)) Thread.Sleep(Math.Max(0, Math.Min(ms, 60000))); break;
                    case "type": TypeText(rest); break;
                    case "media": Keyboard.Media(rest); break;
                    case "open": TileActions.Run(new TileDef { Kind = "open", Arg = rest }); break;
                    case "mute": AudioEndpoint.ToggleMute(false); break;
                    case "mic": AudioEndpoint.ToggleMute(true); break;
                    case "screenshot": TileActions.Run(new TileDef { Kind = "screenshot" }); break;
                    case "snip": TileActions.Run(new TileDef { Kind = "snip" }); break;
                    default: Log.Write("macro step not understood: " + word); break;
                }
            }
        }

        // Types text as characters, whatever the keyboard layout.
        static void TypeText(string text)
        {
            var inputs = new List<INPUT>();
            foreach (char c in text)
            {
                inputs.Add(new INPUT { Type = 1, Keyboard = new KEYBDINPUT { Scan = c, Flags = 0x0004 } });
                inputs.Add(new INPUT { Type = 1, Keyboard = new KEYBDINPUT { Scan = c, Flags = 0x0004 | 0x0002 } });
            }
            if (inputs.Count > 0) SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT { public ushort Vk; public ushort Scan; public uint Flags; public uint Time; public IntPtr Extra; }
        // Padded to the size of the largest member of the real union (MOUSEINPUT), as SendInput checks the size.
        [StructLayout(LayoutKind.Explicit, Size = 40)]
        struct INPUT { [FieldOffset(0)] public uint Type; [FieldOffset(8)] public KEYBDINPUT Keyboard; }
        [DllImport("user32.dll")] static extern uint SendInput(uint count, INPUT[] inputs, int size);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out int count);
        void GetAt(int index, out PROPERTYKEY key);
        void GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROPERTYKEY { public Guid Format; public int Id; }

    [StructLayout(LayoutKind.Sequential)]
    struct PROPVARIANT { public ushort Type, R1, R2, R3; public IntPtr Data, Data2; }

    // Windows' own interface for choosing the default device, used by its Sound settings. Not documented,
    // but it has not changed since Windows 7. Only SetDefaultEndpoint is called; the others keep the order.
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        void GetMixFormat(); void GetDeviceFormat(); void ResetDeviceFormat(); void SetDeviceFormat();
        void GetProcessingPeriod(); void SetProcessingPeriod(); void GetShareMode(); void SetShareMode();
        void GetPropertyValue(); void SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    class PolicyConfigCom { }

    // The PC's speakers and headsets, and which is the default.
    static class AudioOutputs
    {
        public class Device { public string Id, Name; }

        public static IMMDevice Open(string id)
        {
            IMMDevice d;
            ((IMMDeviceEnumerator)new MMDeviceEnumeratorCom()).GetDevice(id, out d);
            return d;
        }

        // The outputs, or with 1 the microphones, that are plugged in and enabled.
        public static List<Device> All(int flow = 0)
        {
            var list = new List<Device>();
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            IMMDeviceCollection devices;
            enumerator.EnumAudioEndpoints(flow, 1, out devices);
            int count;
            devices.GetCount(out count);
            for (int i = 0; i < count; i++)
            {
                IMMDevice d;
                devices.Item(i, out d);
                string id;
                d.GetId(out id);
                list.Add(new Device { Id = id, Name = NameOf(d) ?? "Output " + (i + 1) });
            }
            return list;
        }

        static string NameOf(IMMDevice device)
        {
            IntPtr storePtr;
            device.OpenPropertyStore(0, out storePtr);
            if (storePtr == IntPtr.Zero) return null;
            try
            {
                var store = (IPropertyStore)Marshal.GetObjectForIUnknown(storePtr);
                // PKEY_Device_FriendlyName, such as "Headphones (Stealth 600X Gen 2)".
                var key = new PROPERTYKEY { Format = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 };
                PROPVARIANT v;
                store.GetValue(ref key, out v);
                string name = v.Type == 31 ? Marshal.PtrToStringUni(v.Data) : null;
                PropVariantClear(ref v);
                return name;
            }
            finally { Marshal.Release(storePtr); }
        }

        public static string CurrentId() { return DefaultId(0, 0); }

        public static string DefaultId(int flow, int role)
        {
            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                IMMDevice d;
                enumerator.GetDefaultAudioEndpoint(flow, role, out d);
                string id;
                d.GetId(out id);
                return id;
            }
            catch (COMException) { return null; }
        }

        public static string CurrentName()
        {
            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                IMMDevice d;
                enumerator.GetDefaultAudioEndpoint(0, 0, out d);
                return Short(NameOf(d));
            }
            catch (COMException) { return null; }
        }

        // "3 - XRGB27WQ V2 (AMD High Definition Audio)" reads as "3 - XRGB27WQ V2" on a small tile, but a generic
        // "Speakers (Stealth 600X Gen 2 USB)" reads better as the device: "Stealth 600X Gen 2".
        public static string Short(string name)
        {
            if (name == null) return null;
            int at = name.IndexOf(" (", StringComparison.Ordinal);
            if (at <= 0) return name;
            string first = name.Substring(0, at);
            string[] generic = { "Speakers", "Headphones", "Headset", "Headset Earphone", "Line Out", "Digital Output", "Realtek Digital Output" };
            if (Array.IndexOf(generic, first) < 0) return first;
            string inner = name.Substring(at + 2).TrimEnd(')');
            foreach (string tail in new[] { " USB Audio", " USB", " Audio" })
                if (inner.EndsWith(tail)) inner = inner.Substring(0, inner.Length - tail.Length);
            return inner;
        }

        // arg is the chosen devices' ids, one per line: moves the default to the next of them.
        public static string Next(string arg)
        {
            var chosen = new List<string>();
            foreach (string line in (arg ?? "").Replace("\r", "").Split('\n')) if (line.Trim() != "") chosen.Add(line.Trim());
            var present = All();
            chosen.RemoveAll(id => !present.Exists(d => d.Id == id));
            if (chosen.Count == 0) return "Choose outputs";
            int at = chosen.IndexOf(CurrentId());
            string next = chosen[(at + 1) % chosen.Count];
            var policy = (IPolicyConfig)new PolicyConfigCom();
            for (int role = 0; role < 3; role++) policy.SetDefaultEndpoint(next, role);   // console, multimedia, communications
            Log.Write("audio output switched");
            return null;
        }

        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT v);
    }
}
