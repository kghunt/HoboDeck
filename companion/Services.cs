// Tiles that show and control other things: the song playing, weather, calendars, Home Assistant and Twitch.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace HoboDeck
{
    static class Http
    {
        // Sends a request and returns the answer. Headers are "Name: value".
        public static string Send(string method, string url, string body = null, string type = null, params string[] headers)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = method;
            request.ServicePoint.Expect100Continue = false;
            request.Timeout = request.ReadWriteTimeout = 8000;
            request.UserAgent = "HoboDeck";
            request.AutomaticDecompression = DecompressionMethods.GZip;
            // A token must never follow a redirect to somewhere else.
            request.AllowAutoRedirect = headers.Length == 0;
            foreach (string h in headers) request.Headers.Add(h);
            if (body != null)
            {
                byte[] data = Encoding.UTF8.GetBytes(body);
                request.ContentType = type ?? "application/json";
                request.ContentLength = data.Length;
                using (Stream s = request.GetRequestStream()) s.Write(data, 0, data.Length);
            }
            else if (method == "POST") request.ContentLength = 0;
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                if ((int)response.StatusCode >= 300) throw new IOException("Sent elsewhere");
                return reader.ReadToEnd();
            }
        }

        public static int Code(Exception e)
        {
            var web = e as WebException;
            var response = web == null ? null : web.Response as HttpWebResponse;
            return response == null ? 0 : (int)response.StatusCode;
        }

        // Short enough for a tile.
        public static string Why(Exception e)
        {
            if (e is Trouble) return e.Message;
            int code = Code(e);
            if (code == 401 || code == 403) return "Not allowed";
            if (code == 404) return "Not found";
            if (code != 0) return "Error " + code;
            var web = e as WebException;
            return web != null ? (web.Status == WebExceptionStatus.Timeout ? "Timeout" : "Offline") : "Failed";
        }

        public static object Parse(string text) { return new JavaScriptSerializer { MaxJsonLength = 64 << 20 }.DeserializeObject(text); }
        public static string Json(object o) { return new JavaScriptSerializer().Serialize(o); }

        public static Dictionary<string, object> Map(object o, string name = null)
        {
            var d = o as Dictionary<string, object>;
            object v;
            return name == null ? d : d != null && d.TryGetValue(name, out v) ? v as Dictionary<string, object> : null;
        }

        public static object Get(object o, string name)
        {
            var d = o as Dictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(name, out v) ? v : null;
        }

        public static string Str(object o, string name) { return Convert.ToString(Get(o, name), CultureInfo.InvariantCulture); }
        public static double Num(object o) { return Convert.ToDouble(o, CultureInfo.InvariantCulture); }

        // The first item of a list called data, as Twitch answers with.
        public static object First(object o)
        {
            var list = Get(o, "data") as IList;
            return list == null || list.Count == 0 ? null : list[0];
        }
    }

    // Something to tell the user, in words that fit a tile.
    class Trouble : Exception { public Trouble(string message) : base(message) { } }

    // The answer to a question that is asked again now and then, in the background, while it is wanted.
    class Latest<T> where T : class
    {
        readonly Func<T> ask;
        readonly TimeSpan every, keep;
        T value;
        string error, logged;
        DateTime next = DateTime.MinValue, got;
        bool busy;
        int round;

        public Latest(Func<T> ask, double everySeconds, double keepSeconds)
        {
            this.ask = ask;
            every = TimeSpan.FromSeconds(everySeconds);
            keep = TimeSpan.FromSeconds(keepSeconds);
        }

        // Null until there is an answer; why is then the reason, or null while the first one is on its way.
        public T Get(out string why)
        {
            lock (this)
            {
                if (!busy && DateTime.UtcNow >= next) { busy = true; int mine = round; ThreadPool.QueueUserWorkItem(delegate { Run(mine); }); }
                // An answer outlives a failure or two, but not for long.
                if (value != null && error != null && DateTime.UtcNow - got > keep) value = null;
                why = value == null ? error : null;
                return value;
            }
        }

        public void Again() { lock (this) next = DateTime.MinValue; }
        public void Forget() { lock (this) { round++; busy = false; value = null; error = null; next = DateTime.MinValue; } }

        void Run(int mine)
        {
            T v = null;
            string failed = null;
            try { v = ask(); }
            catch (Exception e)
            {
                failed = Http.Why(e);
                if (logged != failed) Log.Write(typeof(T).Name.ToLowerInvariant() + ": " + (logged = failed) + (failed == "Failed" ? " (" + e.GetType().Name + ")" : ""));
            }
            lock (this)
            {
                if (mine != round) return;   // about somewhere that is no longer wanted
                busy = false;
                error = failed;
                next = DateTime.UtcNow + (failed == null || every.TotalSeconds < 30 ? every : TimeSpan.FromSeconds(30));
                if (failed == null) { value = v; got = DateTime.UtcNow; logged = null; }
            }
        }
    }

    // The tiles that need one of the services below.
    class Services
    {
        public readonly NowPlaying Playing = new NowPlaying();
        public readonly Weather Weather = new Weather();
        public readonly Calendar Calendar;
        public readonly HomeAssistant Home;
        public readonly Twitch Twitch;
        public readonly Steam Steam = new Steam();
        public readonly Epic Epic;
        public readonly GameServers Servers = new GameServers();
        public readonly GameData Data = new GameData();
        public readonly Fps Fps = new Fps();
        public readonly Lights Lights;
        public readonly Packs Packs;
        public readonly Scripts Scripts;
        public readonly Live Live;

        public Services(Config config)
        {
            Calendar = new Calendar(config);
            Home = new HomeAssistant(config);
            Twitch = new Twitch(config);
            Epic = new Epic(config);
            Lights = new Lights(config);
            Packs = new Packs(config);
            Scripts = new Scripts(config);
            Live = new Live(Packs, Scripts);
        }

        public static bool Has(string kind) { return kind == "light" || kind == "script" || kind == "pack" || kind == "playing" || kind == "weather" || kind == "calendar" || kind == "ha" || kind == "twitch" || kind == "steam" || kind == "epic" || kind == "server" || kind == "fps" || kind == "gamedata"; }

        public static bool Tappable(TileDef t)
        {
            return t.Kind == "light" || (t.Kind == "pack" && Packs.Tappable(t.Arg)) || t.Kind == "playing" || t.Kind == "epic" || t.Kind == "server" || (t.Kind == "ha" && HomeAssistant.Tappable(t.Arg)) || (t.Kind == "twitch" && Twitch.Tappable(t.Arg)) || (t.Kind == "steam" && Steam.Tappable(t.Arg));
        }

        public TileView Describe(TileDef t)
        {
            switch (t.Kind)
            {
                case "playing": return Playing.Describe();
                case "weather": return Weather.Describe(t.Arg);
                case "calendar": return Calendar.Describe(t.Arg, string.IsNullOrWhiteSpace(t.Label), DateTime.Now);
                case "ha": return Home.Describe(t.Arg);
                case "steam": return Steam.Describe(t.Arg, string.IsNullOrWhiteSpace(t.Label));
                case "epic": return Epic.Describe(t.Arg, string.IsNullOrWhiteSpace(t.Label));
                case "server": return Servers.Describe(t.Arg, string.IsNullOrWhiteSpace(t.Label));
                case "light": return Lights.Describe(t.Arg);
                case "pack": return Packs.Describe(t.Arg, string.IsNullOrWhiteSpace(t.Label));
                case "script": return Scripts.Describe(t.Arg);
                case "fps": return Fps.Describe(t.Arg);
                case "gamedata": return Data.Describe(t.Arg);
                default: return Twitch.Describe(t.Arg);
            }
        }

        // Returns a short note to show for a moment, or null.
        public string Tap(TileDef t)
        {
            try { return t.Kind == "playing" ? Playing.Tap() : t.Kind == "ha" ? Home.Tap(t.Arg) : t.Kind == "light" ? Lights.Tap(t.Arg) : t.Kind == "pack" ? Packs.Tap(t.Arg) : t.Kind == "twitch" ? Twitch.Tap(t.Arg) : null; }
            catch (Exception e)
            {
                string why = Http.Why(e);
                Log.Write(t.Kind + " tap: " + why);
                return why;
            }
        }
    }

    // ---- The song or video playing, from Windows' own media controls, which most players and browsers use ----

    class Song
    {
        public string Title = "", Artist = "", Key = "";
        public bool Playing;
        public IconData Art;
    }

    class NowPlaying
    {
        readonly Latest<Song> latest;
        Song last = new Song();
        DateTime artTried;

        public bool Playing { get { string why; Song s = latest.Get(out why); return s != null && s.Title != "" && s.Playing; } }

        public NowPlaying() { latest = new Latest<Song>(() => last = Read(last), 1, 5); }

        public TileView Describe()
        {
            string why;
            Song s = latest.Get(out why);
            if (s == null || s.Title == "") return new TileView { Detail = why ?? "Nothing playing" };
            return new TileView { Label = Text.Ascii(s.Title) == "" ? "Playing" : s.Title, Detail = s.Playing ? s.Artist : "Paused", Icon = s.Art };
        }

        public string Tap()
        {
            bool done = false;
            try { done = Toggle(); }
            catch (Exception e) { Log.Write("now playing: " + e.GetType().Name); }
            if (!done) TileActions.Run(new TileDef { Kind = "media", Arg = "PlayPause" });
            latest.Again();
            return null;
        }

        static R Wait<R>(IAsyncOperation<R> op)
        {
            DateTime end = DateTime.UtcNow.AddSeconds(4);
            while (op.Status == AsyncStatus.Started)
            {
                if (DateTime.UtcNow > end) { op.Cancel(); throw new TimeoutException(); }
                Thread.Sleep(4);
            }
            return op.GetResults();
        }

        // The one Windows would control, or else any that is playing.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static GlobalSystemMediaTransportControlsSession Session()
        {
            GlobalSystemMediaTransportControlsSessionManager m = Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
            GlobalSystemMediaTransportControlsSession at = m.GetCurrentSession();
            if (at != null && Plays(at)) return at;
            foreach (GlobalSystemMediaTransportControlsSession s in m.GetSessions()) if (Plays(s)) return s;
            return at;
        }

        static bool Plays(GlobalSystemMediaTransportControlsSession s) { return s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool Toggle()
        {
            GlobalSystemMediaTransportControlsSession s = Session();
            return s != null && Wait(s.TryTogglePlayPauseAsync());
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        Song Read(Song before)
        {
            GlobalSystemMediaTransportControlsSession s = Session();
            if (s == null) return new Song();
            GlobalSystemMediaTransportControlsSessionMediaProperties p = Wait(s.TryGetMediaPropertiesAsync());
            var song = new Song { Title = (p.Title ?? "").Trim(), Artist = (p.Artist ?? "").Trim(), Playing = Plays(s) };
            song.Key = song.Title + "\n" + song.Artist;
            bool same = song.Key == before.Key;
            if (same) song.Art = before.Art;
            // The picture can turn up a little after the title does.
            if (p.Thumbnail != null && (!same || (song.Art == null && DateTime.UtcNow - artTried > TimeSpan.FromSeconds(4))))
            {
                artTried = DateTime.UtcNow;
                try { song.Art = Art(p.Thumbnail); }
                catch (Exception e) { Log.Write("album art: " + e.GetType().Name); }
            }
            return song;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static IconData Art(IRandomAccessStreamReference picture)
        {
            IRandomAccessStreamWithContentType from = Wait(picture.OpenReadAsync());
            if (from.Size == 0 || from.Size > 20 << 20) return null;
            var reader = new DataReader(from);
            DataReaderLoadOperation load = reader.LoadAsync((uint)from.Size);
            DateTime end = DateTime.UtcNow.AddSeconds(4);
            while (load.Status == AsyncStatus.Started) { if (DateTime.UtcNow > end) throw new TimeoutException(); Thread.Sleep(4); }
            var data = new byte[reader.UnconsumedBufferLength];
            reader.ReadBytes(data);
            using (var m = new MemoryStream(data))
            using (var all = new Bitmap(m))
            {
                // The middle square, as video pictures are wide.
                int side = Math.Min(all.Width, all.Height);
                using (Bitmap square = all.Clone(new Rectangle((all.Width - side) / 2, (all.Height - side) / 2, side, side), System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                using (Bitmap small = Icons.Fit(square, IconData.Size)) return Icons.Remember(Icons.Colours(small));
            }
        }
    }

    // ---- Weather from Open-Meteo, which needs no account ----

    class Weather
    {
        public static string Api = "https://api.open-meteo.com", Places = "https://geocoding-api.open-meteo.com";

        class Now { public double Temp, High, Low; public int Code; public bool Day; }
        readonly Dictionary<string, Latest<Now>> places = new Dictionary<string, Latest<Now>>();

        // A tile's setting is name|latitude|longitude, then |f for Fahrenheit.
        public static bool Parse(string arg, out string name, out double lat, out double lon, out bool f)
        {
            string[] p = (arg ?? "").Split('|');
            name = p[0];
            lat = lon = 0;
            f = p.Length > 3 && p[3] == "f";
            return p.Length >= 3 && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lat) && double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out lon);
        }

        // Places with this name: what to show, and the setting for a tile.
        public static List<KeyValuePair<string, string>> Find(string name)
        {
            var found = new List<KeyValuePair<string, string>>();
            object all = Http.Parse(Http.Send("GET", Places + "/v1/search?count=8&language=en&format=json&name=" + Uri.EscapeDataString(name)));
            var list = Http.Get(all, "results") as IList;
            if (list == null) return found;
            foreach (object r in list)
            {
                var parts = new List<string>();
                foreach (string k in new[] { "name", "admin1", "country" })
                {
                    string part = Http.Str(r, k);
                    if (part != "" && !parts.Contains(part)) parts.Add(part);
                }
                string arg = Http.Str(r, "name").Replace("|", " ") + "|" + Http.Num(Http.Get(r, "latitude")).ToString("0.00", CultureInfo.InvariantCulture)
                           + "|" + Http.Num(Http.Get(r, "longitude")).ToString("0.00", CultureInfo.InvariantCulture);
                found.Add(new KeyValuePair<string, string>(string.Join(", ", parts), arg));
            }
            return found;
        }

        static Now Ask(double lat, double lon, bool f)
        {
            object all = Http.Parse(Http.Send("GET", string.Format(CultureInfo.InvariantCulture,
                "{0}/v1/forecast?latitude={1:0.00}&longitude={2:0.00}&current=temperature_2m,weather_code,is_day&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&timezone=auto{3}",
                Api, lat, lon, f ? "&temperature_unit=fahrenheit" : "")));
            object now = Http.Get(all, "current"), day = Http.Get(all, "daily");
            return new Now {
                Temp = Http.Num(Http.Get(now, "temperature_2m")), Code = (int)Http.Num(Http.Get(now, "weather_code")), Day = Http.Num(Http.Get(now, "is_day")) == 1,
                High = Http.Num(((IList)Http.Get(day, "temperature_2m_max"))[0]), Low = Http.Num(((IList)Http.Get(day, "temperature_2m_min"))[0])
            };
        }

        public TileView Describe(string arg)
        {
            string name, why;
            double lat, lon;
            bool f;
            if (!Parse(arg, out name, out lat, out lon, out f)) return new TileView { Value = "--", Detail = "Choose a place" };
            Latest<Now> l;
            lock (places) if (!places.TryGetValue(arg, out l)) places[arg] = l = new Latest<Now>(() => Ask(lat, lon, f), 600, 7200);
            Now w = l.Get(out why);
            if (w == null) return new TileView { Value = "--", Detail = why ?? "Loading" };
            string icon, words = Words(w.Code, w.Day, out icon);
            return new TileView { Value = Round(w.Temp) + (f ? " F" : " C"), Detail = words + " " + Round(w.High) + "/" + Round(w.Low), Icon = Icons.Get(icon) };
        }

        static string Round(double t) { return ((int)Math.Round(t, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture); }

        // The World Meteorological Organization's codes.
        public static string Words(int code, bool day, out string icon)
        {
            icon = "s:2601";
            if (code <= 1) { icon = day ? "s:2600" : "s:1F319"; return day ? "Sunny" : "Clear"; }
            if (code <= 3) return "Cloudy";
            if (code <= 48) { icon = "s:1F32B"; return "Foggy"; }
            if (code >= 95) { icon = "s:26A1"; return "Thunder"; }
            if ((code >= 71 && code <= 77) || code == 85 || code == 86) { icon = "s:2744"; return "Snow"; }
            icon = "s:1F327";
            return code <= 57 ? "Drizzle" : code >= 80 ? "Showers" : "Rain";
        }
    }

    // ---- Home Assistant, over its REST API ----

    class HomeAssistant
    {
        public class Entity { public string Id, Name; }
        class State { public string Is = "", Unit = ""; public double Bright = -1; }
        class Entities { public List<Entity> All = new List<Entity>(); }

        // What can be put on a tile, in the order they are listed.
        static readonly string[] Domains = { "light", "switch", "scene", "script", "fan", "cover", "media_player", "input_boolean", "button", "input_button", "automation", "lock", "climate", "sensor", "binary_sensor" };
        static readonly string[] DomainNames = { "Light", "Switch", "Scene", "Script", "Fan", "Cover", "Player", "Switch", "Button", "Button", "Automation", "Lock", "Heating", "Sensor", "Sensor" };

        readonly Config config;
        readonly Latest<Entities> entities;
        readonly Dictionary<string, Latest<State>> states = new Dictionary<string, Latest<State>>();

        public HomeAssistant(Config config)
        {
            this.config = config;
            entities = new Latest<Entities>(ListAll, 30, 300);
        }

        public bool Ready { get { return config.HaHost != "" && config.HaEnc != null; } }

        public string Status
        {
            get
            {
                if (!Ready) return "not set up (optional)";
                string why;
                Entities e = entities.Get(out why);
                return e != null ? "connected, " + e.All.Count + " things to choose from" : why == null ? "connecting..." : why == "Not allowed" ? "the token was not accepted" : why.ToLowerInvariant();
            }
        }

        // For a tile's list. Empty until connected.
        public List<Entity> List { get { string why; Entities e = Ready ? entities.Get(out why) : null; return e == null ? new List<Entity>() : e.All; } }

        public void Save(string host, string token)
        {
            config.Change(c => { c.HaHost = host; c.HaEnc = token == "" ? null : Config.Encrypt(token); });
            entities.Forget();
            lock (states) states.Clear();
        }

        // http://homeassistant.local:8123, from whatever was typed; null if it is no address.
        public static string Address(string typed)
        {
            typed = typed.Trim().TrimEnd('/');
            if (typed == "") return null;
            if (typed.IndexOf("://", StringComparison.Ordinal) < 0) typed = "http://" + typed;
            Uri u;
            if (!Uri.TryCreate(typed, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https") || u.Host == "") return null;
            return u.Scheme + "://" + u.Host + (u.IsDefaultPort && u.Scheme == "http" && typed.IndexOf(":80", StringComparison.Ordinal) < 0 ? ":8123" : u.IsDefaultPort ? "" : ":" + u.Port);
        }

        string Send(string method, string path, string body = null)
        {
            if (!Ready) throw new Trouble("Not set up");
            return Http.Send(method, config.HaHost + path, body, null, "Authorization: Bearer " + config.HaToken);
        }

        Entities ListAll()
        {
            var e = new Entities();
            foreach (object s in (IList)Http.Parse(Send("GET", "/api/states")))
            {
                string id = Http.Str(s, "entity_id"), name = Http.Str(Http.Get(s, "attributes"), "friendly_name");
                if (Array.IndexOf(Domains, id.Split('.')[0]) >= 0) e.All.Add(new Entity { Id = id, Name = name == "" ? id : name.Replace("|", " ") });
            }
            e.All.Sort((a, b) => {
                int order = Array.IndexOf(Domains, a.Id.Split('.')[0]) - Array.IndexOf(Domains, b.Id.Split('.')[0]);
                return order != 0 ? order : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            });
            return e;
        }

        // "Light: Desk"
        public static string Title(string id, string name)
        {
            int d = Array.IndexOf(Domains, id.Split('.')[0]);
            return (d < 0 ? "Other" : DomainNames[d]) + ": " + name;
        }

        static string Id(string arg)
        {
            string id = (arg ?? "").Split('|')[0];
            return Regex.IsMatch(id, @"^[a-z_]+\.[a-z0-9_]+$") ? id : null;   // it goes into an address
        }

        // Is it something that is on or off, open or closed, or playing?
        public static bool HasState(string id) { string d = id.Split('.')[0]; return d != "sensor" && d != "climate" && d != "scene" && d != "button" && d != "input_button"; }
        // Null while that is not known.
        public bool? On(string arg) { TileView v = Describe(arg); return Ready && Id(arg) != null ? v.Lit : (bool?)null; }

        static bool Senses(string domain) { return domain == "sensor" || domain == "binary_sensor" || domain == "climate"; }
        public static bool Tappable(string arg) { string id = Id(arg); return id != null && !Senses(id.Split('.')[0]); }

        State Ask(string id)
        {
            object s = Http.Parse(Send("GET", "/api/states/" + id)), a = Http.Get(s, "attributes");
            var got = new State { Is = Http.Str(s, "state"), Unit = Http.Str(a, "unit_of_measurement") };
            if (Http.Get(a, "brightness") != null) got.Bright = Http.Num(Http.Get(a, "brightness"));
            if (id.StartsWith("climate.") && Http.Get(a, "current_temperature") != null) { got.Unit = got.Is; got.Is = Http.Str(a, "current_temperature"); }
            return got;
        }

        Latest<State> StateOf(string id)
        {
            lock (states)
            {
                Latest<State> l;
                if (!states.TryGetValue(id, out l)) states[id] = l = new Latest<State>(() => Ask(id), 2, 10);
                return l;
            }
        }

        public TileView Describe(string arg)
        {
            string id = Id(arg), why;
            if (id == null) return new TileView { Detail = "Choose something" };
            if (!Ready) return new TileView { Detail = "Not set up" };
            State s = StateOf(id).Get(out why);
            string domain = id.Split('.')[0];
            bool reading = domain == "sensor" || domain == "climate";
            var v = new TileView();
            if (s == null) { v.Detail = why ?? "Loading"; if (reading) v.Value = "--"; return v; }
            if (s.Is == "unavailable" || s.Is == "unknown")
            {
                // A button that has never been pressed is unknown too.
                if (reading) v.Value = "--";
                v.Detail = s.Is == "unavailable" ? "Unavailable" : "";
                return v;
            }
            double n;
            if (reading)
            {
                bool number = double.TryParse(s.Is, NumberStyles.Float, CultureInfo.InvariantCulture, out n);
                string value = number ? n.ToString(Math.Abs(n) >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture) : Capital(s.Is);
                if (domain == "climate") { v.Value = value + " C"; v.Detail = Capital(s.Unit); }
                else if (Text.Ascii(s.Unit).Length <= 2) v.Value = value + (s.Unit == "%" ? "%" : " " + s.Unit);
                else { v.Value = value; v.Detail = s.Unit; }
                return v;
            }
            if (domain == "scene" || domain == "script" || domain == "button" || domain == "input_button") { v.Lit = domain == "script" && s.Is == "on"; if (v.Lit) v.Detail = "Running"; return v; }
            v.Lit = s.Is == "on" || s.Is == "open" || s.Is == "opening" || s.Is == "unlocked" || s.Is == "playing";
            v.Detail = Capital(s.Is) + (s.Is == "on" && s.Bright >= 0 ? ", " + Math.Max(1, Math.Round(s.Bright / 2.55)) + "%" : "");
            return v;
        }

        static string Capital(string s) { s = s.Replace('_', ' '); return s == "" ? s : char.ToUpperInvariant(s[0]) + s.Substring(1); }

        public string Tap(string arg)
        {
            string id = Id(arg), domain = id.Split('.')[0];
            string service = domain == "scene" || domain == "script" ? domain + "/turn_on"
                           : domain == "button" || domain == "input_button" ? domain + "/press"
                           : domain == "automation" ? "automation/trigger"
                           : domain == "media_player" ? "media_player/media_play_pause"
                           : domain == "cover" ? "cover/toggle"
                           : domain == "lock" ? "lock/lock"   // never unlocks: a deck is too easy to brush against
                           : "homeassistant/toggle";
            Send("POST", "/api/services/" + service, Http.Json(new Dictionary<string, object> { { "entity_id", id } }));
            Log.Write("home assistant " + service);
            StateOf(id).Again();
            return service.EndsWith("turn_on") || service.EndsWith("press") || service.EndsWith("trigger") ? "Done" : null;
        }
    }

    // ---- Twitch ----

    class Twitch
    {
        public static string Api = "https://api.twitch.tv/helix", SignIn = "https://id.twitch.tv/oauth2";
        public const string Scopes = "clips:edit channel:manage:broadcast user:write:chat";
        public static readonly string[] Actions = { "viewers", "followers", "clip", "marker", "say|" };
        public static readonly string[] ActionNames = { "Viewers, and time live", "Followers", "Make a clip", "Add a stream marker", "Say something in my chat" };

        class User { public string Id, Name; }
        class Stream { public bool Live; public long Viewers; public DateTime Since; }
        class Count { public long Total; }

        readonly Config config;
        readonly Latest<User> user;
        readonly Latest<Stream> stream;
        readonly Latest<Count> followers;
        readonly object tokens = new object();

        public Twitch(Config config)
        {
            this.config = config;
            user = new Latest<User>(() => { object u = Http.First(Send("GET", "/users")); if (u == null) throw new Trouble("No account"); return new User { Id = Http.Str(u, "id"), Name = Http.Str(u, "display_name") }; }, 3600, 86400);
            stream = new Latest<Stream>(() => {
                object s = Http.First(Send("GET", "/streams?user_id=" + Me().Id));
                return s == null ? new Stream() : new Stream { Live = true, Viewers = (long)Http.Num(Http.Get(s, "viewer_count")),
                    Since = DateTime.Parse(Http.Str(s, "started_at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal) };
            }, 30, 120);
            followers = new Latest<Count>(() => new Count { Total = (long)Http.Num(Http.Get(Send("GET", "/channels/followers?first=1&broadcaster_id=" + Me().Id), "total")) }, 60, 600);
        }

        public bool Ready { get { return config.TwitchId != "" && config.TwitchAccessEnc != null; } }

        public string Status
        {
            get
            {
                if (!Ready) return config.TwitchId == "" ? "not set up (optional)" : "not signed in";
                string why;
                User u = user.Get(out why);
                return u != null ? "signed in as " + u.Name : why == null ? "connecting..." : why.ToLowerInvariant();
            }
        }

        // Waits for the account to be known, which it nearly always is.
        User Me()
        {
            for (int i = 0; i < 80; i++)
            {
                string why;
                User u = user.Get(out why);
                if (u != null) return u;
                if (why != null) throw new Trouble(why);
                Thread.Sleep(100);
            }
            throw new Trouble("Timeout");
        }

        object Send(string method, string path, object body = null)
        {
            if (!Ready) throw new Trouble("Not signed in");
            string token = config.TwitchAccess;
            try { return Call(method, path, body, token); }
            catch (WebException e)
            {
                if (Http.Code(e) != 401) throw;
                Renew(token);
                return Call(method, path, body, config.TwitchAccess);
            }
        }

        object Call(string method, string path, object body, string token)
        {
            string text = Http.Send(method, Api + path, body == null ? null : Http.Json(body), null, "Client-Id: " + config.TwitchId, "Authorization: Bearer " + token);
            return text == "" ? null : Http.Parse(text);
        }

        // Tokens last about four hours, and each refresh token works once.
        void Renew(string old)
        {
            lock (tokens)
            {
                if (config.TwitchAccess != old) return;   // another tile has just done it
                string refresh = config.TwitchRefresh;
                if (string.IsNullOrEmpty(refresh)) throw new Trouble("Sign in again");
                try
                {
                    object got = Http.Parse(Form("/token", "client_id", config.TwitchId, "grant_type", "refresh_token", "refresh_token", refresh));
                    Keep(got);
                }
                catch (WebException e)
                {
                    if (Http.Code(e) != 400 && Http.Code(e) != 401) throw;
                    config.Change(c => c.TwitchAccessEnc = c.TwitchRefreshEnc = null);
                    throw new Trouble("Sign in again");
                }
            }
        }

        void Keep(object got)
        {
            string access = Http.Str(got, "access_token"), refresh = Http.Str(got, "refresh_token");
            if (access == "") throw new Trouble("Sign in again");
            config.Change(c => { c.TwitchAccessEnc = Config.Encrypt(access); c.TwitchRefreshEnc = refresh == "" ? null : Config.Encrypt(refresh); });
        }

        static string Form(string path, params string[] pairs)
        {
            var body = new StringBuilder();
            for (int i = 0; i < pairs.Length; i += 2) body.Append(i == 0 ? "" : "&").Append(pairs[i]).Append('=').Append(Uri.EscapeDataString(pairs[i + 1]));
            return Http.Send("POST", SignIn + path, body.ToString(), "application/x-www-form-urlencoded");
        }

        // Signing in without a password going anywhere near HoboDeck: Twitch gives a code to approve in a browser.
        public class Code { public string Device, User, Page; public int Every; public DateTime Ends; }

        public static Code Begin(string clientId)
        {
            object c = Http.Parse(Form("/device", "client_id", clientId, "scopes", Scopes));
            return new Code { Device = Http.Str(c, "device_code"), User = Http.Str(c, "user_code"), Page = Http.Str(c, "verification_uri"),
                              Every = Math.Max(1, (int)Http.Num(Http.Get(c, "interval") ?? 5)), Ends = DateTime.UtcNow.AddSeconds(Http.Num(Http.Get(c, "expires_in") ?? 1800)) };
        }

        // True once it has been approved, false while waiting.
        public bool Finish(string clientId, Code code)
        {
            object got;
            try
            {
                got = Http.Parse(Form("/token", "client_id", clientId, "scopes", Scopes, "device_code", code.Device, "grant_type", "urn:ietf:params:oauth:grant-type:device_code"));
            }
            catch (WebException e)
            {
                if (Http.Code(e) != 400) throw;
                string why;
                using (var r = new StreamReader(e.Response.GetResponseStream())) why = r.ReadToEnd();
                if (why.Contains("authorization_pending")) return false;
                throw new Trouble(why.Contains("invalid device code") ? "The code ran out. Try again." : "Twitch did not accept that.");
            }
            config.Change(c => c.TwitchId = clientId);
            Keep(got);
            Fresh();
            Log.Write("twitch: signed in");
            return true;
        }

        public void SignOut()
        {
            config.Change(c => c.TwitchAccessEnc = c.TwitchRefreshEnc = null);
            Fresh();
        }

        void Fresh() { user.Forget(); stream.Forget(); followers.Forget(); }

        public static bool Tappable(string arg) { arg = arg ?? ""; return arg == "clip" || arg == "marker" || arg.StartsWith("say|"); }

        public TileView Describe(string arg)
        {
            arg = arg ?? "";
            string why;
            bool number = arg == "viewers" || arg == "followers";
            if (!Ready) return new TileView { Value = number ? "--" : "", Detail = "Not signed in" };
            if (arg == "followers")
            {
                Count c = followers.Get(out why);
                return new TileView { Value = c == null ? "--" : Short(c.Total), Detail = c == null ? why ?? "Loading" : "" };
            }
            if (arg.StartsWith("say|")) return new TileView();
            Stream s = stream.Get(out why);
            if (s == null) return new TileView { Value = number ? "--" : "", Detail = why ?? "Loading" };
            if (arg != "viewers") return new TileView { Detail = s.Live ? "" : "Offline" };
            TimeSpan up = DateTime.UtcNow - s.Since;
            return new TileView { Value = s.Live ? Short(s.Viewers) : "--", Detail = s.Live ? "Live " + (int)up.TotalHours + ":" + up.Minutes.ToString("00") : "Offline", Lit = s.Live };
        }

        static string Short(long n) { return n < 100000 ? n.ToString(CultureInfo.InvariantCulture) : n < 1000000 ? n / 1000 + "k" : (n / 1000000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M"; }

        public string Tap(string arg)
        {
            string me = Me().Id;
            try
            {
                if (arg == "clip") { Send("POST", "/clips?broadcaster_id=" + me); Log.Write("twitch clip"); return "Clip made"; }
                if (arg == "marker") { Send("POST", "/streams/markers", new Dictionary<string, object> { { "user_id", me }, { "description", "HoboDeck" } }); Log.Write("twitch marker"); return "Marked"; }
            }
            catch (WebException e)
            {
                if (Http.Code(e) == 404) return "Offline";   // both need a live stream
                throw;
            }
            string say = arg.Substring(4).Trim();
            if (say == "") return "Nothing to say";
            object sent = Http.First(Send("POST", "/chat/messages", new Dictionary<string, object> { { "broadcaster_id", me }, { "sender_id", me }, { "message", say.Length > 500 ? say.Substring(0, 500) : say } }));
            return true.Equals(Http.Get(sent, "is_sent")) ? "Sent" : "Not sent";
        }
    }
}
