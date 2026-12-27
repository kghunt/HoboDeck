// Controls OBS Studio through its built-in WebSocket server (OBS 28 and later).
// Protocol: https://github.com/obsproject/obs-websocket/blob/master/docs/generated/protocol.md
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace HoboDeck
{
    class Obs
    {
        // What a tile does: one of these, scene|<name> or mute|<audio source>.
        public static readonly string[] Actions = { "stream", "record", "pause", "replay", "buffer", "cam" };
        public static readonly string[] ActionNames = { "Start / stop streaming", "Start / stop recording", "Pause recording", "Save replay", "Replay buffer on / off", "Virtual camera on / off" };

        // OBS as it was at the last look, about a second ago. Replaced whole, never changed.
        class State
        {
            public bool Stream, Record, Paused, Buffer, Cam;
            public double StreamMs, RecordMs;
            public string Scene;
            public Dictionary<string, bool> Mutes = new Dictionary<string, bool>();
        }

        // What the stream health tile can show.
        public static readonly string[] HealthArgs = { "", "dropped", "bitrate", "fps", "disk" };
        public static readonly string[] HealthNames = { "How the stream is doing", "Frames lost on the way", "Upload speed", "OBS frame rate", "Disk space left to record" };

        // OBS's counters at one look. They only ever go up, until a new stream starts.
        public class Sample
        {
            public DateTime At;
            public bool Stream, Record, Reconnecting;
            public double Bytes, Lost, Sent, Lagged, Drawn, Skipped, Encoded, Fps, DiskGb, Congestion;
        }

        readonly List<Sample> samples = new List<Sample>();   // the last 10 seconds, oldest first; also its own lock

        static double Share(double part, double whole) { return whole > 0 ? 100 * part / whole : 0; }

        // The stream's health now, from the first and last of the recent samples.
        public static TileView Judge(Sample a, Sample z, string arg)
        {
            double seconds = (z.At - a.At).TotalSeconds;
            double lost = Share(z.Lost - a.Lost, z.Sent - a.Sent), lagged = Share(z.Lagged - a.Lagged, z.Drawn - a.Drawn), skipped = Share(z.Skipped - a.Skipped, z.Encoded - a.Encoded);
            double mbps = seconds > 0 ? (z.Bytes - a.Bytes) * 8 / 1e6 / seconds : 0;
            string rate = mbps.ToString(mbps < 100 ? "0.0" : "0", CultureInfo.InvariantCulture), fps = Math.Round(z.Fps).ToString(CultureInfo.InvariantCulture);
            var v = new TileView();
            switch (arg)
            {
                case "dropped":
                    if (!z.Stream) { v.Value = "--"; v.Detail = "Off air"; break; }
                    v.Value = Share(z.Lost, z.Sent).ToString("0.0", CultureInfo.InvariantCulture) + "%";
                    v.Detail = z.Lost.ToString("0", CultureInfo.InvariantCulture) + " frames lost";
                    v.Lit = lost >= 1;
                    break;
                case "bitrate":
                    v.Value = z.Stream && seconds > 0 ? rate : "--";
                    v.Detail = !z.Stream ? "Off air" : z.Reconnecting ? "Reconnecting" : "Mb/s";
                    v.Lit = z.Stream && z.Reconnecting;
                    break;
                case "fps":
                    v.Value = fps;
                    v.Detail = lagged + skipped >= 0.1 ? (lagged + skipped).ToString("0.0", CultureInfo.InvariantCulture) + "% missed" : "None missed";
                    v.Lit = lagged >= 1 || skipped >= 1;
                    break;
                case "disk":
                    v.Value = z.DiskGb.ToString(z.DiskGb < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " GB";
                    v.Detail = "Free";
                    v.Lit = z.DiskGb < 5;
                    break;
                default:
                    if (!z.Stream && !z.Record) { v.Value = "Off air"; break; }
                    v.Lit = true;
                    if (z.Stream && z.Reconnecting) { v.Value = "Offline"; v.Detail = "Reconnecting"; }
                    else if (z.Stream && lost >= 1) { v.Value = "Dropping"; v.Detail = lost.ToString("0", CultureInfo.InvariantCulture) + "% lost: internet"; }
                    else if (skipped >= 1) { v.Value = "Overload"; v.Detail = "Encoder too slow"; }
                    else if (lagged >= 1) { v.Value = "Lagging"; v.Detail = "Graphics card busy"; }
                    else if (z.Record && z.DiskGb < 2) { v.Value = "Disk full"; v.Detail = "Under 2 GB left"; }
                    else if (z.Stream && z.Congestion >= 0.8) { v.Value = "Strained"; v.Detail = "Internet is slow"; }
                    else { v.Lit = false; v.Value = "Good"; v.Detail = (z.Stream ? rate + " Mb/s, " : "Recording, ") + fps + " fps"; }
                    break;
            }
            return v;
        }

        public TileView Health(string arg)
        {
            if (now == null) return new TileView { Value = "--", Detail = Short() };
            lock (samples) return samples.Count == 0 ? new TileView { Value = "--" } : Judge(samples[0], samples[samples.Count - 1], arg);
        }

        // How a stream or recording is doing, or null with neither.
        public TileView Live()
        {
            State s = now;
            return s == null || !(s.Stream || s.Record) ? null : Health("");
        }

        // Called with each look while there is a stream health tile.
        void Measure(Dictionary<string, object> stream, bool record)
        {
            Dictionary<string, object> r = Ask("GetStats");
            Add(new Sample {
                At = DateTime.UtcNow, Record = record, Stream = Flag(stream, "outputActive"), Reconnecting = Flag(stream, "outputReconnecting"),
                Bytes = Number(stream, "outputBytes"), Lost = Number(stream, "outputSkippedFrames"), Sent = Number(stream, "outputTotalFrames"), Congestion = Number(stream, "outputCongestion"),
                Lagged = Number(r, "renderSkippedFrames"), Drawn = Number(r, "renderTotalFrames"), Skipped = Number(r, "outputSkippedFrames"), Encoded = Number(r, "outputTotalFrames"),
                Fps = Number(r, "activeFps"), DiskGb = Number(r, "availableDiskSpace") / 1024
            });
        }

        internal void Add(Sample s)
        {
            lock (samples)
            {
                // A new stream starts counting again.
                Sample last = samples.Count == 0 ? null : samples[samples.Count - 1];
                if (last != null && (s.Stream != last.Stream || s.Bytes < last.Bytes || s.Sent < last.Sent || s.Lost < last.Lost || s.Drawn < last.Drawn || s.Lagged < last.Lagged || s.Encoded < last.Encoded || s.Skipped < last.Skipped)) samples.Clear();
                samples.RemoveAll(x => (s.At - x.At).TotalSeconds > 10);
                samples.Add(s);
            }
        }

        class Refused : Exception { public int Code; public Refused(int code, string why) : base(why) { Code = code; } }

        readonly Config config;
        readonly Func<bool> needed;   // is there an OBS tile, or is it being set up?
        readonly object gate = new object();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16 << 20 };
        ClientWebSocket socket;   // only used inside the gate once connected
        int lastId;
        volatile bool again;      // connect again straight away
        volatile State now;       // null while not connected
        volatile string status = "Not connected";
        volatile List<string> scenes = new List<string>(), inputs = new List<string>();
        string confirmId;
        DateTime confirmBy;

        public Obs(Config config, Func<bool> needed) { this.config = config; this.needed = needed; }

        public string Status { get { return status; } }
        public bool Connected { get { return now != null; } }
        public List<string> Scenes { get { return scenes; } }
        public List<string> Inputs { get { return inputs; } }   // the ones with sound

        public void Start() { new Thread(Run) { IsBackground = true, Name = "obs" }.Start(); }

        // The settings changed: connect again with the new ones.
        public void Reconnect()
        {
            status = "Connecting...";
            again = true;
            ClientWebSocket s = socket;
            if (s != null) s.Abort();
            wake.Set();
        }

        void Run()
        {
            string logged = null;
            while (true)
            {
                if (!needed()) { wake.WaitOne(1000); continue; }
                bool wrong = false;
                try { Session(); }
                catch (UnauthorizedAccessException e) { status = e.Message; wrong = true; }
                catch (Exception e)
                {
                    // Usually just that OBS is closed, so only say so once.
                    Exception why = e.GetBaseException();
                    if (Connected || status == "Connecting...") status = "OBS not open";
                    if (logged != why.Message) Log.Write("obs: " + (logged = why.Message));
                }
                finally
                {
                    now = null;
                    lock (samples) samples.Clear();
                    lock (gate) { if (socket != null) socket.Dispose(); socket = null; }
                }
                if (wrong && logged != status) Log.Write("obs: " + (logged = status));
                if (!again) wake.WaitOne(wrong ? 30000 : 4000);
            }
        }

        void Session()
        {
            again = false;
            if (status != "OBS not open") status = "Connecting...";
            lock (gate)
            {
                socket = new ClientWebSocket();
                socket.Options.Proxy = null;
                Finish(socket.ConnectAsync(new Uri("ws://" + config.ObsHost), CancellationToken.None), 5000);
                Dictionary<string, object> hello = Obj(Read(5000), "d"), auth = Obj(hello, "authentication");
                // 0 = no events: everything shown is asked for, once a second.
                var identify = new Dictionary<string, object> { { "rpcVersion", 1 }, { "eventSubscriptions", 0 } };
                if (auth != null)
                {
                    if (string.IsNullOrEmpty(config.ObsPassword)) throw new UnauthorizedAccessException("Password needed");
                    identify["authentication"] = Answer(config.ObsPassword, (string)auth["salt"], (string)auth["challenge"]);
                }
                Write(1, identify);
                if (Convert.ToInt32(Read(5000)["op"]) != 2) throw new IOException("unexpected answer");
            }
            Look();
            status = "Connected";
            Log.Write("obs connected");
            DateTime listed = DateTime.MinValue;
            while (needed())
            {
                if ((DateTime.UtcNow - listed).TotalSeconds > 15) { List(); listed = DateTime.UtcNow; }
                wake.WaitOne(1000);
                Look();
            }
            status = "Not connected";
        }

        public static string Answer(string password, string salt, string challenge)
        {
            using (SHA256 sha = SHA256.Create())
            {
                string secret = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(password + salt)));
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(secret + challenge)));
            }
        }

        void Look()
        {
            var s = new State();
            Dictionary<string, object> r = Ask("GetStreamStatus"), stream = r;
            s.Stream = Flag(r, "outputActive");
            s.StreamMs = Number(r, "outputDuration");
            r = Ask("GetRecordStatus");
            s.Record = Flag(r, "outputActive");
            s.Paused = Flag(r, "outputPaused");
            s.RecordMs = Number(r, "outputDuration");
            if (config.PagesNow.Exists(p => p.Has(t => t.Kind == "obshealth")) || config.AlertsNow.Exists(x => x.On && x.Kind == "obs")) Measure(stream, s.Record);
            else lock (samples) samples.Clear();
            // OBS refuses these when the feature is not set up.
            try { s.Buffer = Flag(Ask("GetReplayBufferStatus"), "outputActive"); } catch (Refused) { }
            try { s.Cam = Flag(Ask("GetVirtualCamStatus"), "outputActive"); } catch (Refused) { }
            s.Scene = Text(Ask("GetCurrentProgramScene"), "currentProgramSceneName");
            foreach (TilePage p in config.PagesNow)
                p.Has(t => {
                    if (t.Kind != "obs" || !t.Arg.StartsWith("mute|") || s.Mutes.ContainsKey(t.Arg.Substring(5))) return false;
                    string name = t.Arg.Substring(5);
                    try { s.Mutes[name] = Flag(Ask("GetInputMute", "inputName", name), "inputMuted"); } catch (Refused) { }
                    return false;
                });
            now = s;
        }

        // Scenes and audio sources, for the editor to offer.
        void List()
        {
            var found = new List<string>();
            foreach (Dictionary<string, object> x in Items(Ask("GetSceneList"), "scenes")) found.Insert(0, Text(x, "sceneName"));   // OBS lists them bottom first
            scenes = found;
            found = new List<string>();
            foreach (Dictionary<string, object> x in Items(Ask("GetInputList"), "inputs"))
            {
                string name = Text(x, "inputName");
                try { Ask("GetInputMute", "inputName", name); found.Add(name); }
                catch (Refused) { }   // a picture or window, with no sound
            }
            inputs = found;
        }

        // For smart tiles: open, one of the actions that can be on, or a scene's name.
        public bool Is(string what, bool scene)
        {
            State s = now;
            if (s == null) return false;
            return scene ? s.Scene == what : what == "open" || (what == "stream" ? s.Stream : what == "record" ? s.Record : what == "buffer" ? s.Buffer : what == "cam" && s.Cam);
        }

        // Would this tap only ask for a second one?
        public bool Asks(string id, string arg) { return arg == "stream" && Connected && (confirmId != id || DateTime.UtcNow > confirmBy); }

        // Runs a tap. Returns a short note to show for a moment, or null.
        public string Tap(string id, string arg)
        {
            State s = now;
            if (s == null) return Short();
            string kind = arg.Split('|')[0], name = arg.Substring(Math.Min(arg.Length, kind.Length + 1));
            try
            {
                switch (kind)
                {
                    case "stream":
                        // A stray tap should not put anyone on air, or take them off it.
                        if (Asks(id, arg))
                        {
                            confirmId = id;
                            confirmBy = DateTime.UtcNow.AddSeconds(3);
                            return s.Stream ? "Tap again to stop" : "Tap again to go live";
                        }
                        confirmId = null;
                        Ask("ToggleStream");
                        break;
                    case "record": Ask("ToggleRecord"); break;
                    case "pause":
                        if (!s.Record) return "Not recording";
                        Ask("ToggleRecordPause");
                        break;
                    case "replay":
                        if (!s.Buffer) return "Replay buffer is off";
                        Ask("SaveReplayBuffer");
                        return "Saved";
                    case "buffer": Ask("ToggleReplayBuffer"); break;
                    case "cam": Ask("ToggleVirtualCam"); break;
                    case "scene": Ask("SetCurrentProgramScene", "sceneName", name); break;
                    case "mute": Ask("ToggleInputMute", "inputName", name); break;
                }
                Thread.Sleep(100);
                Look();
                return null;
            }
            catch (Refused e)
            {
                Log.Write("obs refused " + kind + ": " + e.Code + " " + e.Message);
                return e.Code == 600 ? "Not found in OBS" : e.Code == 604 ? "Set it up in OBS" : "OBS refused";
            }
        }

        public void Describe(string arg, out string detail, out bool lit)
        {
            State s = now;
            lit = false;
            if (s == null) { detail = Short(); return; }
            string kind = arg.Split('|')[0], name = arg.Substring(Math.Min(arg.Length, kind.Length + 1));
            switch (kind)
            {
                case "stream": lit = s.Stream; detail = lit ? "LIVE " + Clock(s.StreamMs) : "Off air"; break;
                case "record": lit = s.Record; detail = !lit ? "Off" : (s.Paused ? "Paused " : "REC ") + Clock(s.RecordMs); break;
                case "pause": lit = s.Paused; detail = lit ? "Paused" : s.Record ? "Recording" : "Not recording"; break;
                case "replay": detail = s.Buffer ? "Ready" : "Buffer is off"; break;
                case "buffer": lit = s.Buffer; detail = lit ? "On" : "Off"; break;
                case "cam": lit = s.Cam; detail = lit ? "On" : "Off"; break;
                case "scene": lit = s.Scene == name; detail = lit ? "Showing" : ""; break;
                case "mute":
                    bool muted;
                    if (!s.Mutes.TryGetValue(name, out muted)) { detail = "Not found in OBS"; break; }
                    lit = muted;
                    detail = muted ? "Muted" : "On";
                    break;
                default: detail = "Choose an action"; break;
            }
        }

        string Short() { string s = status; return s == "Not connected" || s == "Connecting..." ? "OBS not open" : s == "Connected" ? "" : s; }

        static string Clock(double ms)
        {
            TimeSpan t = TimeSpan.FromMilliseconds(ms);
            return (int)t.TotalHours + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
        }

        // Sends one request and waits for its answer.
        Dictionary<string, object> Ask(string type, string field = null, string value = null)
        {
            lock (gate)
            {
                if (socket == null) throw new IOException("not connected");
                string id = (++lastId).ToString(CultureInfo.InvariantCulture);
                var data = new Dictionary<string, object>();
                if (field != null) data[field] = value;
                Write(6, new Dictionary<string, object> { { "requestType", type }, { "requestId", id }, { "requestData", data } });
                while (true)
                {
                    Dictionary<string, object> m = Read(5000), d = Obj(m, "d");
                    if (Convert.ToInt32(m["op"]) != 7 || Text(d, "requestId") != id) continue;
                    Dictionary<string, object> result = Obj(d, "requestStatus");
                    if (!Flag(result, "result")) throw new Refused((int)Number(result, "code"), Text(result, "comment"));
                    return Obj(d, "responseData") ?? new Dictionary<string, object>();
                }
            }
        }

        void Write(int op, Dictionary<string, object> d)
        {
            byte[] b = Encoding.UTF8.GetBytes(json.Serialize(new Dictionary<string, object> { { "op", op }, { "d", d } }));
            Finish(socket.SendAsync(new ArraySegment<byte>(b), WebSocketMessageType.Text, true, CancellationToken.None), 5000);
        }

        Dictionary<string, object> Read(int timeoutMs)
        {
            var all = new MemoryStream();
            var part = new byte[8192];
            while (true)
            {
                Task<WebSocketReceiveResult> t = socket.ReceiveAsync(new ArraySegment<byte>(part), CancellationToken.None);
                Finish(t, timeoutMs);
                if (t.Result.MessageType == WebSocketMessageType.Close)
                {
                    if ((int?)t.Result.CloseStatus == 4009) throw new UnauthorizedAccessException("Wrong password");
                    throw new IOException("OBS closed the connection");
                }
                all.Write(part, 0, t.Result.Count);
                if (t.Result.EndOfMessage) return json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(all.ToArray()));
            }
        }

        void Finish(Task t, int timeoutMs)
        {
            if (t.Wait(timeoutMs)) return;
            socket.Abort();
            throw new TimeoutException("OBS did not answer");
        }

        static Dictionary<string, object> Obj(Dictionary<string, object> d, string key) { object v; return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null; }
        static string Text(Dictionary<string, object> d, string key) { object v; return d != null && d.TryGetValue(key, out v) ? v as string : null; }
        static bool Flag(Dictionary<string, object> d, string key) { object v; return d != null && d.TryGetValue(key, out v) && v is bool && (bool)v; }
        static double Number(Dictionary<string, object> d, string key) { object v; return d != null && d.TryGetValue(key, out v) && v != null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : 0; }
        static IEnumerable Items(Dictionary<string, object> d, string key) { object v; return d.TryGetValue(key, out v) && v is IEnumerable ? (IEnumerable)v : new object[0]; }
    }
}
