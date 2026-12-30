// Talks to the running Discord desktop client over its local RPC pipe.
// Reference: https://docs.discord.com/developers/topics/rpc
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace HoboDeck
{
    class Participant
    {
        public string Id;
        public string Name;
        public int Volume = 100;
        public bool Muted;
        public bool Speaking;
        public DateTime SetAt;   // when the deck last changed this person
    }

    // Discord's own microphone settings.
    class VoiceSetup
    {
        public string InputId;
        public List<AudioOutputs.Device> Inputs = new List<AudioOutputs.Device>();
        public bool Noise, Echo, PushToTalk;
    }

    // What the Discord call tile can do. stream shows the game being played, or without one asks in Discord what to show; game never asks.
    static class DiscordCall
    {
        public static readonly string[] Args = { "stream", "game", "camera", "deafen", "leave" };
        public static readonly string[] Names = { "Start / stop streaming (the game, or choose)", "Only stream the game being played", "Camera on / off", "Deafen (hear nobody)", "Leave the call" };
        public static readonly string[] Labels = { "Stream", "Stream game", "Camera", "Deafen", "Leave call" };
        public static int Which(string arg) { return Math.Max(0, Array.IndexOf(Args, arg)); }
        public static string Same(string arg) { return arg == "deafen" || arg == "leave" || arg == "camera" ? arg : "stream"; }
        // Does Discord have to allow it, apart from the rest?
        public static bool Extra(string arg) { return arg != "deafen" && arg != "leave"; }
    }

    class Discord
    {
        const string RedirectUri = "http://localhost";
        static readonly string[] Scopes = { "rpc", "rpc.voice.read", "rpc.voice.write" };
        static readonly string[] ChannelEvents = {
            "VOICE_STATE_CREATE", "VOICE_STATE_UPDATE", "VOICE_STATE_DELETE", "SPEAKING_START", "SPEAKING_STOP"
        };

        public event Action Changed = delegate { };
        public event Action<string, bool> SpeakingChanged = delegate { };
        public event Action<DiscordNote> Notified = delegate { };
        public Func<bool> WantsNotes = () => false;   // is there an alert for messages?

        readonly Config config;
        readonly object gate = new object();
        readonly object writeGate = new object();
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly List<Participant> people = new List<Participant>();
        // While whispering: each quietened person's volume to put back. Never saved to the config.
        readonly Dictionary<string, int> whisper = new Dictionary<string, int>();
        bool whispering;

        NamedPipeClientStream pipe;
        string selfId, channelId, channelName;
        string status = "Starting";
        const string NoteScope = "rpc.notifications.read";
        // Where messages come from. Discord says only the channel's id, so its name and its server's are asked for once each.
        class Room { public string Name = "", Server = "", ServerId; public bool Known, Direct; }
        readonly Dictionary<string, Room> rooms = new Dictionary<string, Room>();
        readonly Dictionary<string, string> servers = new Dictionary<string, string>();
        readonly List<DiscordNote> waiting = new List<DiscordNote>();   // for those names; rooms, servers and this are used under gate
        volatile bool notesOn, notesRefused, askedNotes;
        volatile string openedChannel;
        readonly AutoResetEvent opened = new AutoResetEvent(false);
        bool askUser;            // show Discord's permission prompt on the next connection
        bool triedRefresh;
        bool? selfMute;          // null until Discord has said
        bool selfDeaf;
        // TOGGLE_SCREENSHARE and TOGGLE_VIDEO are not in Discord's own documents, but in docs.discord.food's.
        static readonly string[] CallScopes = { "rpc.screenshare.read", "rpc.screenshare.write", "rpc.video.read", "rpc.video.write" };
        public Func<bool> WantsCall = () => false;   // is there a tile for streaming or the camera?
        volatile bool canStream, canFilm, askedCall, plain;   // plain: ask only for the usual, as Discord turned the rest down
        bool? streaming, filming;                    // null until Discord has said
        readonly object asking = new object();
        readonly AutoResetEvent answered = new AutoResetEvent(false);
        volatile string awaited;
        volatile bool agreed;
        VoiceSetup voice;        // replaced, never changed; null until Discord has said

        public Discord(Config config) { this.config = config; }

        public string Status { get { lock (gate) return status; } }
        public string ChannelName { get { lock (gate) return channelName; } }
        public bool Whispering { get { lock (gate) return whispering; } }

        // Your own microphone in Discord: true while muted (or deafened), null while not connected.
        public bool? SelfMuted { get { lock (gate) return selfMute == null ? (bool?)null : selfMute.Value || selfDeaf; } }

        public bool? SelfDeafened { get { lock (gate) return selfMute == null ? (bool?)null : selfDeaf; } }
        public bool? Streaming { get { lock (gate) return streaming; } }
        public bool? Filming { get { lock (gate) return filming; } }
        public bool Allowed(string what) { return !DiscordCall.Extra(what) || (what == "camera" ? canFilm : canStream); }

        public bool ToggleDeafen()
        {
            bool on;
            lock (gate)
            {
                if (selfMute == null) return false;
                selfDeaf = on = !selfDeaf;
            }
            try { Send("SET_VOICE_SETTINGS", new Dictionary<string, object> { { "deaf", on } }); }
            catch (Exception e) { Log.Write("discord deafen failed: " + e.Message); return false; }
            Changed();
            return true;
        }

        // pid: the program to show, or 0 to be asked in Discord.
        public bool ToggleStream(int pid) { return Ask("TOGGLE_SCREENSHARE", pid == 0 ? new Dictionary<string, object>() : new Dictionary<string, object> { { "pid", pid } }); }
        public bool ToggleCamera() { return Ask("TOGGLE_VIDEO", new Dictionary<string, object>()); }
        public bool LeaveCall() { return Ask("SELECT_VOICE_CHANNEL", new Dictionary<string, object> { { "channel_id", null } }); }

        // False if Discord turns it down. It may not answer until something has been chosen there, so silence is not a no.
        bool Ask(string cmd, Dictionary<string, object> args)
        {
            lock (asking)
            {
                answered.Reset();
                agreed = true;
                awaited = cmd;
                try { Send(cmd, args); }
                catch (Exception e) { awaited = null; Log.Write("discord " + cmd + " failed: " + e.Message); return false; }
                answered.WaitOne(1500);
                awaited = null;
                return agreed;
            }
        }

        // Like the microphone button in Discord: unmuting also undeafens.
        public bool ToggleSelfMute()
        {
            var args = new Dictionary<string, object>();
            lock (gate)
            {
                if (selfMute == null) return false;
                bool on = !(selfMute.Value || selfDeaf);
                args["mute"] = on;
                if (selfDeaf) args["deaf"] = false;
                selfMute = on;
                selfDeaf = false;
            }
            try { Send("SET_VOICE_SETTINGS", args); }
            catch (Exception e) { Log.Write("discord mute failed: " + e.Message); return false; }
            Changed();
            return true;
        }

        // Whether messages can be told of: Discord has to allow it once, apart from the rest.
        public string NotesStatus { get { return notesOn ? "Allowed" : notesRefused ? "Discord said no" : "Needs allowing"; } }
        public bool NotesOn { get { return notesOn; } }

        // Shows a chat in Discord. True once Discord says that is the one it is showing.
        public bool OpenChannel(string id)
        {
            openedChannel = null;
            opened.Reset();
            try { Send("SELECT_TEXT_CHANNEL", new Dictionary<string, object> { { "channel_id", id } }); }
            catch (Exception e) { Log.Write("discord chat failed: " + e.Message); return false; }
            return opened.WaitOne(4000) && openedChannel == id;
        }

        public VoiceSetup Voice { get { lock (gate) return voice; } }

        // Changes Discord's microphone (null leaves it) and the clean-up it does to it.
        public bool SetInput(string id, bool noise, bool echo)
        {
            var args = new Dictionary<string, object> { { "noise_suppression", noise }, { "echo_cancellation", echo } };
            if (id != null) args["input"] = new Dictionary<string, object> { { "device_id", id } };
            try { Send("SET_VOICE_SETTINGS", args); return true; }
            catch (Exception e) { Log.Write("discord microphone failed: " + e.Message); return false; }
        }

        // Call inside the lock. An update may hold only some of the settings.
        bool ReadVoice(Dictionary<string, object> data)
        {
            VoiceSetup old = voice ?? new VoiceSetup();
            var v = new VoiceSetup { InputId = old.InputId, Inputs = old.Inputs, Noise = old.Noise, Echo = old.Echo, PushToTalk = old.PushToTalk };
            Dictionary<string, object> input = Obj(data, "input"), mode = Obj(data, "mode");
            if (input != null)
            {
                v.InputId = Str(input, "device_id") ?? v.InputId;
                object list;
                if (input.TryGetValue("available_devices", out list) && list is System.Collections.IEnumerable)
                {
                    v.Inputs = new List<AudioOutputs.Device>();
                    foreach (object o in (System.Collections.IEnumerable)list)
                    {
                        var d = o as Dictionary<string, object>;
                        if (Str(d, "id") != null) v.Inputs.Add(new AudioOutputs.Device { Id = Str(d, "id"), Name = Str(d, "name") ?? "" });
                    }
                }
            }
            if (mode != null && Str(mode, "type") != null) v.PushToTalk = Str(mode, "type") == "PUSH_TO_TALK";
            object b;
            if (data.TryGetValue("noise_suppression", out b) && b is bool) v.Noise = (bool)b;
            if (data.TryGetValue("echo_cancellation", out b) && b is bool) v.Echo = (bool)b;
            if (v.InputId == null) return false;
            bool changed = voice == null || v.InputId != old.InputId || v.Noise != old.Noise || v.Echo != old.Echo || v.PushToTalk != old.PushToTalk || v.Inputs.Count != old.Inputs.Count;
            voice = v;
            return changed;
        }

        void VoiceSettings(Dictionary<string, object> data)
        {
            bool changed = false;
            lock (gate)
            {
                object v;
                if (data != null && data.TryGetValue("mute", out v) && v is bool) { changed |= selfMute != (bool)v; selfMute = (bool)v; }
                if (data != null && data.TryGetValue("deaf", out v) && v is bool) { changed |= selfDeaf != (bool)v; selfDeaf = (bool)v; }
                if (data != null) changed |= ReadVoice(data);
            }
            if (changed) Changed();
        }

        // Turns everyone in the call down to the whisper volume, or puts them back.
        public void ToggleWhisper()
        {
            var changes = new Dictionary<string, int>();
            lock (gate)
            {
                if (!whispering)
                {
                    if (people.Count == 0) return;
                    whispering = true;
                    foreach (Participant p in people) Quieten(p, p.Volume, changes);
                }
                else changes = EndWhisper();
            }
            Log.Write("whisper " + (Whispering ? "on" : "off") + ", " + changes.Count + " changed");
            SetVolumes(changes);
            Changed();
        }

        // Call inside the lock. Remembers the volume to go back to and turns the person down.
        void Quieten(Participant p, int restoreTo, Dictionary<string, int> changes)
        {
            whisper[p.Id] = restoreTo;
            int quiet = Math.Min(restoreTo, Math.Max(0, Math.Min(200, config.WhisperVolume)));
            if (p.Volume != quiet) changes[p.Id] = quiet;
            p.Volume = quiet;
            p.SetAt = DateTime.UtcNow;
        }

        // Call inside the lock: the volumes to put back, for everyone whispered, here or not.
        Dictionary<string, int> EndWhisper()
        {
            var back = new Dictionary<string, int>(whisper);
            foreach (Participant p in people)
            {
                int v;
                if (!whisper.TryGetValue(p.Id, out v)) continue;
                if (p.Volume == v) back.Remove(p.Id);
                p.Volume = v;
                p.SetAt = DateTime.UtcNow;
            }
            whisper.Clear();
            whispering = false;
            return back;
        }

        void SetVolumes(Dictionary<string, int> volumes)
        {
            foreach (var kv in volumes)
            {
                try { Send("SET_USER_VOICE_SETTINGS", new Dictionary<string, object> { { "user_id", kv.Key }, { "volume", kv.Value } }); }
                catch (Exception e) { Log.Write("discord set failed: " + e.Message); }
            }
        }

        public List<Participant> People()
        {
            lock (gate) return people.ConvertAll(p => new Participant {
                Id = p.Id, Name = p.Name, Volume = p.Volume, Muted = p.Muted, Speaking = p.Speaking
            });
        }

        public void Start()
        {
            new Thread(Run) { IsBackground = true, Name = "discord" }.Start();
        }

        // Called after the setup dialog: drop the connection and authorise afresh.
        public void Reauthorise()
        {
            askUser = true;
            plain = false;
            NamedPipeClientStream p = pipe;
            if (p != null) p.Dispose();
            wake.Set();
        }

        void Run()
        {
            while (true)
            {
                if (string.IsNullOrEmpty(config.ClientId))
                {
                    SetStatus("Set up Discord in the tray app");
                    wake.WaitOne();
                    continue;
                }
                if (config.AccessToken == null && !askUser)
                {
                    SetStatus("Connect Discord in the tray app");
                    wake.WaitOne();
                    continue;
                }
                try { Session(); }
                catch (Exception e)
                {
                    Log.Write("discord: " + e.Message);
                    if (!(e is SetupException)) SetStatus("Waiting for Discord");
                    else
                    {
                        askUser = false;
                        SetStatus(e.Message);
                        wake.WaitOne();
                    }
                }
                finally
                {
                    if (pipe != null) pipe.Dispose();
                    pipe = null;
                    notesOn = canStream = canFilm = false;
                    // Discord itself puts every volume back when the app disconnects.
                    lock (gate) { people.Clear(); channelId = channelName = null; whisper.Clear(); whispering = false; selfMute = null; selfDeaf = false; streaming = filming = null; voice = null; }
                    Changed();
                }
                wake.WaitOne(3000);
            }
        }

        void Session()
        {
            pipe = Open();
            triedRefresh = false;
            Write(0, new Dictionary<string, object> { { "v", 1 }, { "client_id", config.ClientId } });
            while (true)
            {
                int op;
                string body = ReadFrame(out op);
                if (op == 3) { WriteRaw(4, body); continue; }
                var msg = json.Deserialize<Dictionary<string, object>>(body);
                if (op == 2)
                {
                    string why = Str(msg, "message");
                    throw Str(msg, "code") == "4000" ? new SetupException("Discord rejected the client ID") : (Exception)new IOException("closed: " + why);
                }
                if (op == 1) Handle(msg);
            }
        }

        // Who a message mentions: "you", "everyone", "a role" or nobody. Discord does not say which roles are yours.
        string Mentioned(Dictionary<string, object> message)
        {
            object v;
            if (message == null) return "";
            if (message.TryGetValue("mentions", out v) && v is System.Collections.IEnumerable)
                foreach (object who in (System.Collections.IEnumerable)v)
                {
                    var user = who as Dictionary<string, object>;
                    if (selfId != null && (user != null ? Str(user, "id") : who as string) == selfId) return "you";
                }
            if (message.TryGetValue("mention_everyone", out v) && true.Equals(v)) return "everyone";
            var roles = message.TryGetValue("mention_roles", out v) ? v as System.Collections.ICollection : null;
            return roles != null && roles.Count > 0 ? "a role" : "";
        }

        // Passes on the messages whose channel is known by now, or all of them.
        void TellWaiting(bool all)
        {
            var ready = new List<DiscordNote>();
            lock (gate)
                foreach (DiscordNote n in waiting.ToArray())
                {
                    Room r;
                    if (!rooms.TryGetValue(n.Channel ?? "", out r)) r = null;
                    if (!all && (r == null || !r.Known)) continue;
                    n.Place(r == null ? null : r.Name, r == null ? null : r.Server, r == null ? (bool?)null : r.Direct);
                    waiting.Remove(n);
                    ready.Add(n);
                }
            foreach (DiscordNote n in ready) Notified(n);
        }

        static NamedPipeClientStream Open()
        {
            for (int i = 0; i < 10; i++)
            {
                // Asynchronous is required: a synchronous pipe cannot be written while a read is pending.
                var p = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut, PipeOptions.Asynchronous);
                try { p.Connect(200); return p; }
                catch (TimeoutException) { p.Dispose(); }
                catch (IOException) { p.Dispose(); }
            }
            throw new IOException("Discord is not running");
        }

        void Handle(Dictionary<string, object> msg)
        {
            string cmd = Str(msg, "cmd"), evt = Str(msg, "evt");
            var data = Obj(msg, "data");

            if (evt == "ERROR") { if (cmd != null && cmd == awaited) { agreed = false; answered.Set(); } if (cmd == "SUBSCRIBE" || cmd == "UNSUBSCRIBE") Log.Write("discord refused " + (Str(msg, "nonce") ?? "").Split(' ')[0]); HandleError(cmd, data); return; }
            if (cmd != null && cmd == awaited) answered.Set();
            if (cmd == "DISPATCH") { HandleEvent(evt, data); return; }

            switch (cmd)
            {
                case "AUTHORIZE":
                    Exchange(new NameValueCollection {
                        { "grant_type", "authorization_code" }, { "code", Str(data, "code") }, { "redirect_uri", RedirectUri }
                    });
                    askUser = false;
                    Authenticate();
                    break;
                case "AUTHENTICATE":
                    selfId = Str(Obj(data, "user"), "id");
                    lock (gate) { rooms.Clear(); servers.Clear(); }
                    SetStatus("Not in a voice channel");
                    object allowed;
                    var have = new List<string>();
                    if (data.TryGetValue("scopes", out allowed) && allowed is System.Collections.IEnumerable)
                        foreach (object s in (System.Collections.IEnumerable)allowed) have.Add(s as string);
                    notesOn = have.Contains(NoteScope);
                    canStream = have.Contains("rpc.screenshare.write");
                    canFilm = have.Contains("rpc.video.write");
                    if (have.Contains("rpc.screenshare.read")) Subscribe("SCREENSHARE_STATE_UPDATE", null, true);
                    if (have.Contains("rpc.video.read")) Subscribe("VIDEO_STATE_UPDATE", null, true);
                    if (notesOn) { notesRefused = false; Subscribe("NOTIFICATION_CREATE", null, true); }
                    Subscribe("VOICE_CHANNEL_SELECT", null, true);
                    Send("GET_SELECTED_VOICE_CHANNEL", new Dictionary<string, object>());
                    Subscribe("VOICE_SETTINGS_UPDATE", null, true);
                    Send("GET_VOICE_SETTINGS", new Dictionary<string, object>());
                    break;
                case "GET_VOICE_SETTINGS":
                case "SET_VOICE_SETTINGS":
                    VoiceSettings(data);
                    break;
                case "GET_SELECTED_VOICE_CHANNEL":
                    EnterChannel(data);
                    break;
                case "GET_CHANNEL":
                    Room room = new Room { Name = Str(data, "name") ?? "", ServerId = Str(data, "guild_id") };
                    room.Direct = string.IsNullOrEmpty(room.ServerId);
                    lock (gate)
                    {
                        room.Known = room.Direct || servers.TryGetValue(room.ServerId, out room.Server);
                        rooms[Str(data, "id") ?? ""] = room;
                    }
                    if (room.Known) TellWaiting(false);
                    else Send("GET_GUILD", new Dictionary<string, object> { { "guild_id", room.ServerId } });
                    break;
                case "GET_GUILD":
                    string server = Str(data, "id") ?? "";
                    lock (gate)
                    {
                        servers[server] = Str(data, "name") ?? "";
                        foreach (Room r in rooms.Values) if (r.ServerId == server) { r.Server = servers[server]; r.Known = true; }
                    }
                    TellWaiting(false);
                    break;
                case "SELECT_TEXT_CHANNEL":
                    openedChannel = Str(data, "id");
                    opened.Set();
                    break;
                case "SET_USER_VOICE_SETTINGS":
                    Log.Write("discord set " + Str(data, "user_id") + " volume=" + Str(data, "volume") + " mute=" + Str(data, "mute"));
                    break;
            }
        }

        void HandleError(string cmd, Dictionary<string, object> data)
        {
            string why = Str(data, "message");
            Log.Write("discord " + cmd + " error " + Str(data, "code") + ": " + why);
            if (cmd == "SELECT_TEXT_CHANNEL") { opened.Set(); return; }
            if (cmd == "GET_CHANNEL" || cmd == "GET_GUILD") { TellWaiting(true); return; }
            if (cmd == "AUTHORIZE" && (askedNotes || askedCall) && config.AccessToken != null)
            {
                // Carry on with what was allowed before.
                notesRefused |= askedNotes;
                askUser = false;
                throw new IOException("the extra permission was not given");
            }
            if (cmd == "AUTHORIZE" && (askedNotes || askedCall))
            {
                // Nothing was allowed before, so call volumes should not be lost for the sake of the rest.
                plain = true;
                Authorise();
                return;
            }
            if (cmd == "AUTHENTICATE")
            {
                if (!triedRefresh && config.RefreshToken != null)
                {
                    triedRefresh = true;
                    Exchange(new NameValueCollection { { "grant_type", "refresh_token" }, { "refresh_token", config.RefreshToken } });
                    Authenticate();
                    return;
                }
                config.SetTokens(null, null);
                throw new SetupException("Reconnect Discord in the tray app");
            }
            if (cmd == "SET_VOICE_SETTINGS") Send("GET_VOICE_SETTINGS", new Dictionary<string, object>());   // show what it really is
            if (cmd == "AUTHORIZE") throw new SetupException("Discord permission was not given");
        }

        void HandleEvent(string evt, Dictionary<string, object> data)
        {
            switch (evt)
            {
                case "READY":
                    if (askUser || config.AccessToken == null) Authorise();
                    else Authenticate();
                    break;
                case "NOTIFICATION_CREATE":
                    var note = new DiscordNote { Channel = Str(data, "channel_id"), Title = Str(data, "title") ?? "", Body = Str(data, "body") ?? "", Mention = Mentioned(Obj(data, "message")) };
                    bool ask;
                    lock (gate) { waiting.Add(note); ask = !rooms.ContainsKey(note.Channel ?? ""); }
                    if (ask && note.Channel != null) Send("GET_CHANNEL", new Dictionary<string, object> { { "channel_id", note.Channel } });
                    TellWaiting(false);
                    // Not knowing where it is from should not hold it up for long.
                    ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(2000); lock (gate) if (!waiting.Contains(note)) return; TellWaiting(true); });
                    break;
                case "VOICE_CHANNEL_SELECT":
                    Send("GET_SELECTED_VOICE_CHANNEL", new Dictionary<string, object>());
                    break;
                case "VOICE_SETTINGS_UPDATE":
                    VoiceSettings(data);
                    break;
                case "SCREENSHARE_STATE_UPDATE":
                case "VIDEO_STATE_UPDATE":
                    object active;
                    if (data == null || !data.TryGetValue("active", out active) || !(active is bool)) break;
                    lock (gate) if (evt == "VIDEO_STATE_UPDATE") filming = (bool)active; else streaming = (bool)active;
                    Changed();
                    break;
                case "VOICE_STATE_CREATE":
                case "VOICE_STATE_UPDATE":
                    if (Merge(data)) Changed();
                    break;
                case "VOICE_STATE_DELETE":
                    string gone = Str(Obj(data, "user"), "id");
                    int was = -1;
                    lock (gate)
                    {
                        people.RemoveAll(p => p.Id == gone);
                        // Discord keeps a volume for later calls, so do not leave them whispered.
                        if (gone != null && whisper.TryGetValue(gone, out was)) whisper.Remove(gone);
                        else was = -1;
                    }
                    if (was >= 0) SetVolumes(new Dictionary<string, int> { { gone, was } });
                    Changed();
                    break;
                case "SPEAKING_START":
                case "SPEAKING_STOP":
                    string id = Str(data, "user_id");
                    bool on = evt == "SPEAKING_START";
                    lock (gate)
                    {
                        Participant p = people.Find(x => x.Id == id);
                        if (p == null) return;
                        p.Speaking = on;
                    }
                    SpeakingChanged(id, on);
                    break;
            }
        }

        void Authorise()
        {
            SetStatus("Approve the request in Discord");
            askedNotes = !plain && WantsNotes();
            askedCall = !plain && WantsCall();
            var scopes = new List<string>(Scopes);
            if (askedNotes) scopes.Add(NoteScope);
            if (askedCall) scopes.AddRange(CallScopes);
            Send("AUTHORIZE", new Dictionary<string, object> { { "client_id", config.ClientId }, { "scopes", scopes.ToArray() } });
        }

        void Authenticate()
        {
            Send("AUTHENTICATE", new Dictionary<string, object> { { "access_token", config.AccessToken } });
        }

        // Trades an authorisation code or refresh token for new tokens.
        void Exchange(NameValueCollection form)
        {
            form["client_id"] = config.ClientId;
            form["client_secret"] = config.ClientSecret;
            try
            {
                using (var web = new WebClient())
                {
                    string body = Encoding.UTF8.GetString(web.UploadValues("https://discord.com/api/oauth2/token", form));
                    var r = json.Deserialize<Dictionary<string, object>>(body);
                    config.SetTokens(Str(r, "access_token"), Str(r, "refresh_token"));
                }
            }
            catch (WebException e)
            {
                var response = e.Response as HttpWebResponse;
                if (response == null || (int)response.StatusCode >= 500 || (int)response.StatusCode == 429) throw;
                using (var reader = new StreamReader(response.GetResponseStream()))
                    Log.Write("token exchange " + (int)response.StatusCode + ": " + reader.ReadToEnd());
                if (form["grant_type"] == "refresh_token") config.SetTokens(null, null);
                throw new SetupException("Discord sign-in failed: check setup");
            }
        }

        void EnterChannel(Dictionary<string, object> channel)
        {
            string id = Str(channel, "id"), old;
            Dictionary<string, int> back = null;
            lock (gate)
            {
                if (whispering) back = EndWhisper();
                old = channelId;
                channelId = id;
                string name = Str(channel, "name");
                channelName = id == null ? null : string.IsNullOrEmpty(name) ? "Private call" : name;
                people.Clear();
                if (id == null) streaming = filming = null;   // both end with the call
            }
            if (back != null) SetVolumes(back);
            if (old != id)
            {
                if (old != null) foreach (string e in ChannelEvents) Subscribe(e, old, false);
                if (id != null) foreach (string e in ChannelEvents) Subscribe(e, id, true);
            }
            if (id != null && channel.ContainsKey("voice_states"))
                foreach (object state in (System.Collections.IEnumerable)channel["voice_states"])
                    Merge((Dictionary<string, object>)state);
            Changed();
        }

        // Adds or updates one person; returns true if anything the deck shows changed.
        bool Merge(Dictionary<string, object> state)
        {
            var user = Obj(state, "user");
            string id = Str(user, "id");
            if (id == null || id == selfId) return false;
            string name = Text.Ascii(Str(state, "nick"));
            if (name == "") name = Text.Ascii(Str(user, "global_name"));
            if (name == "") name = Text.Ascii(Str(user, "username"));
            if (name == "") name = "User " + id.Substring(Math.Max(0, id.Length - 4));
            int volume = state.ContainsKey("volume") ? (int)Math.Round(Convert.ToDouble(state["volume"])) : 100;
            bool muted = state.ContainsKey("mute") && Convert.ToBoolean(state["mute"]);

            bool changed, added = false;
            int saved = -1;
            lock (gate)
            {
                Participant p = people.Find(x => x.Id == id);
                if (p == null)
                {
                    added = changed = true;
                    p = new Participant { Id = id };
                    people.Add(p);
                    saved = config.SavedVolume(id);
                }
                else changed = p.Name != name;
                p.Name = name;
                // Ignore echoes of older values while the deck is being tapped.
                if (added || (DateTime.UtcNow - p.SetAt).TotalSeconds > 1.5)
                {
                    changed |= p.Volume != volume || p.Muted != muted;
                    // Changed in Discord itself: follow it, so it is not undone next time.
                    if (!added && p.Volume != volume && !whisper.ContainsKey(id)) config.UpdateIfSaved(id, volume);
                    p.Volume = volume;
                    p.Muted = muted;
                }
                if (added && whispering)
                {
                    // Joined while whispering: quiet them too, and put them back with the rest.
                    var quiet = new Dictionary<string, int>();
                    Quieten(p, saved >= 0 ? saved : volume, quiet);
                    p.Muted = muted;
                    saved = quiet.ContainsKey(id) ? quiet[id] : -1;
                }
                else if (saved >= 0 && saved != volume)
                {
                    p.Volume = saved;
                    p.SetAt = DateTime.UtcNow;
                }
                else saved = -1;
                if (added) people.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            }
            // Discord reverts RPC volumes when the app disconnects, so put the saved one back.
            if (saved >= 0)
                Send("SET_USER_VOICE_SETTINGS", new Dictionary<string, object> { { "user_id", id }, { "volume", saved } });
            return changed;
        }

        public void Apply(string id, char action)
        {
            int volume;
            bool muted;
            lock (gate)
            {
                Participant p = people.Find(x => x.Id == id);
                if (p == null) return;
                whisper.Remove(id);   // changed by hand: keep what they choose now
                p.Volume = volume = Program.Step(p.Volume, action, 200);
                p.Muted = muted = action == 'm' ? !p.Muted : false;
                p.SetAt = DateTime.UtcNow;
            }
            if (action != 'm') config.SaveVolume(id, volume);
            try
            {
                Send("SET_USER_VOICE_SETTINGS", new Dictionary<string, object> {
                    { "user_id", id }, { "volume", volume }, { "mute", muted }
                });
            }
            catch (Exception e) { Log.Write("discord set failed: " + e.Message); }
            Changed();
        }

        void Subscribe(string evt, string channel, bool on)
        {
            var args = new Dictionary<string, object>();
            if (channel != null) args["channel_id"] = channel;
            Write(1, new Dictionary<string, object> {
                { "cmd", on ? "SUBSCRIBE" : "UNSUBSCRIBE" }, { "evt", evt }, { "args", args }, { "nonce", evt + " " + Guid.NewGuid() }   // it comes back with an error, which does not say what for
            });
        }

        void Send(string cmd, Dictionary<string, object> args)
        {
            Write(1, new Dictionary<string, object> { { "cmd", cmd }, { "args", args }, { "nonce", Guid.NewGuid().ToString() } });
        }

        void Write(int op, object payload) { WriteRaw(op, json.Serialize(payload)); }

        void WriteRaw(int op, string text)
        {
            NamedPipeClientStream p = pipe;
            if (p == null) throw new IOException("not connected");
            byte[] body = Encoding.UTF8.GetBytes(text), frame = new byte[body.Length + 8];
            BitConverter.GetBytes(op).CopyTo(frame, 0);
            BitConverter.GetBytes(body.Length).CopyTo(frame, 4);
            body.CopyTo(frame, 8);
            lock (writeGate) p.WriteAsync(frame, 0, frame.Length).GetAwaiter().GetResult();
        }

        string ReadFrame(out int op)
        {
            byte[] head = ReadExactly(8);
            op = BitConverter.ToInt32(head, 0);
            return Encoding.UTF8.GetString(ReadExactly(BitConverter.ToInt32(head, 4)));
        }

        byte[] ReadExactly(int count)
        {
            var buf = new byte[count];
            for (int got = 0; got < count;)
            {
                int n = pipe.ReadAsync(buf, got, count - got).GetAwaiter().GetResult();
                if (n == 0) throw new IOException("Discord closed the connection");
                got += n;
            }
            return buf;
        }

        void SetStatus(string s)
        {
            lock (gate) status = s;
            Changed();
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : null;
        }

        static Dictionary<string, object> Obj(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
        }
    }

    // Something only the user can fix, so retrying on a timer would be pointless.
    class SetupException : Exception { public SetupException(string m) : base(m) { } }
}
