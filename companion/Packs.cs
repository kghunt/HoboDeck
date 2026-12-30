// Tile packs: tiles described in a file, added from a GitHub link. A pack has no code. It can only ask the web addresses
// it lists, which are shown before it is added, and show the answers. docs/tile-packs.md explains how to write one.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace HoboDeck
{
    // One the user has added, as it was when they agreed to it.
    class SavedPack
    {
        public string Id = "", Source = "", Json = "";
        public string SettingsEnc;     // all of them, as some are keys
    }

    class PackSetting { public string Id, Name, Hint; public bool Secret, Address, Optional; }

    class PackRequest
    {
        public string Method, Url, Body, Site;     // Site is the host it goes to, or null for the user's own address
        public bool JsonBody;
        public Dictionary<string, string> Headers = new Dictionary<string, string>();
        public bool Form { get { return Headers.Any(h => h.Key.ToLowerInvariant() == "content-type" && h.Value.ToLowerInvariant().StartsWith("application/x-www-form-urlencoded")); } }
    }

    // Something in an answer to go by: that it is there, is one of these, or is over or under a number.
    class PackTest
    {
        public string Path = "";
        public List<string> Is;
        public double? Above, Below;
    }

    // What an item of a list shows and does instead, when its test is met. Null is to leave as it was.
    class PackCase
    {
        public PackTest Test;
        public string Value, Detail;
        public bool? Lit;
        public int Colour = -1;
        public PackRequest Tap;
        public string Done = "";
    }

    class PackTile
    {
        public string Id, Name, Label, Icon, Asks;
        public PackRequest Show, Tap;
        public string Title, Value, Detail, None, Bar, Done;
        public PackTest Lit;
        public double Full = 100;     // the number that is a whole bar
        public int Every;
        // Only for a list, which fills a page: where its items are, what tells one from another, what to say when there are none.
        public string Items, Key, Empty;
        public int Colour = -1;
        public List<PackCase> Cases = new List<PackCase>();

        public IEnumerable<PackRequest> Requests { get { return new[] { Show, Tap }.Concat(Cases.Select(c => c.Tap)).Where(r => r != null); } }
    }

    class Pack
    {
        public const string FileName = "hobodeck-pack.json";
        public string Name, About;
        public List<string> Sites = new List<string>();
        public List<PackSetting> Settings = new List<PackSetting>();
        public List<PackTile> Tiles = new List<PackTile>(), Lists = new List<PackTile>();
        public PackRequest Login;     // made when something is refused, for the cookie it gives

        class Bad : Exception { public Bad(string why) : base(why) { } }

        // Reads a pack, or throws a FormatException that tells its author what is wrong.
        public static Pack Read(string json)
        {
            try { return new Pack(json); }
            catch (Bad e) { throw new FormatException(e.Message); }
            catch (ArgumentException) { throw new FormatException("it is not valid JSON"); }
            catch (InvalidOperationException) { throw new FormatException("it is not valid JSON"); }
        }

        static string Str(object o, string name, int max, bool needed, string where)
        {
            object v = Http.Get(o, name);
            if (v == null) { if (needed) throw new Bad(where + " has no \"" + name + "\""); return ""; }
            string s = v as string;
            if (s == null) throw new Bad("\"" + name + "\" in " + where + " should be text");
            if (s.Length > max) throw new Bad("\"" + name + "\" in " + where + " is too long");
            return s;
        }

        static string Plain(object o, string name, int max, bool needed, string where)
        {
            string s = Text.Ascii(Str(o, name, max, needed, where)).Replace('|', ' ');
            if (needed && s == "") throw new Bad(where + " has no \"" + name + "\"");
            return s;
        }

        static IList Many(object o, string name, int max)
        {
            object v = Http.Get(o, name);
            if (v == null) return new object[0];
            var list = v as IList;
            if (list == null) throw new Bad("\"" + name + "\" should be a list");
            if (list.Count > max) throw new Bad("there can be at most " + max + " in \"" + name + "\"");
            return list;
        }

        // Only names on the internet: never this PC, or anything else in the house.
        public static bool IsPublic(string host)
        {
            return host.Length <= 100 && Regex.IsMatch(host, @"^([a-z0-9]([a-z0-9-]*[a-z0-9])?\.)+[a-z][a-z0-9-]*[a-z0-9]\z")
                && !Regex.IsMatch(host, @"\.(local|lan|home|internal|intranet|private|corp|localhost|localdomain|arpa|test|invalid|onion)\z");
        }

        Pack(string json)
        {
            if (json.Length > 200000) throw new Bad("it is too big");
            object o = Http.Parse(json);
            if (Http.Map(o) == null) throw new Bad("it is not valid JSON");
            Name = Plain(o, "name", 40, true, "the pack");
            About = Plain(o, "about", 200, false, "the pack");
            foreach (object s in Many(o, "sites", 10))
            {
                string site = (s as string ?? "").ToLowerInvariant();
                if (!IsPublic(site)) throw new Bad("\"sites\" should be names such as api.example.com, not \"" + Text.Field(site, 40) + "\"");
                if (!Sites.Contains(site)) Sites.Add(site);
            }
            foreach (object s in Many(o, "settings", 10))
            {
                var one = new PackSetting { Id = Str(s, "id", 30, true, "a setting"), Hint = Plain(s, "hint", 160, false, "a setting") };
                if (!Regex.IsMatch(one.Id, @"^[a-z][a-z0-9_]*\z") || one.Id == "text") throw new Bad("a setting's \"id\" should be small letters, and not \"text\"");
                if (Settings.Exists(x => x.Id == one.Id)) throw new Bad("two settings are called \"" + one.Id + "\"");
                one.Name = Plain(s, "name", 24, true, "setting \"" + one.Id + "\"");
                string kind = Str(s, "kind", 10, false, "setting \"" + one.Id + "\"");
                if (kind != "" && kind != "secret" && kind != "address") throw new Bad("a setting's \"kind\" is \"secret\", \"address\" or left out");
                one.Secret = kind == "secret";
                one.Address = kind == "address";
                one.Optional = true.Equals(Http.Get(s, "optional"));
                Settings.Add(one);
            }
            foreach (object t in Many(o, "tiles", 40)) Tiles.Add(Tile(t));
            foreach (object t in Many(o, "lists", 10)) Lists.Add(Tile(t, true));
            if (Tiles.Count + Lists.Count == 0) throw new Bad("it has no tiles");
            object login = Http.Get(o, "login");
            if (login != null) Login = Request(login, false, "\"login\"", new PackTile { Asks = "" });
            // Everything listed is shown to the user, so it has to be true.
            foreach (string site in Sites) if (!Tiles.Concat(Lists).SelectMany(t => t.Requests).Any(r => r.Site == site)) throw new Bad("no tile uses the site " + site);
        }

        PackTile Tile(object o, bool list = false)
        {
            string what = list ? "list" : "tile";
            var t = new PackTile { Id = Str(o, "id", 30, true, "a " + what) };
            string where = what + " \"" + Text.Field(t.Id, 30) + "\"";
            if (!Regex.IsMatch(t.Id, @"^[a-z0-9_-]+\z")) throw new Bad("a " + what + "'s \"id\" should be small letters and numbers");
            if ((list ? Lists : Tiles).Exists(x => x.Id == t.Id)) throw new Bad("two " + what + "s are called \"" + t.Id + "\"");
            t.Name = Plain(o, "name", 40, true, where);
            t.Label = Plain(o, "label", 30, false, where);
            if (t.Label == "") t.Label = Text.Field(t.Name, 30);
            t.Asks = list ? "" : Plain(o, "asks", 80, false, where);
            t.Icon = Str(o, "icon", 6, false, where);
            if (t.Icon != "" && !Regex.IsMatch(t.Icon, @"^[gs]:[0-9A-Fa-f]{4}\z")) throw new Bad("the \"icon\" in " + where + " should be like g:E734");
            object show = Http.Get(o, "show"), tap = Http.Get(o, "tap");
            if (list && show == null) throw new Bad(where + " has no \"show\"");
            if (show == null && tap == null) throw new Bad(where + " has neither \"show\" nor \"tap\"");
            if (show != null)
            {
                t.Show = Request(show, true, "\"show\" in " + where, t);
                t.Title = Str(show, "label", 200, false, where);
                t.Value = Str(show, "value", 200, false, where);
                t.Detail = Str(show, "detail", 200, false, where);
                t.None = Str(show, "none", 200, false, where);
                t.Bar = Str(show, "bar", 200, false, where);
                foreach (string s in new[] { t.Title, t.Value, t.Detail, t.None }) Marks(s, t, where, false);
                object every = Http.Get(show, "every"), lit = Http.Get(show, "lit");
                // Something of the user's own can be asked more often than a website.
                t.Every = every is int ? Math.Max(list && t.Show.Site == null ? 5 : 10, Math.Min(86400, (int)every)) : list ? 10 : 60;
                if (lit != null) t.Lit = Test(lit, "\"lit\" in " + where);
                t.Full = Number(show, "full", where) ?? 100;
                if (!(t.Full > 0)) throw new Bad("\"full\" in " + where + " should be more than 0");
                if (list)
                {
                    if (t.Title == "") throw new Bad("\"show\" in " + where + " has no \"label\"");
                    t.Items = Str(show, "items", 200, false, where);
                    t.Key = Str(show, "key", 200, true, "\"show\" in " + where);
                    t.Empty = Plain(show, "empty", 22, false, where);
                    t.Colour = Colour(show, where);
                    foreach (object c in Many(show, "when", 20)) t.Cases.Add(Case(c, "\"when\" in " + where, t));
                }
            }
            if (tap != null) { t.Tap = Request(tap, false, "\"tap\" in " + where, t); t.Done = Plain(tap, "done", 22, false, where); }
            return t;
        }

        static PackTest Test(object o, string where)
        {
            object wanted = Http.Get(o, "is");
            var any = wanted as IList;
            return new PackTest {
                Path = o as string ?? Str(o, "value", 200, true, where),
                Is = wanted == null ? null : (any == null ? new[] { wanted } : any.Cast<object>()).Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)).ToList(),
                Above = Number(o, "above", where), Below = Number(o, "below", where)
            };
        }

        static int Colour(object o, string where)
        {
            string s = Str(o, "colour", 10, false, where);
            if (s == "") return -1;
            int at = Array.FindIndex(TileKinds.ColourNames, n => n.Equals(s, StringComparison.OrdinalIgnoreCase));
            if (at < 0) throw new Bad("the \"colour\" in " + where + " should be one of " + string.Join(", ", TileKinds.ColourNames).ToLowerInvariant());
            return at;
        }

        PackCase Case(object o, string where, PackTile t)
        {
            object shows = Http.Get(o, "show"), tap = Http.Get(o, "tap"), lit = Http.Get(shows, "lit");
            if (lit != null && !(lit is bool)) throw new Bad("\"lit\" in " + where + " should be true or false");
            var c = new PackCase { Test = Test(o, where), Lit = (bool?)lit, Colour = Colour(shows, where) };
            if (Http.Get(shows, "value") != null) Marks(c.Value = Str(shows, "value", 200, false, where), t, where, false);
            if (Http.Get(shows, "detail") != null) Marks(c.Detail = Str(shows, "detail", 200, false, where), t, where, false);
            if (tap != null) { c.Tap = Request(tap, false, "\"tap\" in " + where, t); c.Done = Plain(tap, "done", 22, false, where); }
            return c;
        }

        static double? Number(object o, string name, string where)
        {
            object v = Http.Get(o, name);
            if (v == null) return null;
            if (v is string || v is bool || !(v is IConvertible)) throw new Bad("\"" + name + "\" in " + where + " should be a number");
            return Http.Num(v);
        }

        PackRequest Request(object o, bool show, string where, PackTile t)
        {
            var r = new PackRequest { Url = Str(o, "url", 1000, true, where), Method = Str(o, "method", 6, false, where) };
            if (r.Method == "") r.Method = show ? "GET" : "POST";
            if (show ? r.Method != "GET" && r.Method != "POST" : Array.IndexOf(new[] { "GET", "POST", "PUT", "PATCH", "DELETE" }, r.Method) < 0) throw new Bad("the \"method\" of " + where + " cannot be " + Text.Field(r.Method, 6));
            Match site = Regex.Match(r.Url, @"^https://([^/?#]+)([/?]|$)"), own = Regex.Match(r.Url, @"^\{\{([a-z0-9_]+)\}\}([/?]|$)");
            if (site.Success)
            {
                r.Site = site.Groups[1].Value.ToLowerInvariant();
                if (!Sites.Contains(r.Site)) throw new Bad("the \"url\" of " + where + " goes to " + Text.Field(r.Site, 60) + ", which is not in \"sites\"");
            }
            else if (!own.Success || !Settings.Exists(s => s.Address && s.Id == own.Groups[1].Value)) throw new Bad("the \"url\" of " + where + " should begin with https:// and one of its sites, or with an address setting");
            Marks(r.Url, t, where, true);
            object body = Http.Get(o, "body");
            if (body != null)
            {
                r.JsonBody = !(body is string);
                r.Body = body as string ?? Http.Json(body);
                if (r.Method == "GET") throw new Bad(where + " has a \"body\", so its \"method\" cannot be GET");
                if (r.Body.Length > 4000) throw new Bad("the \"body\" of " + where + " is too long");
                Marks(r.Body, t, where, true);
            }
            Dictionary<string, object> headers = Http.Map(o, "headers");
            if (headers != null)
                foreach (KeyValuePair<string, object> h in headers)
                {
                    string v = h.Value as string;
                    if (!Regex.IsMatch(h.Key, @"^[A-Za-z][A-Za-z0-9-]{0,60}\z") || v == null || v.Length > 500 || Regex.IsMatch(v, @"[^ -~]")) throw new Bad("a header of " + where + " is not one that can be sent");
                    if (Regex.IsMatch(h.Key, @"^(host|connection|content-length|transfer-encoding|expect|upgrade|te|trailer|date|range|referer|if-modified-since|cookie|keep-alive|proxy-.*)\z", RegexOptions.IgnoreCase)) throw new Bad("a pack cannot set the header " + h.Key);
                    Marks(v, t, where, true);
                    r.Headers[h.Key] = v;
                }
            return r;
        }

        // Every {{mark}} must be a setting, or what the tile asks for. Keys can be sent but not shown.
        void Marks(string s, PackTile t, string where, bool sent)
        {
            foreach (Match m in Regex.Matches(s, @"\{\{(.*?)\}\}"))
            {
                string id = m.Groups[1].Value;
                PackSetting set = Settings.Find(x => x.Id == id);
                if (id == "text" ? t.Asks == "" : set == null) throw new Bad(where + " uses {{" + Text.Field(id, 30) + "}}, which is not a setting" + (id == "text" ? ": the tile needs \"asks\"" : ""));
                if (!sent && set != null && set.Secret) throw new Bad(where + " would show the secret {{" + id + "}}");
            }
        }

        // ---- What the user is told before they add it ----

        public string Describe(Pack before)
        {
            var s = new StringBuilder();
            if (About != "") s.Append(About).Append("\n\n");
            if (Tiles.Count > 0) s.Append("Tiles: ").Append(Short(Tiles.ConvertAll(t => t.Name))).Append("\n\n");
            if (Lists.Count > 0) s.Append("Live pages: ").Append(Short(Lists.ConvertAll(t => t.Name))).Append("\n\n");
            if (Sites.Count > 0) s.Append("It connects to:\n").Append(string.Join("\n", Sites.ConvertAll(x => "  " + x + (before != null && !before.Sites.Contains(x) ? "   (NEW)" : "")))).Append("\n\n");
            if (Settings.Exists(x => x.Address)) s.Append("It connects to an address you type: ").Append(string.Join(", ", Settings.FindAll(x => x.Address).ConvertAll(x => x.Name))).Append("\n\n");
            List<PackSetting> asks = Settings.FindAll(x => !x.Address);
            if (asks.Count > 0) s.Append("It asks you for: ").Append(string.Join(", ", asks.ConvertAll(x => x.Name + (before != null && !before.Settings.Exists(y => y.Id == x.Id) ? " (NEW)" : "")))).Append(". These are sent to the places above.\n\n");
            List<PackTile> acts = Tiles.Concat(Lists).Where(t => t.Requests.Any(r => r != t.Show)).ToList();
            if (acts.Count > 0) s.Append("These send something when you tap them: ").Append(Short(acts.ConvertAll(t => t.Name))).Append("\n\n");
            return s.ToString();
        }

        static string Short(List<string> names) { return names.Count <= 8 ? string.Join(", ", names) : string.Join(", ", names.GetRange(0, 7)) + " and " + (names.Count - 7) + " more"; }
    }

    class Packs
    {
        class TilePack { public object Json; public string Text; public DateTime At = DateTime.Now; }
        class Shared { public string Text; public Exception Failed; public DateTime At; }
        class Session { public string Cookie; public DateTime NotBefore; }

        readonly Config config;
        readonly object gate = new object();
        List<SavedPack> readFrom;
        Dictionary<string, Pack> read = new Dictionary<string, Pack>();
        readonly Dictionary<string, Latest<TilePack>> latest = new Dictionary<string, Latest<TilePack>>();
        readonly Dictionary<string, Shared> shared = new Dictionary<string, Shared>();     // tiles that ask the same thing do it once between them
        readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>(); // where a pack has logged in, by what it sent to do so
        static volatile Dictionary<string, PackTile> known = new Dictionary<string, PackTile>();     // by their full names

        public Packs(Config config) { this.config = config; All(); }

        // The packs that have been added, by id. Read again only when the list has changed.
        public Dictionary<string, Pack> All()
        {
            lock (gate)
            {
                List<SavedPack> now = config.Packs;
                if (now == readFrom) return read;
                var fresh = new Dictionary<string, Pack>();
                var tiles = new Dictionary<string, PackTile>();
                foreach (SavedPack s in now)
                    try
                    {
                        Pack p = fresh[s.Id] = Pack.Read(s.Json);
                        foreach (PackTile t in p.Tiles) tiles[s.Id + "#" + t.Id] = t;
                        foreach (PackTile t in p.Lists) tiles[s.Id + "#" + t.Id + ListMark] = t;
                    }
                    catch (FormatException e) { Log.Write("tile pack " + s.Id + ": " + e.Message); }
                lock (latest) latest.Clear();
                lock (shared) shared.Clear();     // it may have failed for want of a setting that is there now
                known = tiles;
                readFrom = now;
                return read = fresh;
            }
        }

        public string Status { get { int n = All().Count; return n == 0 ? "none (optional)" : n == 1 ? "1 added" : n + " added"; } }

        // ---- A tile's setting: <pack>#<tile>|<label>|<text> ----

        static string Part(string arg, int i) { string[] p = (arg ?? "").Split(new[] { '|' }, 3); return i < p.Length ? p[i] : ""; }
        const string ListMark = "*";     // after the name of a list, as a tile may be called the same
        public static string TileIn(string arg) { return Part(arg, 0); }
        public static string TextIn(string arg) { return Part(arg, 2); }
        public static string Setting(string pack, PackTile t, string text) { return pack + "#" + t.Id + "|" + t.Label + "|" + text; }
        public static string Typed(string arg, string text) { return Part(arg, 0) + "|" + Part(arg, 1) + "|" + text.Trim(); }
        public static string DefaultLabel(string arg) { string s = Part(arg, 1); return s == "" ? "Tile pack" : s; }
        public static string IconFor(string arg) { PackTile t; return known.TryGetValue(TileIn(arg), out t) && t.Icon != "" ? t.Icon : "g:EA86"; }
        public static bool Tappable(string arg) { PackTile t; return known.TryGetValue(TileIn(arg), out t) && t.Tap != null; }

        public PackTile Find(string arg, out Pack pack, out string id)
        {
            string at = TileIn(arg);
            int hash = at.IndexOf('#');
            pack = null;
            id = hash < 0 ? "" : at.Substring(0, hash);
            if (hash < 0 || !All().TryGetValue(id, out pack)) return null;
            string name = at.Substring(hash + 1);
            return name.EndsWith(ListMark) ? pack.Lists.Find(t => t.Id + ListMark == name) : pack.Tiles.Find(t => t.Id == name);
        }

        // ---- Settings ----

        public Dictionary<string, string> SettingsOf(string id)
        {
            SavedPack s = config.Packs.Find(p => p.Id == id);
            var all = new Dictionary<string, string>();
            if (s == null || s.SettingsEnc == null) return all;
            foreach (KeyValuePair<string, object> x in Http.Map(Http.Parse(Config.Decrypt(s.SettingsEnc)))) all[x.Key] = x.Value as string ?? "";
            return all;
        }

        public void SaveSettings(string id, Dictionary<string, string> values) { Change(id, s => s.SettingsEnc = Config.Encrypt(Http.Json(values))); }

        void Change(string id, Action<SavedPack> edit)
        {
            config.Change(c => c.Packs = c.Packs.ConvertAll(p => {
                if (p.Id != id) return p;
                var n = new SavedPack { Id = p.Id, Source = p.Source, Json = p.Json, SettingsEnc = p.SettingsEnc };
                edit(n);
                return n;
            }));
        }

        public void Add(string id, string source, string json)
        {
            Pack.Read(json);
            if (config.Packs.Exists(p => p.Id == id)) Change(id, s => { s.Source = source; s.Json = json; });
            else config.Change(c => c.Packs = new List<SavedPack>(c.Packs) { new SavedPack { Id = id, Source = source, Json = json } });
        }

        public void Remove(string id) { config.Change(c => c.Packs = c.Packs.FindAll(p => p.Id != id)); }

        // An address the user typed, tidied, or null.
        public static string Address(string typed)
        {
            typed = typed.Trim().TrimEnd('/');
            if (typed.IndexOf("://", StringComparison.Ordinal) < 0) typed = "http://" + typed;
            Uri u;
            return Uri.TryCreate(typed, UriKind.Absolute, out u) && (u.Scheme == "http" || u.Scheme == "https") && u.UserInfo == "" && u.Host != "" && Regex.IsMatch(typed, @"^https?://[A-Za-z0-9.:\[\]-]+\z") ? typed : null;
        }

        // ---- Getting one ----

        // From a link to a repository, a folder in one, or the file itself; or from a file on this PC, to try one out.
        public static void Locate(string link, out string id, out string address)
        {
            id = address = null;
            link = link.Trim().Trim('"');
            Match m = Regex.Match(link, @"^(?:https?://)?(?:www\.)?github\.com/([A-Za-z0-9-]{1,40})/([A-Za-z0-9._-]{1,100}?)(?:\.git)?(?:/(?:tree|blob)/([A-Za-z0-9._-]+)((?:/[A-Za-z0-9._-]+)*))?/?\z", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string folder = m.Groups[4].Value, branch = m.Groups[3].Success ? m.Groups[3].Value : "HEAD";
                if (folder.EndsWith("/" + Pack.FileName)) folder = folder.Substring(0, folder.Length - Pack.FileName.Length - 1);
                if (m.Groups[2].Value.Trim('.') == "" || branch.Trim('.') == "" || Regex.IsMatch(folder, @"/\.+(/|$)")) return;
                id = (m.Groups[1].Value + "/" + m.Groups[2].Value + folder).ToLowerInvariant();
                address = "https://raw.githubusercontent.com/" + m.Groups[1].Value + "/" + m.Groups[2].Value + "/" + branch + folder + "/" + Pack.FileName;
            }
            else if (Regex.IsMatch(link, @"^[A-Za-z]:\\") && link.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                id = "file/" + Regex.Replace(Path.GetFileName(Path.GetDirectoryName(link)) + "-" + Path.GetFileNameWithoutExtension(link), "[^A-Za-z0-9._-]", "-").ToLowerInvariant();
                address = link;
            }
        }

        public static string Fetch(string address)
        {
            if (!address.StartsWith("https://"))
            {
                if (new FileInfo(address).Length > 200000) throw new FormatException("it is too big");
                return File.ReadAllText(address);
            }
            return Send(new PackRequest { Method = "GET", Url = address, Site = "raw.githubusercontent.com" }, address, null, new Dictionary<string, string>());
        }

        // ---- Asking ----

        // Puts the settings into a request, and for one about an item of a list what that has. how makes each safe for where it goes.
        // Both at once, so that nothing in an answer can ask for a setting.
        static string Fill(string s, Dictionary<string, string> values, Func<string, string> how, TilePack item = null)
        {
            return Regex.Replace(s, item == null ? @"\{\{(.*?)\}\}" : @"\{\{(.*?)\}\}|\[\[(.+?)\]\](?!\])", m => {
                if (m.Groups[2].Success) return how(Convert.ToString(At(item, m.Groups[2].Value.Trim()), CultureInfo.InvariantCulture) ?? "");
                string v;
                return values.TryGetValue(m.Groups[1].Value, out v) ? how(v) : "";
            });
        }

        // Safe in an address: slashes stay, for things such as owner/name, but nothing can climb out of the path.
        static string InUrl(string v)
        {
            return string.Join("/", Array.ConvertAll(v.Split('/'), x => x.Trim('.') == "" ? "" : Uri.EscapeDataString(x)));
        }

        static bool InHouse(IPAddress a)
        {
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            byte[] b = a.GetAddressBytes();
            if (a.AddressFamily == AddressFamily.InterNetworkV6) return IPAddress.IsLoopback(a) || a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC || a.Equals(IPAddress.IPv6Any);
            return b[0] == 127 || b[0] == 10 || b[0] == 0 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] < 128) || b[0] >= 224;
        }

        // got, if given, collects the cookies that come back; cookie is what to send of those.
        static string Send(PackRequest r, string url, string body, Dictionary<string, string> headers, string cookie = null, List<string> got = null)
        {
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u)) throw new Trouble("Bad address");
            if (r.Site != null)
            {
                if (u.Scheme != "https" || u.Host.ToLowerInvariant() != r.Site || !u.IsDefaultPort || u.UserInfo != "") throw new Trouble("Not allowed");
                try { if (Array.Exists(Dns.GetHostAddresses(u.Host), InHouse)) throw new Trouble("Not allowed"); }
                catch (SocketException) { throw new Trouble("Offline"); }
            }
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            var request = (HttpWebRequest)WebRequest.Create(u);
            request.Method = r.Method;
            request.Timeout = request.ReadWriteTimeout = 8000;
            request.AllowAutoRedirect = false;     // it could lead anywhere
            request.ServicePoint.Expect100Continue = false;
            request.UserAgent = "HoboDeck";
            request.Accept = "application/json, text/plain, */*";
            request.AutomaticDecompression = DecompressionMethods.GZip;
            string type = r.JsonBody ? "application/json" : "text/plain; charset=utf-8";
            foreach (KeyValuePair<string, string> h in headers)
            {
                string name = h.Key.ToLowerInvariant();
                if (name == "accept") request.Accept = h.Value;
                else if (name == "content-type") type = h.Value;
                else if (name == "user-agent") request.UserAgent = h.Value;
                else request.Headers[h.Key] = h.Value;
            }
            if (got != null) request.CookieContainer = new CookieContainer();
            else if (!string.IsNullOrEmpty(cookie)) request.Headers["Cookie"] = cookie;
            if (body != null)
            {
                byte[] data = Encoding.UTF8.GetBytes(body);
                request.ContentType = type;
                request.ContentLength = data.Length;
                using (Stream s = request.GetRequestStream()) s.Write(data, 0, data.Length);
            }
            else if (r.Method != "GET") request.ContentLength = 0;
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                if ((int)response.StatusCode >= 300) throw new Trouble("Sent elsewhere");
                if (got != null) foreach (Cookie c in response.Cookies) got.Add(c.Name + "=" + c.Value);
                var buffer = new char[1 << 20];
                DateTime end = DateTime.UtcNow.AddSeconds(20);
                int n = 0, more;
                while (n < buffer.Length && (more = reader.Read(buffer, n, buffer.Length - n)) > 0) { n += more; if (DateTime.UtcNow > end) throw new Trouble("Timeout"); }
                return new string(buffer, 0, n);
            }
        }

        // Fills in a request. Returns the address to send it to.
        static string Prepare(PackRequest r, Dictionary<string, string> values, TilePack item, out string body, out Dictionary<string, string> headers)
        {
            // The address of the user's own is the one mark that may bring a host with it, and only at the start.
            string url = r.Url, start = "";
            if (r.Site == null)
            {
                int end = url.IndexOf("}}", StringComparison.Ordinal) + 2;
                start = Address(values[url.Substring(2, end - 4)]);
                if (start == null) throw new Trouble("Bad address");
                url = url.Substring(end);
            }
            headers = new Dictionary<string, string>();
            foreach (KeyValuePair<string, string> h in r.Headers) headers[h.Key] = Fill(h.Value, values, v => Regex.Replace(v, "[^ -~]", ""));
            bool form = r.Form;
            body = r.Body == null ? null : Fill(r.Body, values, v => { if (!r.JsonBody) return form ? Uri.EscapeDataString(v) : v; string q = Http.Json(v); return q.Substring(1, q.Length - 2); }, item);
            return start + Fill(url, values, InUrl, item);
        }

        static bool Refused(Exception e) { int code = Http.Code(e); return code == 401 || code == 403; }

        // Sends one, logging in first where the pack says how and it is needed. The cookie only ever goes back to where it came from.
        string SendIn(string id, Pack p, Dictionary<string, string> values, PackRequest r, string url, string body, Dictionary<string, string> headers)
        {
            string loginBody, used;
            Dictionary<string, string> loginHeaders;
            string at = p.Login == null ? null : Prepare(p.Login, values, null, out loginBody, out loginHeaders);
            if (at == null || new Uri(at).GetLeftPart(UriPartial.Authority) != new Uri(url).GetLeftPart(UriPartial.Authority)) return Send(r, url, body, headers);
            Prepare(p.Login, values, null, out loginBody, out loginHeaders);
            Session s;
            string key = string.Join("\n", id, at, loginBody, string.Join("\n", loginHeaders.Values));
            lock (sessions) if (!sessions.TryGetValue(key, out s)) sessions[key] = s = new Session();
            lock (s) used = s.Cookie;
            try { return Send(r, url, body, headers, used); }
            catch (WebException e) { if (!Refused(e)) throw; }
            lock (s)
            {
                if (s.Cookie == used)     // nobody else has just done it
                {
                    // A wrong password is not tried again and again: qBittorrent, for one, shuts out whoever does that.
                    if (DateTime.UtcNow < s.NotBefore) throw new Trouble("Login refused");
                    if (Regex.Matches(p.Login.Url + p.Login.Body + string.Join("", p.Login.Headers.Values), @"\{\{(.*?)\}\}").Cast<Match>().Any(m => { string v; return !values.TryGetValue(m.Groups[1].Value, out v) || v == ""; })) throw new Trouble("Needs a login");
                    var got = new List<string>();
                    try { Send(p.Login, at, loginBody, loginHeaders, null, got); }
                    catch (WebException e) { if (!Refused(e)) throw; got.Clear(); }
                    if (got.Count == 0) { s.NotBefore = DateTime.UtcNow.AddMinutes(15); throw new Trouble("Login refused"); }
                    s.Cookie = string.Join("; ", got);
                }
                used = s.Cookie;
            }
            return Send(r, url, body, headers, used);
        }

        // item and r are for a tap on one of a list's.
        TilePack Ask(string arg, bool tap, TilePack item = null, PackRequest r = null)
        {
            Pack p;
            string id;
            PackTile t = Find(arg, out p, out id);
            r = r ?? (t == null ? null : tap ? t.Tap : t.Show);
            if (r == null || p == null) throw new Trouble("Not found");
            Dictionary<string, string> values = SettingsOf(id);
            if (Missing(p, values) != null) throw new Trouble("Needs its settings");
            values["text"] = TextIn(arg);
            string body, text;
            Dictionary<string, string> headers;
            string url = Prepare(r, values, item, out body, out headers);
            if (tap)
            {
                lock (shared) shared.Clear();
                text = SendIn(id, p, values, r, url, body, headers);
            }
            else
            {
                string same = string.Join("\n", id, r.Method, url, body, string.Join("\n", headers.Select(h => h.Key + ": " + h.Value)));
                Shared s;
                lock (shared)
                {
                    if (shared.Count > 200) shared.Clear();
                    if (!shared.TryGetValue(same, out s)) shared[same] = s = new Shared();
                }
                lock (s)
                {
                    if (DateTime.UtcNow - s.At > TimeSpan.FromSeconds(3) || s.At > DateTime.UtcNow)
                    {
                        s.Failed = null;
                        try { s.Text = SendIn(id, p, values, r, url, body, headers); }
                        catch (Exception e) { s.Failed = e; }
                        s.At = DateTime.UtcNow;
                    }
                    if (s.Failed != null) throw s.Failed;
                    text = s.Text;
                }
            }
            var a = new TilePack { Text = text };
            try { a.Json = Http.Parse(text); } catch (ArgumentException) { } catch (InvalidOperationException) { }
            return a;
        }

        // The first setting that has not been filled in, or null.
        public static string Missing(Pack p, Dictionary<string, string> values)
        {
            string v;
            PackSetting s = p.Settings.Find(x => !x.Optional && (!values.TryGetValue(x.Id, out v) || v == ""));
            return s == null ? null : s.Name;
        }

        // ---- Showing ----

        static object At(TilePack a, string path) { return path == "." ? a.Text.Trim().Split('\n')[0].Trim() : a.Json == null ? null : Fetcher.Find(a.Json, path); }

        // Whether something it would show is not in the answer.
        static bool Lacks(string s, TilePack a) { return Regex.Matches(s, @"\[\[(.+?)\]\](?!\])").Cast<Match>().Any(m => At(a, m.Groups[1].Value.Split('|')[0].Trim()) == null); }

        // Seconds as 1h 20m, and as the time that is that far from when the answer came.
        static string Length(double s)
        {
            int m = (int)Math.Floor(s / 60 + 0.5);
            return m < 1 ? "<1m" : m < 60 ? m + "m" : m < 1440 ? m / 60 + "h " + m % 60 + "m" : m / 1440 + "d " + m % 1440 / 60 + "h";
        }

        static string Ends(double s, DateTime from)
        {
            DateTime t = from.AddSeconds(s);
            return t.ToString(t.Date == from.Date ? "HH:mm" : t.Date < from.Date.AddDays(7) ? "ddd HH:mm" : "d MMM", CultureInfo.InvariantCulture);
        }

        // A number of bytes as 640 KB or 1.2 GB.
        static string Size(double n)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int u = 0;
            while (n >= 999.5 && u < units.Length - 1) { n /= 1024; u++; }
            return n.ToString(u > 0 && n < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture) + " " + units[u];
        }

        // [[path]] in a piece of text is what the answer has there, and [[path|0.0]] says how to write a number.
        // The settings go in first, so that nothing in an answer can ask for one.
        static string Write(string s, TilePack a, Dictionary<string, string> values)
        {
            return Regex.Replace(Fill(s, values, v => v), @"\[\[(.+?)\]\](?!\])", m => {
                string[] p = m.Groups[1].Value.Split('|');
                object o = At(a, p[0].Trim());
                double n;
                if (o == null) return "--";
                if (p.Length > 1 && p[1] == "words") { string w = Convert.ToString(o, CultureInfo.InvariantCulture).Replace('_', ' ').Trim().ToLowerInvariant(); return w == "" ? "--" : char.ToUpperInvariant(w[0]) + w.Substring(1); }
                if (p.Length > 1 && double.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out n))
                {
                    if ((p[1] == "duration" || p[1] == "ends") && n >= 0 && n < 1e8) return p[1] == "ends" ? Ends(n, a.At) : Length(n);
                    if (p[1] == "k") return n >= 1e9 ? (n / 1e9).ToString("0.#", CultureInfo.InvariantCulture) + "b" : n >= 1e6 ? (n / 1e6).ToString("0.#", CultureInfo.InvariantCulture) + "m" : n >= 1e4 ? (n / 1e3).ToString("0.#", CultureInfo.InvariantCulture) + "k" : n.ToString("0", CultureInfo.InvariantCulture);
                    if (Regex.IsMatch(p[1], @"^0(\.0{1,4})?\z")) return n.ToString(p[1], CultureInfo.InvariantCulture);
                    if (p[1] == "percent" && Math.Abs(n) < 1e6) return Math.Floor(n * 100 + 1e-6).ToString("0", CultureInfo.InvariantCulture) + "%";   // 99.9% is not done yet
                    if (p[1] == "bytes" && n >= 0) return Size(n);
                }
                return Fetcher.Format(o) ?? "--";
            });
        }

        static bool Meets(PackTest t, TilePack a)
        {
            if (t == null || t.Path == "") return false;
            object o = At(a, t.Path);
            if (o == null) return false;
            string s = Convert.ToString(o, CultureInfo.InvariantCulture);
            if (t.Is != null) return t.Is.Exists(x => string.Equals(s, x, StringComparison.OrdinalIgnoreCase));
            double n;
            bool number = double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out n);
            if (t.Above != null || t.Below != null) return number && (t.Above == null || n > t.Above) && (t.Below == null || n < t.Below);
            return number ? n != 0 : s != "" && !string.Equals(s, "false", StringComparison.OrdinalIgnoreCase);
        }

        static int Bar(PackTile t, TilePack a)
        {
            double n;
            return t.Bar != "" && double.TryParse(Convert.ToString(At(a, t.Bar), CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out n) ? (int)Math.Max(0, Math.Min(100, n * 100 / t.Full)) : -1;
        }

        // The answer to a tile's or a list's request, or null while there is none; why is then the reason, or null while it is on its way.
        TilePack Newest(string arg, PackTile t, out string why)
        {
            Latest<TilePack> l;
            lock (latest)
            {
                string key = TileIn(arg) + "|" + TextIn(arg);
                if (latest.Count > 200) latest.Clear();     // a box being typed in makes one for each letter
                if (!latest.TryGetValue(key, out l)) latest[key] = l = new Latest<TilePack>(() => Ask(arg, false), t.Every, Math.Max(60, t.Every * 3));
            }
            return l.Get(out why);
        }

        void AskAgain(string arg) { lock (latest) { Latest<TilePack> l; if (latest.TryGetValue(TileIn(arg) + "|" + TextIn(arg), out l)) l.Again(); } }

        // ---- Lists, which fill pages ----

        const int MostItems = 200;

        // Every list there is: how a page names it, and what to call it.
        public List<KeyValuePair<string, string>> AllLists()
        {
            var found = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, Pack> p in All()) foreach (PackTile t in p.Value.Lists) found.Add(new KeyValuePair<string, string>(p.Key + "#" + t.Id + ListMark, p.Value.Name + ": " + t.Name));
            return found;
        }

        // What is in a list now. When that is nothing, why says so.
        public List<LiveItem> Items(string arg, out string why)
        {
            var items = new List<LiveItem>();
            Pack p;
            string id;
            PackTile t = Find(arg, out p, out id);
            why = p == null ? "Pack not added" : t == null ? "Not in the pack" : null;
            if (why != null) return items;
            Dictionary<string, string> values = SettingsOf(id);
            if (Missing(p, values) != null) { why = "Needs its settings"; return items; }
            TilePack a = Newest(arg, t, out why);
            if (a == null) { why = why ?? "Loading"; return items; }
            object at = t.Items == "" ? a.Json : At(a, t.Items);
            // Some answers have their items by name instead of in a row.
            var map = at as IDictionary<string, object>;
            var list = map != null ? map.Values.ToList() : at as IList;
            if (list == null) { why = "No list there"; return items; }
            var keys = new HashSet<string>();
            foreach (object o in list)
            {
                var one = new TilePack { Json = o, Text = Fetcher.Format(o) ?? "", At = a.At };
                string key = Convert.ToString(At(one, t.Key), CultureInfo.InvariantCulture);
                if (string.IsNullOrEmpty(key) || !keys.Add(key)) continue;
                PackCase c = t.Cases.Find(x => Meets(x.Test, one));
                PackRequest tap = c != null && c.Tap != null ? c.Tap : t.Tap;
                string done = c != null && c.Tap != null ? c.Done : t.Done;
                var item = new LiveItem {
                    Key = key, Label = Write(t.Title, one, values), Icon = t.Icon, Bar = Bar(t, one),
                    Value = Write(c != null && c.Value != null ? c.Value : t.Value, one, values), Detail = Write(c != null && c.Detail != null ? c.Detail : t.Detail, one, values),
                    Lit = c != null && c.Lit != null ? c.Lit.Value : Meets(t.Lit, one), Colour = c != null && c.Colour >= 0 ? c.Colour : t.Colour
                };
                if (tap != null) item.Tap = () => { Ask(arg, true, one, tap); AskAgain(arg); return string.IsNullOrEmpty(done) ? "Sent" : done; };
                items.Add(item);
                if (items.Count == MostItems) break;
            }
            if (items.Count == 0) why = t.Empty == "" ? "Nothing here now" : t.Empty;
            return items;
        }

        public TileView Describe(string arg, bool ownLabel)
        {
            if (TileIn(arg) == "") return new TileView { Detail = "Choose a tile" };
            Pack p;
            string id;
            PackTile t = Find(arg, out p, out id);
            if (t == null) return new TileView { Detail = p == null ? "Pack not added" : "Not in the pack" };
            bool figure = !string.IsNullOrEmpty(t.Value);
            Dictionary<string, string> values = SettingsOf(id);
            if (Missing(p, values) != null) return new TileView { Value = figure ? "--" : "", Detail = "Needs its settings" };
            if (t.Asks != "" && TextIn(arg) == "") return new TileView { Value = figure ? "--" : "", Detail = "Fill in its box" };
            if (t.Show == null) return new TileView();
            string why;
            TilePack a = Newest(arg, t, out why);
            if (a == null) return new TileView { Value = figure ? "--" : "", Detail = why ?? "Loading" };
            values["text"] = TextIn(arg);
            var view = new TileView { Value = Write(t.Value, a, values), Detail = Write(t.Detail, a, values), Lit = Meets(t.Lit, a), Bar = Bar(t, a) };
            if (t.None != "" && Lacks(figure ? t.Value : t.Detail, a)) { if (figure) view.Value = "--"; view.Detail = Write(t.None, a, values); }
            if (ownLabel && t.Title != "") { string title = Text.Ascii(Write(t.Title, a, values)); if (title != "" && title != "--") view.Label = title; }
            return view;
        }

        // Returns a short note to show for a moment, or null.
        public string Tap(string arg)
        {
            Pack p;
            string id;
            PackTile t = Find(arg, out p, out id);
            if (t == null || t.Tap == null) return null;
            if (t.Asks != "" && TextIn(arg) == "") return "Fill in its box";
            Ask(arg, true);
            AskAgain(arg);
            return t.Done == "" ? "Sent" : t.Done;
        }
    }

    // ---- The windows ----

    class PacksSetup : SetupForm
    {
        readonly Packs packs;
        readonly ListBox list = new ListBox { Bounds = new Rectangle(16, 72, 464, 104), IntegralHeight = false };
        readonly List<string> ids = new List<string>();
        readonly Button remove = new Button { Text = "Remove", Bounds = new Rectangle(380, 182, 100, 28) }, settings = new Button { Text = "Settings...", Bounds = new Rectangle(272, 182, 100, 28) },
                        update = new Button { Text = "Check for update", Bounds = new Rectangle(134, 182, 130, 28) };
        readonly TextBox link;
        readonly Label note;
        readonly Config config;
        bool gone;

        // wanted: the link of one to offer straight away.
        public PacksSetup(Config config, Packs packs, string wanted = null) : base("Tile packs", 352)
        {
            this.config = config;
            this.packs = packs;
            Status = () => packs.Status;
            Go.Text = "Add...";
            Say("More tiles, made by other people. Paste a link to a pack on GitHub, and HoboDeck shows what it connects to before you add it. Packs cannot run programs, press keys or see your files.", 14, 52);
            Controls.AddRange(new Control[] { list, remove, settings, update });
            link = Ask("GitHub link", 222, "", false);
            note = Say("Packs come from their authors, not from HoboDeck. Only give one a key or password if you trust whoever made it.", 254, 46, true);
            list.SelectedIndexChanged += delegate { Follow(); };
            remove.Click += delegate {
                string id = Chosen;
                if (id == null || MessageBox.Show(this, "Remove " + list.Text + "?\n\nIts tiles stay on your pages, but do nothing until it is added again. Its settings are deleted.", "HoboDeck", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                packs.Remove(id);
                Fill(null);
            };
            settings.Click += delegate { if (Chosen != null) Settings(Chosen); };
            update.Click += delegate { SavedPack s = config.Packs.Find(p => p.Id == Chosen); if (s != null) Get(s.Id, s.Source); };
            Go.Click += delegate {
                string id, address;
                Packs.Locate(link.Text, out id, out address);
                if (id == null) { note.Text = "That should be a link such as https://github.com/someone/their-pack."; return; }
                Get(id, address);
            };
            FormClosed += delegate { gone = true; };
            if (wanted != null) Shown += delegate { link.Text = wanted; Go.PerformClick(); };
            Fill(null);
            Theme.Apply(this, "Tile packs", "Add tiles that other people have made");
        }

        string Chosen { get { return list.SelectedIndex < 0 ? null : ids[list.SelectedIndex]; } }

        void Fill(string select)
        {
            list.Items.Clear();
            ids.Clear();
            Dictionary<string, Pack> all = packs.All();
            foreach (SavedPack s in config.Packs)
            {
                Pack p;
                list.Items.Add((all.TryGetValue(s.Id, out p) ? p.Name : "(cannot be read)") + "   " + s.Id);
                ids.Add(s.Id);
            }
            if (select != null) list.SelectedIndex = ids.IndexOf(select);
            Follow();
        }

        void Follow()
        {
            Pack p = null;
            remove.Enabled = update.Enabled = Chosen != null;
            settings.Enabled = Chosen != null && packs.All().TryGetValue(Chosen, out p) && p.Settings.Count > 0;
        }

        void Settings(string id)
        {
            Pack p;
            if (packs.All().TryGetValue(id, out p) && p.Settings.Count > 0) using (var f = new PackSettings(packs, id, p)) f.ShowDialog(this);
        }

        void Busy(bool on) { Go.Enabled = !on; if (on) update.Enabled = remove.Enabled = settings.Enabled = false; else Follow(); }

        void Get(string id, string address)
        {
            Busy(true);
            note.Text = "Getting it...";
            ThreadPool.QueueUserWorkItem(delegate {
                string json = null, said = null;
                Pack p = null;
                try { json = Packs.Fetch(address); p = Pack.Read(json); }
                catch (FormatException e) { said = "That pack has a mistake in it: " + e.Message + "."; }
                catch (Exception e) { said = Http.Code(e) == 404 || e is FileNotFoundException || e is DirectoryNotFoundException ? "There is no " + Pack.FileName + " there, so it is not a tile pack." : "That did not work: " + Http.Why(e) + "."; }
                try { if (!gone) BeginInvoke((Action)delegate { if (!gone) Got(id, address, json, p, said); }); } catch (InvalidOperationException) { }
            });
        }

        void Got(string id, string address, string json, Pack p, string said)
        {
            Busy(false);
            if (said != null) { note.Text = said; return; }
            SavedPack had = config.Packs.Find(x => x.Id == id);
            Pack before = null;
            if (had != null)
            {
                if (had.Json == json) { note.Text = p.Name + " is up to date."; return; }
                packs.All().TryGetValue(id, out before);
            }
            note.Text = "";
            string about = p.Name + "\nFrom " + (address.StartsWith("https://") ? "github.com/" + id : address) + "\n\n" + p.Describe(before) + (had == null ? "Add this pack?" : "This has changed since you added it. Use the new one?");
            if (MessageBox.Show(this, about, had == null ? "Add a tile pack" : "Update a tile pack", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            packs.Add(id, address, json);
            Log.Write("tile pack " + (had == null ? "added: " : "updated: ") + id);
            link.Text = "";
            Fill(id);
            if (Packs.Missing(p, packs.SettingsOf(id)) != null) Settings(id);
            note.Text = p.Tiles.Count > 0 ? "Done. Choose Tile pack for a square on the Tiles tab." + (p.Lists.Count > 0 ? " Its live pages are under Fill empty squares there." : "") : "Done. On the Tiles tab, choose it for a page under Fill empty squares.";
        }
    }

    class PackSettings : SetupForm
    {
        public PackSettings(Packs packs, string id, Pack p) : base(p.Name, 76 + p.Settings.Count * 58)
        {
            Status = () => Packs.Missing(p, packs.SettingsOf(id)) == null ? "ready" : "not filled in yet";
            Go.Text = "Save";
            Dictionary<string, string> had = packs.SettingsOf(id);
            var boxes = new List<TextBox>();
            int y = 14;
            foreach (PackSetting s in p.Settings)
            {
                string v;
                had.TryGetValue(s.Id, out v);
                TextBox box = Ask(s.Name, y, s.Secret ? "" : v ?? "", s.Secret);
                Label hint = Say(s.Secret && !string.IsNullOrEmpty(v) ? "Already saved. Leave blank to keep it." : s.Hint == "" && s.Optional ? "Can be left blank." : s.Hint != "" ? s.Hint : s.Address ? "Such as http://192.168.1.20" : "", y + 25, 30, true);
                hint.SetBounds(120, y + 25, 360, 30);
                boxes.Add(box);
                y += 58;
            }
            Go.Click += delegate {
                var now = new Dictionary<string, string>();
                for (int i = 0; i < boxes.Count; i++)
                {
                    PackSetting s = p.Settings[i];
                    string typed = boxes[i].Text.Trim(), old;
                    if (typed == "" && s.Secret && had.TryGetValue(s.Id, out old)) typed = old;
                    if (s.Address && typed != "")
                    {
                        typed = Packs.Address(typed);
                        if (typed == null) { MessageBox.Show(this, s.Name + " should be like http://192.168.1.20.", "HoboDeck"); return; }
                    }
                    now[s.Id] = typed;
                }
                packs.SaveSettings(id, now);
                DialogResult = DialogResult.OK;
            };
            Theme.Apply(this, p.Name, "Stored encrypted on this PC");
        }
    }
}
