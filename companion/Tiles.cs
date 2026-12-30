// Custom tile pages: what each tile is, the PC readings they show and the actions they run.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace HoboDeck
{
    class TileDef
    {
        public string Kind = "";    // one of TileKinds.All; empty = nothing in this square
        public string Label = "";   // empty = the kind's own name
        public string Arg = "";     // shortcut, media action or what to open
        public int Colour = 0;      // 0-5, the deck's palette
        public string Icon = "";    // see Icons: empty for none, auto for the usual one for what the tile does
        public TileDef Hold;        // what holding it down does (only Kind and Arg count), or null
        public TileDef Double;      // the same for tapping it twice quickly

        public bool Auto;           // a smart tile that also acts by itself, whenever its If changes
        public bool Flip;           // a smart tile's part, acting by itself: Then turns things off rather than on, and Otherwise on

        public List<TileDef> Sub;   // a submenu's buttons, always five; how many are used depends on its size. Or a smart tile's Then and Otherwise

        public TileDef Copy()
        {
            return new TileDef { Kind = Kind, Label = Label, Arg = Arg, Colour = Colour, Icon = Icon, Auto = Auto, Flip = Flip, Hold = Hold == null ? null : Hold.Copy(), Double = Double == null ? null : Double.Copy(),
                                 Sub = Sub == null ? null : Sub.ConvertAll(t => t == null ? new TileDef() : t.Copy()) };
        }

        // Looks at what holding and double tapping do, and inside submenus, too.
        public bool Has(Predicate<TileDef> test)
        {
            return test(this) || (Hold != null && Hold.Has(test)) || (Double != null && Double.Has(test)) || ((Kind == "submenu" || Kind == "smart") && Sub != null && Sub.Exists(t => t != null && t.Has(test)));
        }

        // What holding or double tapping does, or null if that is nothing it can do.
        TileDef Second(TileDef t)
        {
            if (t == null || !TileKinds.CanHold(Kind)) return null;
            t.Hold = t.Double = null;
            t.Normalise();
            return t.Kind == "" || Array.IndexOf(TileKinds.HoldKinds, t.Kind) < 0 ? null : t;
        }

        public void Normalise()
        {
            // A page from a newer HoboDeck, or edited by hand, may have anything in it.
            if (Array.IndexOf(TileKinds.All, Kind ?? "") < 0) Kind = "";
            Kind = Kind ?? ""; Label = Label ?? ""; Arg = Arg ?? ""; Icon = Icon ?? "";
            if (Colour < 0 || Colour > 5) Colour = 0;
            if (Icon.Length > 20000) Icon = "";
            if (Kind != "smart") Auto = false;
            Hold = Second(Hold);
            Double = Second(Double);
            if (Kind == "smart")
            {
                if (Sub == null) Sub = new List<TileDef>();
                for (int i = 0; i < Sub.Count; i++)
                {
                    TileDef t = Sub[i] ?? new TileDef();
                    t.Hold = t.Double = null;
                    t.Normalise();
                    Sub[i] = Array.IndexOf(TileKinds.HoldKinds, t.Kind) < 0 ? new TileDef() : t;
                }
                while (Sub.Count < 2) Sub.Add(new TileDef());
                if (Sub.Count > 2) Sub.RemoveRange(2, Sub.Count - 2);
                return;
            }
            if (Kind != "submenu") return;
            if (Sub == null) Sub = new List<TileDef>();
            for (int i = 0; i < Sub.Count; i++) if (Sub[i] == null || TileKinds.IsMenu(Sub[i].Kind)) Sub[i] = new TileDef();
            foreach (TileDef t in Sub) t.Normalise();
            while (Sub.Count < 5) Sub.Add(new TileDef());
        }
    }

    // A submenu's setting is its shape, then "|close" if it closes once a button is pressed.
    static class Submenu
    {
        public static readonly string[] Shapes = { "line", "2x2", "page" };
        public static readonly string[] ShapeNames = { "Line of 3 (2 buttons)", "2 x 2 block (3 buttons)", "Whole page (5 buttons)" };

        public static string Shape(string arg) { return (arg ?? "").Split('|')[0]; }
        public static bool Closes(string arg) { return (arg ?? "").EndsWith("|close"); }

        // The squares its buttons take while open, in reading order. The one that opened it keeps its place.
        public static List<int> Slots(int opener, string arg, bool portrait)
        {
            int cols = portrait ? 2 : 3, row = opener / cols, col = opener % cols;
            string shape = Shape(arg);
            var slots = new List<int>();
            for (int s = 0; s < 6; s++)
            {
                if (s == opener) continue;
                int r = s / cols, c = s % cols;
                // The long way across the screen, three squares, is a row in landscape and a column in portrait.
                int along = portrait ? r : c, mine = portrait ? row : col;
                bool sameLine = portrait ? c == col : r == row;
                int first = Math.Min(mine, 1);
                if (shape == "line" ? sameLine : shape != "2x2" || along == first || along == first + 1) slots.Add(s);
            }
            return slots;
        }
    }

    class TilePage
    {
        public string Name = "Tiles";
        public List<TileDef> Tiles = new List<TileDef>();
        public bool First;          // the deck starts on this page
        public string Profile = ""; // which deck's it is: see DeckProfile
        public string Games = "";   // exe names, comma separated: the deck shows this page while one is in front or being played
        public bool OnlyOpen;       // and turning the page skips this one while none of them is open
        public bool Discord;        // the deck's Discord page: the call fills it, but for the last square, which can be any tile
        public bool Hidden;         // only for that one, as it cannot be deleted
        public string Without = ""; // what that one leaves out, of Extras, commas between
        public string Live = "";    // what fills this page's empty squares, or nothing: see Live.cs

        public const int Own = 5;   // the square of the Discord page that is the user's
        public static readonly string[] Extras = { "mic", "whisper", "game", "music" };
        public bool Shows(string extra) { return Array.IndexOf((Without ?? "").Split(','), extra) < 0; }
        public void Show(string extra, bool on) { Without = string.Join(",", Array.FindAll(Extras, e => e == extra ? !on : !Shows(e))); }

        public static TilePage ForDiscord()
        {
            var p = new TilePage { Discord = true };
            p.Normalise();
            return p;
        }

        public bool Plays(string exe)
        {
            if (string.IsNullOrEmpty(exe) || string.IsNullOrWhiteSpace(Games)) return false;
            foreach (string g in Games.Split(','))
                if (string.Equals(g.Trim(), exe, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public TilePage Copy()
        {
            var p = new TilePage { Name = Name, Games = Games ?? "", OnlyOpen = OnlyOpen, First = First, Profile = Profile, Discord = Discord, Hidden = Hidden, Without = Without ?? "", Live = Live ?? "" };
            foreach (TileDef t in Tiles) p.Tiles.Add(t == null ? new TileDef() : t.Copy());
            return p;
        }

        public bool Has(Predicate<TileDef> test) { return Tiles.Exists(t => t.Has(test)); }

        // Always six squares, in landscape reading order.
        public void Normalise()
        {
            if (Tiles == null) Tiles = new List<TileDef>();
            for (int i = 0; i < Tiles.Count; i++) if (Tiles[i] == null) Tiles[i] = new TileDef();
            while (Tiles.Count < 6) Tiles.Add(new TileDef());
            if (Tiles.Count > 6) Tiles.RemoveRange(6, Tiles.Count - 6);
            if (Discord)
            {
                Name = "Discord";
                OnlyOpen = false;
                Live = "";
                for (int i = 0; i < 6; i++) if (i != Own) Tiles[i] = new TileDef();
                Show("", true);   // leaves only words it knows
            }
            else { Hidden = false; Without = ""; Live = Live ?? ""; }
            foreach (TileDef t in Tiles) t.Normalise();
            if (string.IsNullOrWhiteSpace(Name)) Name = "Tiles";
        }
    }

    static class TileKinds
    {
        public static readonly string[] All = { "", "cpu", "ram", "gpu", "vram", "gtemp", "ctemp", "fan", "ping", "screenshot", "snip", "keys", "media", "mute", "mic", "open",
                                                    "clock", "date", "timer", "countdown", "net", "audioout", "macro", "toggle", "web", "webhook", "sound", "soundstop", "whisper", "dmic", "appvol", "submenu", "callmenu", "page", "gamevol", "obs", "calllive", "callmic", "callsnd", "playing", "weather", "calendar", "ha", "twitch", "steam", "epic", "smart", "server", "fps", "gamedata", "obshealth", "light", "pack", "script", "monitor", "dcall" };
        // What holding a tile can do: things that happen at once, with nothing to show.
        public static readonly string[] HoldKinds = { "", "page", "media", "playing", "mute", "mic", "dmic", "whisper", "keys", "open", "screenshot", "snip", "macro", "sound", "soundstop", "audioout", "obs", "calllive", "ha", "twitch", "steam", "epic", "server", "webhook", "light", "pack", "monitor", "dcall" };
        // Volume tiles already mute when held.
        public static bool CanHold(TileDef t) { return CanHold(t.Kind) && !Lights.IsLevel(t); }
        public static bool CanHold(string kind) { return kind != "" && kind != "appvol" && kind != "gamevol" && kind != "callmic" && kind != "callsnd"; }
        public static readonly string[] Names = {
            "Empty", "CPU use", "RAM use", "GPU use", "GPU memory", "GPU temperature", "CPU temperature", "Fan speed", "Ping an address", "Screenshot (save a screen)", "Snip (choose an area)",
            "Keyboard shortcut", "Media control", "Mute PC sound", "Mute microphone", "Open app, file or website",
            "Clock", "Date", "Stopwatch", "Countdown timer", "Network speed", "Switch audio output", "Macro (several steps)",
            "Toggle (on / off)", "Value from a web address or file", "Webhook (send a web request)",
            "Sound (play a file)", "Stop all sounds", "Discord: whisper", "Discord: mute my mic", "App volume (browser, music...)", "Submenu (opens more buttons)", "Submenu: Discord call volumes", "Change page", "Game volume", "OBS (stream, record, scenes...)", "Call audio: on / off", "Call audio: my microphone", "Call audio: sound tiles",
            "Now playing (song and artist)", "Weather", "Calendar: next event", "Home Assistant (lights, scenes...)", "Twitch (viewers, clips, chat...)", "Steam (play a game, friends...)", "Epic Games (play or close a game)", "Smart tile (if..., then...)", "Game server (players, map, join)", "FPS (game frame rate)", "Game data (speed, health, ammo...)", "Stream health (from OBS)", "Light (Hue, Elgato, WLED, Govee)", "Tile pack (made by others)", "Filled in by a script", "Second screen (apps, pictures...)", "Discord: stream, camera, deafen, leave"
        };
        // The same kinds as the editor lists them: by name, with the empty one first.
        public static readonly string[] Sorted = ByName(All), SortedHold = ByName(HoldKinds);
        static string[] ByName(string[] kinds)
        {
            var list = new List<string>(kinds);
            list.Remove("");
            list.Sort((a, b) => string.Compare(Name(a), Name(b), StringComparison.OrdinalIgnoreCase));
            list.Insert(0, "");
            return list.ToArray();
        }
        public static string Name(string kind) { return Names[Array.IndexOf(All, kind)]; }

        // Other words the editor's list can be searched by.
        public static string Words(string kind)
        {
            switch (kind)
            {
                case "cpu": return "processor load usage percent";
                case "ram": return "memory usage";
                case "gpu": return "graphics card load usage percent";
                case "vram": return "vram graphics card";
                case "gtemp": case "ctemp": return "temp heat graphics card processor";
                case "fan": return "cooling rpm";
                case "ping": return "latency internet lag server";
                case "screenshot": case "snip": return "picture capture screen";
                case "keys": return "hotkey key press game bar amd clip replay copy paste";
                case "media": return "music play pause next previous track volume";
                case "playing": return "music media spotify youtube artist";
                case "mute": return "speaker headset volume audio";
                case "mic": case "dmic": return "microphone voice";
                case "open": return "launch run start program game folder link url";
                case "clock": case "date": return "time day";
                case "timer": case "countdown": return "timer time alarm";
                case "net": return "internet download upload bandwidth";
                case "audioout": return "sound speakers headset headphones device";
                case "macro": return "multi action keys type record sequence";
                case "monitor": return "monitor display cycle switch window move image photo controls map discord browser web page";
                case "toggle": return "switch macro";
                case "web": return "json api number";
                case "webhook": return "ifttt http api post discord node-red ntfy";
                case "sound": case "soundstop": return "soundboard audio mp3 wav";
                case "whisper": return "call volume quiet";
                case "dcall": return "share screen go live start streaming video webcam hang up disconnect call";
                case "appvol": return "spotify youtube mixer sound";
                case "submenu": return "folder group";
                case "callmenu": return "people friends volume voice";
                case "page": return "folder next previous go";
                case "gamevol": return "sound mixer";
                case "obs": return "streaming recording replay buffer clip camera mute";
                case "obshealth": return "streaming dropped frames bitrate twitch youtube encoder disk obs recording";
                case "calllive": case "callmic": case "callsnd": return "discord soundboard mixer voice";
                case "weather": return "temperature forecast";
                case "calendar": return "meeting appointment outlook google";
                case "light": return "lamp philips key light brightness dim smart home bulb strip";
                case "ha": return "smart home switch sensor script";
                case "script": return "program api rest push status command custom own";
                case "pack": return "plugin add-on addon github extension community";
                case "twitch": return "followers stream marker";
                case "steam": case "epic": return "launch open start";
                case "server": return "steam hell let loose dayz online";
                case "fps": return "frames stutter 1% low performance";
                case "gamedata": return "telemetry gear rpm fuel counter-strike cs2 forza truck ets2 assetto corsa beamng elite";
                case "smart": return "condition else otherwise when ifttt automation";
                default: return "";
            }
        }
        public static bool IsMenu(string kind) { return kind == "submenu" || kind == "callmenu"; }
        public static bool NeedsDiscord(string kind) { return IsDiscord(kind) || kind == "callmenu" || kind == "dcall"; }
        public static bool IsDiscord(string kind) { return kind == "whisper" || kind == "dmic"; }
        public static readonly string[] Media = { "PlayPause", "Next", "Previous", "Stop", "VolumeUp", "VolumeDown" };
        public static readonly string[] MediaNames = { "Play / pause", "Next track", "Previous track", "Stop", "Volume up", "Volume down" };
        // Examples for the tiles that take more than a click to set up: what the menu says, the setting, and the tile's label.
        // Words in capitals, such as YOUR_TOKEN, are for the user to fill in.
        public static string[][] Examples(string kind)
        {
            switch (kind)
            {
                case "webhook": return new[] {
                    new[] { "Home Assistant: toggle a light",
                            "POST http://homeassistant.local:8123/api/services/light/toggle\nAuthorization: Bearer YOUR_LONG_LIVED_TOKEN\n\n{\"entity_id\": \"light.desk\"}", "Desk light" },
                    new[] { "Home Assistant: run a script or scene",
                            "POST http://homeassistant.local:8123/api/services/script/turn_on\nAuthorization: Bearer YOUR_LONG_LIVED_TOKEN\n\n{\"entity_id\": \"script.game_time\"}", "Game time" },
                    new[] { "Discord: post in a channel (channel webhook)",
                            "POST https://discord.com/api/webhooks/YOUR_WEBHOOK_ID/YOUR_WEBHOOK_TOKEN\n\n{\"content\": \"Hopping on, join me!\"}", "Join me" },
                    new[] { "IFTTT: trigger an applet",
                            "POST https://maker.ifttt.com/trigger/YOUR_EVENT/with/key/YOUR_KEY\n\n{\"value1\": \"from HoboDeck\"}", "IFTTT" },
                    new[] { "Phone notification (ntfy.sh)",
                            "POST https://ntfy.sh/YOUR_TOPIC\nTitle: HoboDeck\n\nGame's on!", "Notify" },
                    new[] { "Node-RED: start a flow",
                            "POST http://localhost:1880/hobodeck\n\n{\"button\": \"1\"}", "Node-RED" },
                    new[] { "Plain GET request", "GET https://example.com/", "Ping site" } };
                case "monitor": return new[] {
                    new[] { "Discord, a picture and a web page", "Discord.exe\nControls = C:\\Users\\YOUR_NAME\\Pictures\\controls.png\nhttps://www.youtube.com/", "2nd screen" },
                    new[] { "Back to the one before (for When held)", "back", "Back" } };
                case "macro": return new[] {
                    new[] { "Say gg in game chat", "keys Enter\nwait 150\ntype gg wp\nkeys Enter", "gg" },
                    new[] { "Pause music and mute mic", "media PlayPause\nmic", "AFK" },
                    new[] { "Screenshot, then open the folder", "screenshot\nwait 800\nopen " + TileActions.ScreenshotFolder, "Shot+" },
                    new[] { "Save a clip (AMD) and say so in chat", "keys Ctrl+Shift+S\nwait 300\nkeys Enter\nwait 150\ntype Clipped!\nkeys Enter", "Clip+" },
                    new[] { "Open Discord and Spotify", "open discord:\nwait 2000\nopen spotify:", "Apps" },
                    new[] { "Copy, open Notepad, paste", "keys Ctrl+C\nopen notepad\nwait 1000\nkeys Ctrl+V", "To notes" },
                    new[] { "Skip two tracks", "media Next\nwait 300\nmedia Next", "Skip 2" } };
                case "toggle": return new[] {
                    new[] { "Quiet mode: mute mic and pause music, then undo", "mic\nmedia PlayPause\n---\nmic\nmedia PlayPause", "Quiet" },
                    new[] { "Game Bar recording (Win+Alt+R both ways), lit while recording", "keys Win+Alt+R", "Rec" },
                    new[] { "Discord mute (Ctrl+Shift+M), lit while muted", "keys Ctrl+Shift+M", "Muted" },
                    new[] { "Start streaming / stop (OBS hotkeys you set)", "keys Ctrl+F9\n---\nkeys Ctrl+F10", "Live" } };
                case "web": return new[] {
                    new[] { "Weather now (Open-Meteo, no key; set your latitude and longitude)",
                            "https://api.open-meteo.com/v1/forecast?latitude=51.51&longitude=-0.13&current=temperature_2m,wind_speed_10m\ncurrent.temperature_2m\ncurrent.wind_speed_10m", "Outside" },
                    new[] { "GitHub stars of a repository", "https://api.github.com/repos/kghunt/HoboDeck\nstargazers_count\nforks_count", "Stars" },
                    new[] { "Bitcoin price in pounds (CoinGecko)", "https://api.coingecko.com/api/v3/simple/price?ids=bitcoin&vs_currencies=gbp\nbitcoin.gbp", "BTC £" },
                    new[] { "First line of a text file", "C:\\Users\\Public\\hobodeck.txt", "Note" },
                    new[] { "Values from a JSON file (item 0 of a list)", "C:\\Users\\Public\\stats.json\nplayers[0].score\nplayers[0].name", "Score" } };
                case "smart": return new[] {
                    new[] { "Save a replay, or open OBS if it is closed", "app|obs64.exe", "" },
                    new[] { "Mute me in a Discord call, or open Discord", "call|", "" },
                    new[] { "Save a clip in a game (AMD), or open Steam", "game|", "" } };
                case "open": return new[] {
                    new[] { "OBS, with its replay buffer running", "\"" + Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "obs-studio\\bin\\64bit\\obs64.exe") + "\" --startreplaybuffer --minimize-to-tray", "OBS" },
                    new[] { "Windows sound settings", "ms-settings:sound", "Sound" },
                    new[] { "Task Manager", "taskmgr", "Tasks" },
                    new[] { "Screenshots folder", TileActions.ScreenshotFolder, "Shots" },
                    new[] { "A web page", "https://www.youtube.com/", "YouTube" } };
                case "sound": return new[] {
                    new[] { "Tada", "C:\\Windows\\Media\\tada.wav\n100\n", "Tada" },
                    new[] { "Chimes, quieter", "C:\\Windows\\Media\\chimes.wav\n60\nrestart", "Chimes" },
                    new[] { "Alarm, looping until tapped", "C:\\Windows\\Media\\Alarm01.wav\n80\nloop", "Alarm" } };
                case "ping": return new[] {
                    new[] { "Cloudflare DNS", "1.1.1.1", "Net" },
                    new[] { "Google DNS", "8.8.8.8", "Google" },
                    new[] { "Your router (often this)", "192.168.1.1", "Router" } };
                default: return null;
            }
        }

        // Ready-made shortcuts for keyboard tiles: what the list says, the keys, and the tile's label.
        // Some, such as Win+Alt+G, cannot be recorded by pressing them, as Windows acts on them first.
        public static readonly string[][] KeyPresets = {
            new[] { "Game Bar: save the last 30 s (Record that)", "Win+Alt+G", "Clip" },
            new[] { "Game Bar: start or stop recording", "Win+Alt+R", "Record" },
            new[] { "Game Bar: screenshot", "Win+Alt+PrintScreen", "Snap" },
            new[] { "Game Bar: open", "Win+G", "Game Bar" },
            new[] { "AMD: save Instant Replay", "Ctrl+Shift+S", "Replay" },
            new[] { "Steam overlay", "Shift+Tab", "Steam" },
            new[] { "Switch to the last window (Alt+Tab)", "Alt+Tab", "Switch" },
            new[] { "Close the window in front (Alt+F4)", "Alt+F4", "Close" },
            new[] { "Move the window to the other screen", "Win+Shift+Right", "Move" },
            new[] { "Show the desktop", "Win+D", "Desktop" },
            new[] { "Task Manager", "Ctrl+Shift+Escape", "Tasks" },
            new[] { "File Explorer", "Win+E", "Files" },
            new[] { "Clipboard history", "Win+V", "Clipboard" },
            new[] { "Emoji panel", "Win+OemPeriod", "Emoji" },
            new[] { "Copy", "Ctrl+C", "Copy" },
            new[] { "Paste", "Ctrl+V", "Paste" },
            new[] { "Undo", "Ctrl+Z", "Undo" },
        };
        public static readonly string[] ColourNames = { "Blue", "Orange", "Green", "Red", "Purple", "Teal" };

        public static bool IsStat(string kind) { return kind == "cpu" || kind == "ram" || kind == "gpu" || kind == "vram" || kind == "gtemp" || kind == "ctemp"; }

        public static string DefaultLabel(TileDef t)
        {
            switch (t.Kind)
            {
                case "cpu": return "CPU";
                case "ram": return "RAM";
                case "gpu": return "GPU";
                case "vram": return "GPU RAM";
                case "gtemp": return "GPU temp";
                case "ctemp": return "CPU temp";
                case "fan":
                    int bar = t.Arg.IndexOf('|');
                    return bar >= 0 ? t.Arg.Substring(bar + 1) : "Fan";
                case "script": return string.IsNullOrWhiteSpace(t.Arg) ? "Script" : t.Arg.Trim();
                case "ping": return string.IsNullOrWhiteSpace(t.Arg) ? "Ping" : t.Arg.Trim();
                case "screenshot": return "Screenshot";
                case "snip": return "Snip";
                case "keys": return string.IsNullOrEmpty(t.Arg) ? "Shortcut" : t.Arg;
                case "clock": return "Time";
                case "date": return DateTime.Now.ToString("dddd", System.Globalization.CultureInfo.InvariantCulture);
                case "timer": return "Stopwatch";
                case "countdown": return "Countdown";
                case "net": return "Network";
                case "audioout": return "Output";
                case "macro": return "Macro";
                case "monitor": return new ScreenList(t.Arg).Back ? "Screen back" : "2nd screen";
                case "toggle": return "Toggle";
                case "web": return "Value";
                case "webhook": return "Webhook";
                case "smart": return Smart.DefaultLabel(t);
                case "sound":
                    try { string file = Path.GetFileNameWithoutExtension(SoundTile.Parse(t.Arg).File); return file == "" ? "Sound" : file; }
                    catch (ArgumentException) { return "Sound"; }
                case "soundstop": return "Stop sounds";
                case "media":
                    int i = Array.IndexOf(Media, t.Arg);
                    return i >= 0 ? MediaNames[i] : "Media";
                case "mute": return "Sound";
                case "mic": case "dmic": return "Mic";
                case "whisper": return "Whisper";
                case "dcall": return DiscordCall.Labels[DiscordCall.Which(t.Arg)];
                case "submenu": return "Menu";
                case "callmenu": return "Call";
                case "gamevol": return "Game";
                case "calllive": return "Call audio";
                case "callmic": return "My mic";
                case "callsnd": return "Sounds";
                case "playing": return "Now playing";
                case "weather": string place = t.Arg.Split('|')[0]; return place == "" ? "Weather" : place;
                case "calendar": return "Calendar";
                case "light": return Lights.DefaultLabel(t.Arg);
                case "pack": return Packs.DefaultLabel(t.Arg);
                case "ha": int thing = t.Arg.IndexOf('|'); return thing >= 0 ? t.Arg.Substring(thing + 1) : "Home";
                case "twitch":
                    if (t.Arg.StartsWith("say|")) return t.Arg.Length > 4 ? t.Arg.Substring(4) : "Say in chat";
                    return t.Arg == "followers" ? "Followers" : t.Arg == "clip" ? "Clip" : t.Arg == "marker" ? "Marker" : "Viewers";
                case "steam": return Steam.DefaultLabel(t.Arg);
                case "epic": return Epic.DefaultLabel(t.Arg);
                case "server": return GameServers.DefaultLabel(t.Arg);
                case "fps": return Fps.DefaultLabel(t.Arg);
                case "gamedata": return GameData.DefaultLabel(t.Arg);
                case "obshealth": return t.Arg == "dropped" ? "Lost frames" : t.Arg == "bitrate" ? "Upload" : t.Arg == "fps" ? "OBS fps" : t.Arg == "disk" ? "Disk" : "Stream";
                case "obs":
                    int obs = Array.IndexOf(Obs.Actions, t.Arg), after = t.Arg.IndexOf('|');
                    return obs >= 0 ? new[] { "Stream", "Record", "Pause rec", "Save replay", "Replay", "Camera" }[obs] : after >= 0 ? t.Arg.Substring(after + 1) : "OBS";
                case "page": return t.Arg == "prev" ? "Previous" : t.Arg == "discord" ? "Discord" : t.Arg.StartsWith("go|") ? t.Arg.Substring(3) : "Next";
                case "appvol":
                    int named = t.Arg.IndexOf('|');
                    return named >= 0 ? t.Arg.Substring(named + 1) : "App volume";
                case "open":
                    if (string.IsNullOrEmpty(t.Arg)) return "Open";
                    Uri uri;
                    if (Uri.TryCreate(t.Arg, UriKind.Absolute, out uri) && !uri.IsFile) return uri.Host.Replace("www.", "");
                    string opens, options;
                    TileActions.SplitOpen(t.Arg, out opens, out options);
                    try { return Path.GetFileNameWithoutExtension(opens); } catch (ArgumentException) { return "Open"; }   // characters no file name has
            }
            return "";
        }

        public static int DefaultColour(string kind)
        {
            switch (kind)
            {
                case "cpu": return 0;
                case "ram": return 5;
                case "gpu": return 3;
                case "vram": return 4;
                case "gtemp": case "ctemp": return 1;
                case "ping": case "fan": case "net": case "web": return 5;
                case "webhook": case "script": return 2;
                case "monitor": return 5;
                case "sound": return 4;
                case "soundstop": return 3;
                case "appvol": return 4;
                case "submenu": case "callmenu": return 0;
                case "dcall": return 4;
                case "page": return 5;
                case "gamevol": return 1;
                case "calllive": return 2;
                case "callmic": case "callsnd": return 5;
                case "obs": case "obshealth": return 3;
                case "playing": case "twitch": return 4;
                case "weather": case "ha": case "light": return 1;
                case "pack": return 4;
                case "calendar": case "steam": case "epic": return 0;
                case "server": return 2;
                case "fps": return 3;
                case "gamedata": return 1;
                case "clock": case "date": return 0;
                case "timer": case "countdown": return 2;
                case "audioout": return 4;
                case "mic": case "mute": case "dmic": return 3;
                case "screenshot": case "snip": return 2;
                case "media": return 4;
                default: return 1;
            }
        }

        public static string Label(TileDef t) { return string.IsNullOrWhiteSpace(t.Label) ? DefaultLabel(t) : t.Label.Trim(); }
    }

    // Readings for the stat tiles, the same ones Task Manager shows. Only sampled while such a tile is on show.
    class Stats
    {
        public volatile bool Ready;
        public double Cpu, Ram, RamUsedGb, RamTotalGb, Gpu, Vram, VramUsedGb, VramTotalGb;
        public double GpuTemp = -1;   // Celsius, -1 when the driver gives none
        public double CpuTempC = -1;
        public string CpuTempWhy;
        public volatile bool WantCpuTemp;   // only opened while such a tile is on show
        string tempLuid;
        uint tempAdapter;

        PerformanceCounter cpu;
        string gpuWhy;
        DateTime gpuAgain;
        Dictionary<string, CounterSample> lastGpu = new Dictionary<string, CounterSample>();
        long vramTotal = -1;

        public void Sample()
        {
            try { SampleCpuRam(); } catch (Exception e) { Log.Write("stats cpu/ram: " + e.Message); }
            try { SampleGpu(); gpuWhy = null; }
            catch (Exception e)
            {
                if (gpuWhy != e.Message) Log.Write("stats gpu: " + (gpuWhy = e.Message));
                // .NET keeps the first list of readings it gets, and Windows can leave the graphics card out of it while
                // starting up. Have it ask again.
                if (e is InvalidOperationException && DateTime.UtcNow >= gpuAgain)
                {
                    gpuAgain = DateTime.UtcNow.AddSeconds(5);
                    PerformanceCounter.CloseSharedResources();
                }
            }
            if (WantCpuTemp)
                try
                {
                    string why;
                    CpuTempC = Sensors.Cpu(out why);
                    CpuTempWhy = why;
                }
                catch (Exception e) { CpuTempC = -1; CpuTempWhy = "No reading"; Log.Write("cpu temp: " + e.Message); }
            Ready = true;
        }

        void SampleCpuRam()
        {
            if (cpu == null)
            {
                // "Utility" matches Task Manager, which counts boost clocks; "Time" reads lower.
                try { cpu = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total"); cpu.NextValue(); }
                catch (InvalidOperationException) { cpu = new PerformanceCounter("Processor", "% Processor Time", "_Total"); cpu.NextValue(); }
            }
            Cpu = Math.Min(100, cpu.NextValue());
            var m = new MEMORYSTATUSEX();
            m.Length = (uint)Marshal.SizeOf(m);
            if (GlobalMemoryStatusEx(ref m))
            {
                RamTotalGb = m.TotalPhys / 1073741824.0;
                RamUsedGb = (m.TotalPhys - m.AvailPhys) / 1073741824.0;
                Ram = RamTotalGb > 0 ? 100 * RamUsedGb / RamTotalGb : 0;
            }
        }

        void SampleGpu()
        {
            // Memory first: the adapter using the most dedicated memory is the graphics card, not the CPU's own graphics.
            string luid = null;
            long used = 0;
            var memory = new PerformanceCounterCategory("GPU Adapter Memory").ReadCategory();
            if (memory.Contains("Dedicated Usage"))
                foreach (InstanceData d in memory["Dedicated Usage"].Values)
                    if (d.RawValue > used) { used = d.RawValue; luid = LuidOf(d.InstanceName); }
            if (luid == null) return;
            try { GpuTemp = ReadTemperature(luid); } catch (Exception e) { GpuTemp = -1; Log.Write("gpu temp: " + e.Message); }
            if (vramTotal < 0) vramTotal = LargestAdapterMemory();
            VramUsedGb = used / 1073741824.0;
            VramTotalGb = vramTotal > 0 ? vramTotal / 1073741824.0 : 0;
            Vram = VramTotalGb > 0 ? Math.Min(100, 100 * VramUsedGb / VramTotalGb) : 0;

            // Use is per engine type (3D, video, copy...): add up each type's processes and take the busiest type.
            var engines = new PerformanceCounterCategory("GPU Engine").ReadCategory();
            if (!engines.Contains("Utilization Percentage")) return;
            var now = new Dictionary<string, CounterSample>();
            var byType = new Dictionary<string, double>();
            foreach (InstanceData d in engines["Utilization Percentage"].Values)
            {
                string name = d.InstanceName;
                now[name] = d.Sample;
                CounterSample before;
                if (LuidOf(name) != luid || !lastGpu.TryGetValue(name, out before)) continue;
                double v = CounterSample.Calculate(before, d.Sample);
                int at = name.IndexOf("engtype_", StringComparison.Ordinal);
                string type = at >= 0 ? name.Substring(at) : name;
                double sum;
                byType.TryGetValue(type, out sum);
                byType[type] = sum + v;
            }
            lastGpu = now;
            double busiest = 0;
            foreach (double v in byType.Values) busiest = Math.Max(busiest, v);
            Gpu = Math.Min(100, busiest);
        }

        // The driver's own reading, the one Task Manager shows. The adapter is opened once and kept.
        double ReadTemperature(string luid)
        {
            if (luid != tempLuid)
            {
                if (tempAdapter != 0) { var c = new CLOSEADAPTER { Adapter = tempAdapter }; D3DKMTCloseAdapter(ref c); tempAdapter = 0; }
                tempLuid = luid;
                // luid_0xHIGH_0xLOW
                string[] parts = luid.Split('_');
                var open = new OPENADAPTER {
                    LuidHigh = Convert.ToInt32(parts[1], 16), LuidLow = Convert.ToUInt32(parts[2], 16)
                };
                if (D3DKMTOpenAdapterFromLuid(ref open) == 0) tempAdapter = open.Adapter;
            }
            if (tempAdapter == 0) return -1;
            var perf = new PERFDATA();
            int size = Marshal.SizeOf(typeof(PERFDATA));
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(perf, buffer, false);
                var q = new QUERYADAPTERINFO { Adapter = tempAdapter, Type = 62, Data = buffer, Size = (uint)size };
                if (D3DKMTQueryAdapterInfo(ref q) != 0) return -1;
                perf = (PERFDATA)Marshal.PtrToStructure(buffer, typeof(PERFDATA));
                return perf.Temperature == 0 ? -1 : perf.Temperature / 10.0;   // tenths of a degree
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        [StructLayout(LayoutKind.Sequential)] struct OPENADAPTER { public uint LuidLow; public int LuidHigh; public uint Adapter; }
        [StructLayout(LayoutKind.Sequential)] struct CLOSEADAPTER { public uint Adapter; }
        [StructLayout(LayoutKind.Sequential)] struct QUERYADAPTERINFO { public uint Adapter; public int Type; public IntPtr Data; public uint Size; }
        [StructLayout(LayoutKind.Sequential)]
        struct PERFDATA
        {
            public uint PhysicalAdapterIndex;
            public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOC, MemoryBandwidth, PcieBandwidth;
            public uint FanRpm, Power, Temperature;
            public byte PowerStateOverride;
        }
        [DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromLuid(ref OPENADAPTER a);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref CLOSEADAPTER a);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref QUERYADAPTERINFO q);

        static string LuidOf(string instance)
        {
            int at = instance.IndexOf("luid_", StringComparison.Ordinal);
            if (at < 0) return null;
            int end = instance.IndexOf("_phys", at, StringComparison.Ordinal);
            return end < 0 ? instance.Substring(at) : instance.Substring(at, end - at);
        }

        // Windows reports a card's full memory size in the registry (WMI stops at 4 GB).
        static long LargestAdapterMemory()
        {
            long best = 0;
            try
            {
                using (RegistryKey cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                    foreach (string sub in cls.GetSubKeyNames())
                    {
                        if (sub.Length != 4) continue;
                        try
                        {
                            using (RegistryKey k = cls.OpenSubKey(sub))
                            {
                                object v = k == null ? null : k.GetValue("HardwareInformation.qwMemorySize");
                                long size = v is long ? (long)v : v is byte[] && ((byte[])v).Length >= 8 ? BitConverter.ToInt64((byte[])v, 0) : 0;
                                best = Math.Max(best, size);
                            }
                        }
                        catch (System.Security.SecurityException) { }
                    }
            }
            catch (Exception e) { Log.Write("vram size: " + e.Message); }
            return best;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    }

    // Pings each address on a ping tile in the background, every 2 seconds while it is asked for.
    class Pinger
    {
        class Result { public long Ms = -1; public string Error; public DateTime Started; public bool Busy; public bool Done; }
        readonly Dictionary<string, Result> results = new Dictionary<string, Result>(StringComparer.OrdinalIgnoreCase);

        // The latest round trip in ms, or -1 with the reason ("Timeout", "Not found"...), or -1 and null before the first reply.
        public long Latest(string host, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(host)) { error = "No address"; return -1; }
            host = host.Trim();
            Result r;
            lock (results)
            {
                if (!results.TryGetValue(host, out r)) results[host] = r = new Result();
                if (!r.Busy && DateTime.UtcNow - r.Started >= TimeSpan.FromSeconds(2))
                {
                    r.Busy = true;
                    r.Started = DateTime.UtcNow;
                    ThreadPool.QueueUserWorkItem(delegate { Send(host, r); });
                }
                error = r.Error;
                return r.Done ? r.Ms : -1;
            }
        }

        void Send(string host, Result r)
        {
            long ms = -1;
            string error = null;
            try
            {
                using (var p = new System.Net.NetworkInformation.Ping())
                {
                    var reply = p.Send(host, 1500);
                    if (reply.Status == System.Net.NetworkInformation.IPStatus.Success) ms = reply.RoundtripTime;
                    else error = reply.Status == System.Net.NetworkInformation.IPStatus.TimedOut ? "Timeout" : "No reply";
                }
            }
            catch (System.Net.NetworkInformation.PingException e)
            {
                error = e.InnerException is System.Net.Sockets.SocketException ? "Not found" : "Failed";
            }
            catch (Exception) { error = "Failed"; }
            lock (results) { r.Ms = ms; r.Error = error; r.Done = true; r.Busy = false; }
        }
    }

    // Runs what a tile does when tapped.
    static class TileActions
    {
        public static string ScreenshotFolder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots"); }
        }

        // What an open tile starts, and any options for it. Only a path in quotes can have options, as paths have spaces too.
        public static void SplitOpen(string arg, out string target, out string options)
        {
            string a = (arg ?? "").Trim();
            int end = a.StartsWith("\"") ? a.IndexOf('"', 1) : -1;
            target = end > 0 ? a.Substring(1, end - 1) : a.Trim('"');
            options = end > 0 ? a.Substring(end + 1).Trim() : "";
        }

        // Returns a short note for the tile to show for a moment, or null.
        public static string Run(TileDef t)
        {
            switch (t.Kind)
            {
                case "screenshot": return Screenshot(t.Arg);
                case "snip": Process.Start("ms-screenclip:"); return null;
                case "keys": Keyboard.Send(t.Arg); return null;
                case "media": Keyboard.Media(t.Arg); return null;
                case "mute": AudioEndpoint.ToggleMute(false); return null;
                case "mic": AudioEndpoint.ToggleMute(true); return null;
                case "open":
                    if (string.IsNullOrWhiteSpace(t.Arg)) return null;
                    string target, options;
                    SplitOpen(t.Arg, out target, out options);
                    var start = new ProcessStartInfo(target, options) { UseShellExecute = true };
                    // As Explorer does: some programs, such as OBS, only find their files from their own folder.
                    if (File.Exists(target) && Path.IsPathRooted(target)) start.WorkingDirectory = Path.GetDirectoryName(target);
                    Process.Start(start);
                    return null;
            }
            return null;
        }

        public class Monitor
        {
            public string Device;   // such as \\.\DISPLAY1, what a screenshot tile keeps
            public Rectangle Bounds;   // in real pixels
            public bool Primary;
            public string Name;     // as the editor lists it
        }

        // Every monitor, left to right, at its real resolution even though the app is not DPI aware.
        public static List<Monitor> Monitors()
        {
            var list = new List<Monitor>();
            WithRealPixels(() => {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr m, IntPtr dc, ref RECT r, IntPtr data) => {
                    Monitor found = Describe(m);
                    if (found != null) list.Add(found);
                    return true;
                }, IntPtr.Zero);
            });
            list.Sort((a, b) => a.Bounds.X != b.Bounds.X ? a.Bounds.X.CompareTo(b.Bounds.X) : a.Bounds.Y.CompareTo(b.Bounds.Y));
            for (int i = 0; i < list.Count; i++)
                list[i].Name = "Screen " + (i + 1) + ": " + list[i].Bounds.Width + " x " + list[i].Bounds.Height + (list[i].Primary ? " (main)" : "");
            return list;
        }

        static Monitor Describe(IntPtr handle)
        {
            var info = new MONITORINFOEX();
            info.Size = Marshal.SizeOf(typeof(MONITORINFOEX));
            if (!GetMonitorInfo(handle, ref info)) return null;
            RECT r = info.Monitor;
            return new Monitor {
                Device = info.Device, Primary = (info.Flags & 1) != 0,
                Bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)
            };
        }

        internal static void WithRealPixels(Action action)
        {
            IntPtr old = IntPtr.Zero;
            try { old = SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { }
            try { action(); }
            finally { if (old != IntPtr.Zero) SetThreadDpiAwarenessContext(old); }
        }

        // which: "" for the screen with the window in front (the game), "all", or a monitor's device name.
        static string Screenshot(string which)
        {
            Rectangle area = Rectangle.Empty;
            WithRealPixels(() => {
                if (which == "all")
                    area = new Rectangle(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
                else
                {
                    Monitor chosen = null;
                    if (!string.IsNullOrEmpty(which)) chosen = Monitors().Find(m => m.Device == which);
                    // A monitor that has gone falls back to the one in front.
                    if (chosen == null) chosen = Describe(MonitorFromWindow(GetForegroundWindow(), 2));
                    if (chosen != null) area = chosen.Bounds;
                }
            });
            if (area.IsEmpty) return "Failed";
            int x = area.X, y = area.Y, w = area.Width, h = area.Height;
            IntPtr old = IntPtr.Zero;
            try { old = SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { }
            try
            {
                Directory.CreateDirectory(ScreenshotFolder);
                string file = Path.Combine(ScreenshotFolder, "HoboDeck " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + ".png");
                using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp)) g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
                    bmp.Save(file, ImageFormat.Png);
                }
                Log.Write("screenshot " + w + "x" + h);
                return "Saved";
            }
            finally { if (old != IntPtr.Zero) SetThreadDpiAwarenessContext(old); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MONITORINFOEX
        {
            public int Size;
            public RECT Monitor, Work;
            public int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }
        delegate bool MonitorProc(IntPtr monitor, IntPtr dc, ref RECT rect, IntPtr data);

        [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc proc, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    }

    static class Keyboard
    {
        // Parses "Ctrl+Shift+M", "Alt+F4", "Win+Shift+S", "F13"... into virtual keys; null if it cannot.
        public static List<Keys> Parse(string text)
        {
            var keys = new List<Keys>();
            if (string.IsNullOrWhiteSpace(text)) return null;
            foreach (string raw in text.Split('+'))
            {
                string p = raw.Trim();
                Keys k;
                switch (p.ToLowerInvariant())
                {
                    case "ctrl": case "control": k = Keys.ControlKey; break;
                    case "shift": k = Keys.ShiftKey; break;
                    case "alt": k = Keys.Menu; break;
                    case "win": case "windows": k = Keys.LWin; break;
                    default:
                        if (p.Length == 1 && char.IsDigit(p[0])) p = "D" + p;
                        if (!Enum.TryParse(p, true, out k) || k == Keys.None) return null;
                        break;
                }
                keys.Add(k);
            }
            return keys.Count == 0 ? null : keys;
        }

        // Turns a key press into the text Parse reads back.
        public static string Describe(Keys key, Keys modifiers, bool win)
        {
            var parts = new List<string>();
            if ((modifiers & Keys.Control) != 0) parts.Add("Ctrl");
            if ((modifiers & Keys.Shift) != 0) parts.Add("Shift");
            if ((modifiers & Keys.Alt) != 0) parts.Add("Alt");
            if (win) parts.Add("Win");
            string name = key.ToString();
            if (key >= Keys.D0 && key <= Keys.D9) name = name.Substring(1);
            parts.Add(name);
            return string.Join("+", parts);
        }

        // ms: how long to hold them down, for a macro's hold steps.
        public static void Send(string text, int ms = 0)
        {
            List<Keys> keys = Parse(text);
            if (keys == null) { Log.Write("shortcut not understood: " + text); return; }
            var inputs = new List<INPUT>();
            foreach (Keys k in keys) inputs.Add(Key(k, false));
            if (ms > 0)
            {
                SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
                inputs.Clear();
                System.Threading.Thread.Sleep(ms);
            }
            for (int i = keys.Count - 1; i >= 0; i--) inputs.Add(Key(keys[i], true));
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
        }

        public static void Media(string action)
        {
            Keys k;
            switch (action)
            {
                case "Next": k = Keys.MediaNextTrack; break;
                case "Previous": k = Keys.MediaPreviousTrack; break;
                case "Stop": k = Keys.MediaStop; break;
                case "VolumeUp": k = Keys.VolumeUp; break;
                case "VolumeDown": k = Keys.VolumeDown; break;
                default: k = Keys.MediaPlayPause; break;
            }
            SendInput(2, new[] { Key(k, false), Key(k, true) }, Marshal.SizeOf(typeof(INPUT)));
        }

        static readonly HashSet<Keys> Extended = new HashSet<Keys> {
            Keys.Insert, Keys.Delete, Keys.Home, Keys.End, Keys.PageUp, Keys.PageDown, Keys.Left, Keys.Right, Keys.Up, Keys.Down,
            Keys.LWin, Keys.RWin, Keys.Apps, Keys.RControlKey, Keys.RMenu, Keys.Divide, Keys.NumLock, Keys.PrintScreen
        };

        // Games often read scan codes rather than virtual keys, so send both where the key has one.
        static INPUT Key(Keys k, bool up)
        {
            ushort vk = (ushort)k;
            ushort scan = (ushort)MapVirtualKey(vk, 0);
            uint flags = up ? 0x0002u : 0u;
            if (Extended.Contains(k)) flags |= 0x0001;
            var input = new INPUT { Type = 1 };
            input.Data.Keyboard = new KEYBDINPUT { Vk = vk, Scan = scan, Flags = flags };
            return input;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT { public ushort Vk; public ushort Scan; public uint Flags; public uint Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT { public int X, Y; public uint Data, Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Explicit)]
        struct InputUnion { [FieldOffset(0)] public MOUSEINPUT Mouse; [FieldOffset(0)] public KEYBDINPUT Keyboard; }
        [StructLayout(LayoutKind.Sequential)]
        struct INPUT { public uint Type; public InputUnion Data; }

        [DllImport("user32.dll")] static extern uint SendInput(uint count, INPUT[] inputs, int size);
        [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr notify);
        void UnregisterControlChangeNotify(IntPtr notify);
        void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float db, ref Guid ctx);
        void SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        void GetMasterVolumeLevel(out float db);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(uint channel, float db, ref Guid ctx);
        void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid ctx);
        void GetChannelVolumeLevel(uint channel, out float db);
        void GetChannelVolumeLevelScalar(uint channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    // Mute for the default speakers or microphone, as the Windows sound settings show it.
    static class AudioEndpoint
    {
        // The microphone is muted for both the default and the communications device, which can differ.
        static List<IAudioEndpointVolume> Endpoints(bool mic)
        {
            var result = new List<IAudioEndpointVolume>();
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            var seen = new HashSet<string>();
            foreach (int role in mic ? new[] { 0, 2 } : new[] { 0 })
            {
                try
                {
                    IMMDevice device;
                    enumerator.GetDefaultAudioEndpoint(mic ? 1 : 0, role, out device);
                    string id;
                    device.GetId(out id);
                    if (!seen.Add(id)) continue;
                    Guid iid = typeof(IAudioEndpointVolume).GUID;
                    object o;
                    device.Activate(ref iid, 23, IntPtr.Zero, out o);
                    result.Add((IAudioEndpointVolume)o);
                }
                catch (COMException) { }   // no such device
            }
            return result;
        }

        // null when there is no such device.
        public static bool? Muted(bool mic)
        {
            List<IAudioEndpointVolume> list = Endpoints(mic);
            if (list.Count == 0) return null;
            bool m;
            list[0].GetMute(out m);
            return m;
        }

        public static void ToggleMute(bool mic)
        {
            bool? now = Muted(mic);
            if (now == null) return;
            Guid ctx = Guid.Empty;
            foreach (IAudioEndpointVolume v in Endpoints(mic)) v.SetMute(!now.Value, ref ctx);
        }
    }

    // The tile editor: pages of six squares, and whether the Discord page is shown.
    class TilesForm : Form
    {
        readonly Config config;
        readonly Action<string, string> swapped;
        readonly Action<int, int> submenuShown;
        readonly Label gridLabel = new Label { AutoSize = true, Location = new Point(Mid, 13) };
        readonly CheckBox autoBox = new Switch { Text = "Also act by itself" }, flipBox = new Switch();
        readonly AlertsPage alertsPage;
        readonly Button undo, redo;
        readonly CheckBox closeBox = new Switch { Text = "Close once a button is pressed" };
        readonly Button editSub = new Button { Text = "Edit its buttons..." };
        readonly Action<int> changed;   // passes the page being edited, so the deck can show it
        string deckId;                    // the deck being edited, or null when none is known
        string profile;                   // its set of pages
        List<TilePage> pages;
        int pageIndex, slot;
        int subOf = -1;                   // the square whose submenu is being edited, or -1 for the page itself
        int dropPage = -1;                // the page in the list under it, when it could go there
        int dragFrom = -1, dropOn = -1;   // the square being dragged, once it has moved, and the one under it
        Point dragStart;
        bool loading;

        // The Discord page's own settings, in place of some of the others.
        readonly CheckBox discordBox = new Switch { Text = "Show it on the deck" };
        readonly CheckBox[] extraBoxes = Array.ConvertAll(new[] { "Mic mute tile", "Whisper tile", "Game volume", "Music or browser volume" }, n => (CheckBox)new Switch { Text = n });
        bool OnDiscord { get { return pageIndex < pages.Count && pages[pageIndex].Discord; } }
        readonly CheckBox startBox = new Switch { Text = "Start on this page" };
        readonly ListBox pageList = new ListBox { IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 32, BorderStyle = BorderStyle.None };
        readonly Button[] squares = new Button[6];
        readonly KindBox kindBox = new KindBox { AccessibleName = "What this square does" };
        readonly TextBox labelBox = new TextBox();
        readonly Label argLabel = new Label { AutoSize = true };
        readonly TextBox argBox = new TextBox();
        readonly ComboBox mediaBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly ComboBox screenBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly ComboBox fanBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly ComboBox pickGame = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        string[] pickArgs = new string[0];
        readonly ComboBox choiceBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly ComboBox presetBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 300 };
        string[] choiceArgs = new string[0];
        readonly TextBox stepsBox = new TextBox { Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, WordWrap = false };
        readonly CheckedListBox outBox = new CheckedListBox { CheckOnClick = true, IntegralHeight = false };
        readonly List<string> outIds = new List<string>();
        readonly List<string> fanArgs = new List<string>();
        readonly List<string> screenArgs = new List<string>();
        readonly Button browse = new Button { Text = "Browse...", AutoSize = true };
        readonly Button pickApp = new Button { Text = "Pick an open app..." }, record = new Button { Text = "Record keys..." };
        readonly Button addOpenApp = new Button { Text = "Add an open app..." }, addFile = new Button { Text = "Add a file..." };
        readonly Button setUpData = new Button { Text = "Set up games..." };
        readonly Button getDriver = new Button { Text = "Get PawnIO...", AutoSize = true };
        readonly Label hint = new Label { AutoSize = false, ForeColor = SystemColors.GrayText };
        readonly ComboBox colourBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        static readonly Color[] Swatches = {
            Color.FromArgb(88, 101, 242), Color.FromArgb(240, 150, 40), Color.FromArgb(35, 200, 95),
            Color.FromArgb(225, 60, 65), Color.FromArgb(160, 95, 225), Color.FromArgb(30, 175, 190)
        };

        // Sound tiles: the file is in argBox.
        readonly ComboBox againBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly SoundTrim soundTrim = new SoundTrim();
        readonly Label soundLabel = new Label { AutoSize = false, TextAlign = System.Drawing.ContentAlignment.MiddleLeft };
        readonly TrackBar soundLevel = new TrackBar { Minimum = 0, Maximum = 20, TickFrequency = 5, AutoSize = false, AccessibleName = "Sound volume" };
        readonly Button testSound = new Button { Text = "Test" };

        // The window's tabs.
        readonly TabPanel tiles = new TabPanel();
        readonly SettingsPage settings;
        readonly CallPage callPage;
        readonly ConnectionsPage connections;
        readonly Button[] tabs = new Button[6];
        readonly HelpPage help = new HelpPage();
        const int TabHeight = 38;
        public const int Wide = 960, High = 560;   // the inside of each tab

        class TabPanel : Panel { public TabPanel() { DoubleBuffered = true; } }

        public void ShowTab(int tab)
        {
            tiles.Visible = tab == 0;
            settings.Visible = tab == 1;
            if (tab == 0) { ListDecks(); ShowUse(); ArrangeEditor(); }
            callPage.Visible = tab == 2;
            connections.Visible = tab == 3;
            help.Visible = tab == 4;
            alertsPage.Visible = tab == 5;
            for (int i = 0; i < tabs.Length; i++)
            {
                tabs[i].ForeColor = i == tab ? Theme.Accent : Theme.Muted;
                tabs[i].Tag = i == tab;
                tabs[i].Invalidate();
            }
        }

        void ShowHelp(string topic)
        {
            ShowTab(4);
            help.Open(topic);
        }

        void ShowSoundLevel() { soundLabel.Text = "Volume " + soundLevel.Value * 5 + "%"; }

        void SaveSound()
        {
            if (loading || Current.Kind != "sound") return;
            string file = argBox.Text.Trim().Trim('"');
            if (file != SoundTile.Parse(Current.Arg).File) soundTrim.Set(file, 0, 0);   // cuts belong to the file they were made in
            Current.Arg = new SoundTile { File = file, From = soundTrim.From, To = soundTrim.To, Volume = soundLevel.Value * 5, Again = SoundTile.AgainArgs[Math.Max(0, againBox.SelectedIndex)] }.ToString();
            Commit();
        }

        readonly AppActions app;
        public TilesForm(Config config, Action<int> changed, AppActions actions, CallAudio call = null)
        {
            app = actions;
            this.config = config;
            this.changed = changed;
            swapped = actions.TilesSwapped;
            submenuShown = actions.SubmenuShown;
            FormClosed += delegate { if (subOf >= 0) submenuShown(Place, -1); };
            List<DeckInfo> known = DeckChoices();
            deckId = actions.ChosenDeck() ?? (known.Count > 0 ? known[0].Id : null);
            profile = config.ProfileOf(deckId);
            pages = config.PagesCopy(profile);
            if (pages.Count == 0) pages.Add(StarterPage());

            Text = "HoboDeck";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(Wide, TabHeight + High);
            settings = new SettingsPage(config, actions);
            callPage = new CallPage(config, call ?? new CallAudio(config, null), () => changed(-1));
            actions.ShowHelp = ShowHelp;
            connections = new ConnectionsPage(config, actions);
            alertsPage = new AlertsPage(config, actions, () => pages);
            foreach (Panel p in new Panel[] { tiles, settings, callPage, connections, help, alertsPage }) p.SetBounds(0, TabHeight, Wide, High);
            string[] tabNames = { "Tiles", "Settings", "Call audio", "Connections", "Help", "Alerts" };
            int[] places = { 0, 2, 3, 4, 5, 1 };   // where each tab goes along the top
            for (int i = 0; i < tabs.Length; i++)
            {
                int tab = i;
                var b = new Button { Text = tabNames[i], FlatStyle = FlatStyle.Flat, Bounds = new Rectangle(8 + places[i] * 104, 2, 100, TabHeight - 4), Font = new Font("Segoe UI Semibold", 10f), Cursor = Cursors.Hand };
                b.FlatAppearance.BorderSize = 0;
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(236, 238, 255);
                b.Click += delegate { ShowTab(tab); };
                b.Paint += (s, e) => { if (true.Equals(b.Tag)) using (var line = new SolidBrush(Theme.Accent)) e.Graphics.FillRectangle(line, 10, b.Height - 3, b.Width - 20, 3); };
                tabs[i] = b;
            }
            tiles.Paint += DrawPanes;
            tiles.Paint += DrawRing;
            var tip = new ToolTip();

            deckBox.SetBounds(12, 12, Side - 24, 24);
            tip.SetToolTip(deckBox, "The deck whose pages these are");
            deckBox.DropDown += delegate { ListDecks(); };   // one may have been plugged in
            deckBox.SelectedIndexChanged += delegate {
                if (loading || deckBox.SelectedIndex < 0) return;
                app.ChooseDeck(deckIds[deckBox.SelectedIndex]);
                EditDeck(deckIds[deckBox.SelectedIndex]);
            };
            tiles.Controls.Add(deckBox);
            foreach (Button b in new[] { nameDeck, dropDeck })
            {
                b.FlatAppearance.BorderSize = 0;
                b.Font = new Font("Segoe MDL2 Assets", 10);
                b.BackColor = Color.White;
            }
            tip.SetToolTip(nameDeck, "Rename this deck");
            nameDeck.Click += delegate {
                string to = Ask(this, "Name for this deck:", config.ScreenOf(deckId).Name);
                if (to != null) RenameDeck(to);
            };
            tiles.Controls.Add(nameDeck);
            tip.SetToolTip(dropDeck, "Remove this deck");
            dropDeck.Click += delegate { AskRemoveDeck(); };
            tiles.Controls.Add(dropDeck);
            actions.EditDeck = EditDeck;
            ListDecks();
            discordBox.SetBounds(Mid + 222, CardTop + 6, 196, RowHigh - 12);
            tip.SetToolTip(discordBox, "Off leaves this page out on the deck. Your Discord tiles on other pages still work");
            discordBox.CheckedChanged += delegate {
                if (loading || !OnDiscord) return;
                pages[pageIndex].Hidden = !discordBox.Checked;
                Commit();
                ListPages();
                ShowUnder();
            };
            tiles.Controls.Add(discordBox);
            for (int i = 0; i < extraBoxes.Length; i++)
            {
                CheckBox box = extraBoxes[i];
                string what = TilePage.Extras[i];
                box.SetBounds(Mid + (i % 2 == 0 ? 14 : 222), CardTop + (1 + i / 2) * RowHigh + 6, 196, RowHigh - 12);
                box.CheckedChanged += delegate {
                    if (loading || !OnDiscord) return;
                    pages[pageIndex].Show(what, box.Checked);
                    Commit();
                };
                tiles.Controls.Add(box);
            }
            tip.SetToolTip(extraBoxes[0], "Mutes you in Discord. Shown during a call, while there is a free square");
            tip.SetToolTip(extraBoxes[1], "Turns everyone down. Without it, or without a free square, Whisper is in the deck's top bar");
            tip.SetToolTip(extraBoxes[2], "The game being played, while there is one");
            tip.SetToolTip(extraBoxes[3], "Whichever music app or browser is playing, while there is a free square");
            startBox.SetBounds(Mid + 14, CardTop + 6, 404, RowHigh - 12);
            tip.SetToolTip(startBox, "The page the deck shows when HoboDeck starts or the deck is plugged in");
            startBox.CheckedChanged += delegate {
                if (loading) return;
                for (int i = 0; i < pages.Count; i++) pages[i].First = startBox.Checked && i == pageIndex;
                Commit();
                bool off = !startBox.Checked;
                ShowStart();
                if (off && startBox.Checked) usedBy.Text = "The deck has to start somewhere. Turn this on for another page instead.";
            };
            tiles.Controls.Add(startBox);
            pageTitle.SetBounds(Mid, CardTop - 24, 432, 20);
            tiles.Controls.Add(pageTitle);

            pageList.SetBounds(6, 48, Side - 12, 380);
            pageList.SelectedIndexChanged += delegate { if (!loading && pageList.SelectedIndex >= 0) SelectPage(pageList.SelectedIndex); };
            pageList.DrawItem += (s, e) => {
                if (e.Index < 0) return;
                bool target = e.Index == dropPage, chosen = (e.State & DrawItemState.Selected) != 0;
                e.Graphics.FillRectangle(Brushes.White, e.Bounds);
                Rectangle r = e.Bounds;
                r.Inflate(-2, -2);
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                if (target || chosen)
                    using (var fill = new SolidBrush(target ? Theme.Accent : Color.FromArgb(228, 231, 255)))
                    using (System.Drawing.Drawing2D.GraphicsPath p = Theme.Round(r, 6)) e.Graphics.FillPath(fill, p);
                bool start = e.Index < pages.Count && IsStart(e.Index);
                TextRenderer.DrawText(e.Graphics, (target ? "\u2192 " : "") + pageList.Items[e.Index], e.Font, new Rectangle(r.X + 8, r.Y, r.Width - (start ? 32 : 12), r.Height), target ? Color.White : Theme.Ink,
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                if (start) TextRenderer.DrawText(e.Graphics, "\u2605", e.Font, new Rectangle(r.Right - 24, r.Y, 20, r.Height), target ? Color.White : Theme.Accent, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            };
            tiles.Controls.Add(pageList);
            Button add = Theme.Symbol("E710", "Add a page", tip), rename = Theme.Symbol("E70F", "Rename this page", tip), remove = Theme.Symbol("E74D", "Delete this page", tip);
            up = Theme.Symbol("E74A", "Move this page up", tip);
            down = Theme.Symbol("E74B", "Move this page down", tip);
            tools.AddRange(new[] { add, rename, up, down, remove });
            Button openFile = SideButton("Open...", "Add a ready-made page for an app, or the pages in a file", null, tip), save = SideButton("Save...", "Save this page to share it, or back up all of them", null, tip);
            save.Click += delegate {
                var menu = new ContextMenuStrip();
                menu.Items.Add("This page...", null, delegate { SavePages(false); });
                menu.Items.Add("All of this deck's pages, as a backup...", null, delegate { SavePages(true); });
                menu.Show(save, new Point(0, 0), ToolStripDropDownDirection.AboveRight);   // the button is at the bottom of the window
            };
            openFile.Click += delegate {
                var menu = new ContextMenuStrip();
                menu.Items.Add("Ready-made pages...", null, delegate { AddReadyPages(); });
                menu.Items.Add("From a file...", null, delegate { OpenPages(); });
                menu.Show(openFile, new Point(0, 0), ToolStripDropDownDirection.AboveRight);
            };
            files.AddRange(new[] { openFile, save });
            add.Click += delegate {
                string name = Ask("Name of the new page:", "Page " + (pages.Count + 1));
                if (name == null) return;
                var p = new TilePage { Name = name };
                p.Normalise();
                pages.Add(p);
                Commit();
                ShowPages(pages.Count - 1);
            };
            rename.Click += delegate {
                string name = Ask("New name for this page:", pages[pageIndex].Name);
                if (name == null) return;
                string was = "go|" + pages[pageIndex].Name;
                pages[pageIndex].Name = name;
                // Tiles that go to this page follow its new name, unless another page still has the old one.
                if (!pages.Exists(p => "go|" + p.Name == was))
                    foreach (TilePage p in pages) p.Has(t => { if (t.Kind == "page" && t.Arg == was) t.Arg = "go|" + name; return false; });
                Commit();
                if (!pages.Exists(p => "go|" + p.Name == was)) config.PageRenamed(profile, was, "go|" + name);
                ShowPages(pageIndex);
            };
            remove.Click += delegate {
                if (MessageBox.Show(this, "Delete the page \"" + pages[pageIndex].Name + "\" and its tiles?" + (DeckChoices().Count > 1 ? "\n\nOther decks keep theirs." : ""), "HoboDeck", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
                RemovePage();
            };
            tiles.Controls.Add(liveLabel);
            liveBox.SetBounds(Mid + 144, CardTop + 3 * RowHigh + 9, 276, 24);
            tip.SetToolTip(liveBox, "The page fills itself from a list as it changes. Tiles you put on the page keep their squares, and the rest are for the list");
            liveBox.DropDown += delegate { ListLive(); };   // a pack may have been added
            liveBox.SelectedIndexChanged += delegate {
                if (loading || OnDiscord) return;
                pages[pageIndex].Live = liveIds[liveBox.SelectedIndex];
                Commit();
                ShowUse();
                DrawSquares();
            };
            tiles.Controls.Add(liveBox);
            tiles.Controls.Add(gamesLabel);
            gamesBox.SetBounds(Mid + 144, CardTop + RowHigh + 10, 210, 24);
            gamesBox.TextChanged += delegate {
                if (loading) return;
                pages[pageIndex].Games = gamesBox.Text.Trim();
                onlyOpen.Enabled = pages[pageIndex].Games != "";
                Commit();
            };
            onlyOpen.SetBounds(Mid + 14, CardTop + 2 * RowHigh + 6, 404, RowHigh - 12);
            tip.SetToolTip(onlyOpen, "Turning the page on the deck skips this one until one of its apps or games is open");
            onlyOpen.CheckedChanged += delegate {
                if (loading) return;
                pages[pageIndex].OnlyOpen = onlyOpen.Checked;
                Commit();
            };
            tiles.Controls.Add(onlyOpen);
            tiles.Controls.Add(gamesBox);
            addGame.SetBounds(Mid + 360, CardTop + RowHigh + 9, 60, 26);
            addGame.Click += delegate {
                string game = CurrentGame == null ? null : CurrentGame();
                List<KeyValuePair<string, string>> open = AppWindows.Open();
                if (game != null && !open.Exists(o => string.Equals(o.Key, game, StringComparison.OrdinalIgnoreCase))) open.Insert(0, new KeyValuePair<string, string>(game, "the game being played"));
                var menu = new ContextMenuStrip();
                Action<string> addApp = exe => {
                    if (pages[pageIndex].Plays(exe)) return;
                    gamesBox.Text = gamesBox.Text.Trim() == "" ? exe : gamesBox.Text.Trim().TrimEnd(',') + ", " + exe;
                };
                foreach (KeyValuePair<string, string> o in open)
                {
                    string exe = o.Key, title = o.Value.Length > 40 ? o.Value.Substring(0, 39) + "..." : o.Value;
                    menu.Items.Add((exe + "   " + title).Replace("&", "&&"), null, delegate { addApp(exe); });
                }
                if (open.Count == 0) menu.Items.Add("No apps are open").Enabled = false;
                var steam = new ToolStripMenuItem("Steam games");
                try { foreach (SteamGame g in Steam.Read()) { string name = Steam.PageName(g); steam.DropDownItems.Add(g.Name.Replace("&", "&&"), null, delegate { addApp(name); }); } }
                catch (Exception e) { Log.Write("steam: " + e.Message); }
                var epic = new ToolStripMenuItem("Epic games");
                try { foreach (EpicGame g in Epic.Read()) { string name = Epic.PageName(g); epic.DropDownItems.Add(g.Name.Replace("&", "&&"), null, delegate { addApp(name); }); } }
                catch (Exception e) { Log.Write("epic: " + e.Message); }
                if (steam.DropDownItems.Count + epic.DropDownItems.Count > 0) menu.Items.Add(new ToolStripSeparator());
                if (steam.DropDownItems.Count > 0) menu.Items.Add(steam);
                if (epic.DropDownItems.Count > 0) menu.Items.Add(epic);
                menu.Show(addGame, new Point(0, addGame.Height));
            };
            tiles.Controls.Add(addGame);
            tip.SetToolTip(addGame, "Pick an open app or one of your Steam or Epic games");
            tip.SetToolTip(gamesBox, "Programs such as photoshop.exe or SnowRunner.exe, separated by commas. The deck shows this page while one is in front, or while its game is being played, then goes back.");
            up.Click += delegate { MovePage(-1); };
            down.Click += delegate { MovePage(1); };
            tiles.Controls.AddRange(tools.ToArray());
            tiles.Controls.AddRange(files.ToArray());

            tiles.Controls.Add(gridLabel);
            undo = Theme.Symbol("E7A7", "Undo (Ctrl+Z)", tip);
            redo = Theme.Symbol("E7A6", "Redo (Ctrl+Y)", tip);
            undo.SetBounds(Mid + 372, 6, 28, 28);
            redo.SetBounds(Mid + 404, 6, 28, 28);
            undo.Click += delegate { Undo(past, future); };
            redo.Click += delegate { Undo(future, past); };
            tiles.Controls.Add(undo);
            tiles.Controls.Add(redo);
            for (int i = 0; i < 6; i++)
            {
                int s = i;
                var b = new Button { FlatStyle = FlatStyle.Flat, Size = new Size(140, 118), Location = new Point(Mid + (i % 3) * 146, 40 + (i / 3) * 124) };
                b.FlatAppearance.BorderSize = 2;
                b.Click += delegate { ClickSquare(s); };
                b.MouseDown += (o, e) => { dragStart = e.Location; dragFrom = dropOn = -1; };
                b.MouseMove += (o, e) => DragSquare(s, e);
                b.MouseUp += (o, e) => DropSquare(e);
                squares[i] = b;
                tiles.Controls.Add(b);
            }
            usedBy.SetBounds(Mid, 290, 432, 34);
            tiles.Controls.Add(usedBy);
            addIcons.Left = Mid;
            addIcons.LinkClicked += delegate { AddIcons(); };
            tiles.Controls.Add(addIcons);
            sendPage.Click += delegate { ShowSendMenu(); };
            tip.SetToolTip(sendPage, "Copy or move this page to another deck");
            tiles.Controls.Add(sendPage);

            const int x = Editor + 16, w = Wide - Editor - 32;
            kindLabel.Location = new Point(x - 3, 17);
            tiles.Controls.Add(kindLabel);
            for (int i = 0; i < 5; i++)
            {
                bool hold = i == 1 || i == 4, two = i == 4;
                int then = i < 2 || i == 4 ? 0 : i - 1;
                var b = new Button { FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand };
                b.FlatAppearance.BorderColor = Theme.Border;
                b.Click += delegate { if (holding != hold || part != then || doubled != two) { holding = hold; doubled = two; part = then; SelectSquare(slot, true); } };
                modes[i] = b;
                tiles.Controls.Add(b);
            }
            kindBox.SetBounds(x, 48, w, 24);
            kindBox.Words = i => TileKinds.Words(kinds[i]);
            kindBox.SelectedIndexChanged += delegate { if (!loading) KindChanged(); };
            tiles.Controls.Add(kindBox);
            tiles.Controls.Add(nameLabel);
            labelBox.SetBounds(x, 137, w, 24);
            labelBox.MaxLength = 24;
            labelBox.TextChanged += delegate { if (!loading) { Current.Label = labelBox.Text; Commit(); } };
            tiles.Controls.Add(labelBox);
            argLabel.Location = new Point(x, 172);
            tiles.Controls.Add(argLabel);
            // Sits at the right of the caption row, in front of it, so a long caption never covers it.
            examples.AutoSize = true;
            examples.Location = new Point(x + w - examples.PreferredWidth, 172);
            examples.LinkClicked += delegate { ShowExamples(); };
            tiles.Controls.Add(examples);
            argBox.SetBounds(x, 195, w, 24);
            argBox.TextChanged += delegate { if (!loading && Current.Kind == "pack") { Current.Arg = Packs.Typed(Current.Arg, argBox.Text); Commit(); } if (!loading && (Current.Kind == "open" || Current.Kind == "ping" || Current.Kind == "script" || Current.Kind == "countdown")) { Current.Arg = argBox.Text.Trim(); Commit(); } if (!loading && Current.Kind == "twitch") { Current.Arg = "say|" + argBox.Text; Commit(); } if (!loading && Current.Kind == "server") { Current.Arg = GameServers.Typed(argBox.Text, Current.Arg); Commit(); } if (!loading && Current.Kind == "smart") { Current.Arg = Smart.What(Current.Arg) + "|" + argBox.Text.Trim(); Commit(); hint.Text = SmartHint(Current); loading = true; ListChoices(Current); loading = false; } SaveSound(); };
            argBox.KeyDown += RecordShortcut;
            tiles.Controls.Add(argBox);
            foreach (string n in TileKinds.MediaNames) mediaBox.Items.Add(n);
            mediaBox.SetBounds(x, 195, w, 24);
            mediaBox.SelectedIndexChanged += delegate {
                if (loading || mediaBox.SelectedIndex < 0) return;
                Current.Arg = TileKinds.Media[mediaBox.SelectedIndex];
                Commit();
            };
            tiles.Controls.Add(mediaBox);
            screenBox.SetBounds(x, 195, w, 24);
            screenBox.SelectedIndexChanged += delegate {
                if (loading || screenBox.SelectedIndex < 0) return;
                Current.Arg = screenArgs[screenBox.SelectedIndex];
                Commit();
            };
            tiles.Controls.Add(screenBox);
            fanBox.SetBounds(x, 195, w, 24);
            fanBox.SelectedIndexChanged += delegate {
                if (loading || fanBox.SelectedIndex < 0 || fanArgs[fanBox.SelectedIndex] == "") return;
                Current.Arg = fanArgs[fanBox.SelectedIndex];
                Commit();
            };
            tiles.Controls.Add(fanBox);
            choiceBox.SetBounds(x, 195, w, 24);
            // OBS may have opened, or gained a scene, since the list was made.
            choiceBox.DropDown += delegate {
                if (Current.Kind != "obs" && Current.Kind != "ha" && Current.Kind != "light" && Current.Kind != "pack" && Current.Kind != "smart" && Current.Kind != "server") return;
                loading = true;
                ListChoices(Current);
                loading = false;
            };
            choiceBox.SelectedIndexChanged += delegate {
                if (loading || choiceBox.SelectedIndex < 0) return;
                Current.Arg = choiceArgs[choiceBox.SelectedIndex];
                if (Current.Kind == "twitch" || Current.Kind == "light" || Current.Kind == "pack" || Current.Kind == "steam" || Current.Kind == "epic" || Current.Kind == "smart" || Current.Kind == "server" || Current.Kind == "gamedata") { loading = true; ShowArg(); loading = false; }   // a message or game has a box of its own
                Commit();
            };
            tiles.Controls.Add(choiceBox);
            pickGame.SetBounds(x, 225, w, 24);
            pickGame.SelectedIndexChanged += delegate {
                if (loading || pickGame.SelectedIndex < 0) return;
                TileDef t = Current;
                t.Arg = pickArgs[pickGame.SelectedIndex];
                // A tile that plays a game closes it when held, unless holding does something else.
                string id = t.Kind == "epic" ? Epic.IdIn(t.Arg) : Steam.IdIn(t.Arg);
                bool ours = t.Kind != "light" && (t.Hold == null || t.Hold.Kind == "" || ((t.Hold.Kind == "steam" || t.Hold.Kind == "epic") && (t.Hold.Arg ?? "").Split('|')[0] == "close"));
                if (!holding && part == 0 && t.Arg.StartsWith("game|") && id != null && ours) t.Hold = new TileDef { Kind = t.Kind, Arg = "close" + t.Arg.Substring(4), Colour = 0, Icon = "auto" };
                loading = true;
                ShowArg();   // the other choices keep this game
                loading = false;
                Commit();
            };
            tiles.Controls.Add(pickGame);
            findPlace.SetBounds(x, 225, 126, 27);
            findPlace.Click += delegate { FindPlace(); };
            tiles.Controls.Add(findPlace);
            fahrenheit.SetBounds(x + 140, 225, w - 140, 27);
            fahrenheit.CheckedChanged += delegate { if (!loading && Current.Kind == "weather") SetPlace(Current.Arg); };
            tiles.Controls.Add(fahrenheit);
            closeBox.SetBounds(x, 223, w, 26);
            closeBox.CheckedChanged += delegate {
                if (loading) return;
                Current.Arg = Submenu.Shape(Current.Arg) + (closeBox.Checked ? "|close" : "");
                ListChoices(Current);
                Commit();
            };
            tiles.Controls.Add(closeBox);
            editSub.SetBounds(x, 252, w, 27);
            editSub.Click += delegate { OpenSub(); };
            tiles.Controls.Add(editSub);
            autoBox.SetBounds(x, 290, w, 26);
            autoBox.CheckedChanged += delegate { if (loading) return; At(slot).Auto = autoBox.Checked; Commit(); hint.Text = SmartHint(At(slot)); ArrangeEditor(); };
            tiles.Controls.Add(autoBox);
            flipBox.SetBounds(x, 320, w, 26);
            flipBox.CheckedChanged += delegate { if (loading) return; Current.Flip = flipBox.Checked; Commit(); };
            tiles.Controls.Add(flipBox);
            presetBox.Items.Add("Or pick a common shortcut...");
            foreach (string[] p in TileKinds.KeyPresets) presetBox.Items.Add(p[0] + "  (" + p[1] + ")");
            presetBox.SetBounds(x, 225, w, 24);
            presetBox.SelectedIndexChanged += delegate {
                if (loading || presetBox.SelectedIndex <= 0) return;
                string[] p = TileKinds.KeyPresets[presetBox.SelectedIndex - 1];
                Current.Arg = p[1];
                // A blank label, or one from another preset, takes this one's.
                if (string.IsNullOrWhiteSpace(Current.Label) || Array.Exists(TileKinds.KeyPresets, q => q[2] == Current.Label)) Current.Label = p[2];
                loading = true;
                argBox.Text = p[1];
                labelBox.Text = Current.Label;
                loading = false;
                Commit();
            };
            tiles.Controls.Add(presetBox);
            stepsBox.SetBounds(x, 195, w, 100);
            stepsBox.TextChanged += delegate {
                if (loading) return;
                Current.Arg = stepsBox.Text.Replace("\r", "");
                Commit();
                ShowStepsProblem();
            };
            tiles.Controls.Add(stepsBox);
            record.SetBounds(x, 303, 126, 27);
            record.Click += delegate { RecordKeys(); };
            tiles.Controls.Add(record);
            addOpenApp.SetBounds(x, 303, 146, 27);
            addOpenApp.Click += delegate {
                var menu = new ContextMenuStrip();
                foreach (string[] a in SecondScreen.OpenApps())
                {
                    string adds = a[2], title = a[1].Length > 40 ? a[1].Substring(0, 39) + "..." : a[1];
                    menu.Items.Add((a[0] + "   " + title).Replace("&", "&&"), null, delegate { AddLine(adds); });
                }
                if (menu.Items.Count == 0) menu.Items.Add("No apps are open").Enabled = false;
                menu.Show(addOpenApp, new Point(0, addOpenApp.Height));
            };
            tiles.Controls.Add(addOpenApp);
            addFile.SetBounds(x + 154, 303, 110, 27);
            addFile.Click += delegate {
                using (var d = new OpenFileDialog { Title = "Choose what to show", Filter = "Pictures and programs|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.exe;*.lnk|All files|*.*" })
                    if (d.ShowDialog(this) == DialogResult.OK) AddLine(d.FileName);
            };
            tiles.Controls.Add(addFile);
            pickApp.SetBounds(x, 255, 146, 27);
            pickApp.Click += delegate {
                var menu = new ContextMenuStrip();
                foreach (KeyValuePair<string, string> o in AppWindows.Open())
                {
                    string exe = o.Key, title = o.Value.Length > 40 ? o.Value.Substring(0, 39) + "..." : o.Value;
                    menu.Items.Add((exe + "   " + title).Replace("&", "&&"), null, delegate { argBox.Text = exe; });
                }
                if (menu.Items.Count == 0) menu.Items.Add("No apps are open").Enabled = false;
                menu.Show(pickApp, new Point(0, pickApp.Height));
            };
            tiles.Controls.Add(pickApp);
            outBox.SetBounds(x, 195, w, 100);
            outBox.ItemCheck += (s, e) => {
                if (loading) return;
                // ItemCheck fires before the box changes, so build the list with the new state.
                var ids = new List<string>();
                for (int i = 0; i < outIds.Count; i++)
                    if (i == e.Index ? e.NewValue == CheckState.Checked : outBox.GetItemChecked(i)) ids.Add(outIds[i]);
                Current.Arg = string.Join("\n", ids);
                Commit();
            };
            tiles.Controls.Add(outBox);
            browse.Location = new Point(x, 225);
            soundLabel.SetBounds(x, 258, 92, 26);
            tiles.Controls.Add(soundLabel);
            soundLevel.SetBounds(x + 90, 258, w - 86, 30);
            soundLevel.ValueChanged += delegate { ShowSoundLevel(); SaveSound(); };
            tiles.Controls.Add(soundLevel);
            soundTrim.SetBounds(x, 292, w, 64);
            soundTrim.Changed = SaveSound;
            tiles.Controls.Add(soundTrim);
            foreach (string n in SoundTile.AgainNames) againBox.Items.Add(n);
            againBox.SetBounds(x, 364, w, 24);
            againBox.SelectedIndexChanged += delegate { SaveSound(); };
            tiles.Controls.Add(againBox);
            testSound.SetBounds(x + 82, 225, 66, 27);
            testSound.Click += delegate {
                string arg = Current.Arg;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate {
                    string problem;
                    try { problem = SoundBoard.Tap("test", arg); }
                    catch (Exception e) { problem = e.Message; }
                    if (problem != null) try { BeginInvoke((Action)delegate { hint.Text = problem + ". Check the file and try again."; }); } catch (InvalidOperationException) { }
                });
            };
            tiles.Controls.Add(testSound);
            browse.Click += delegate {
                if (Current.Kind == "sound")
                {
                    using (var d = new OpenFileDialog { Title = "Choose a sound", Filter = SoundBoard.Filter })
                        if (d.ShowDialog(this) == DialogResult.OK) argBox.Text = d.FileName;
                    return;
                }
                using (var d = new OpenFileDialog { Title = "Choose what the tile opens", Filter = "Programs|*.exe;*.lnk;*.bat;*.cmd|All files|*.*" })
                    if (d.ShowDialog(this) == DialogResult.OK) argBox.Text = d.FileName;
            };
            tiles.Controls.Add(browse);
            getDriver.Location = new Point(x, 225);
            getDriver.Click += delegate { CpuTemp.OpenDriverPage(); };
            tiles.Controls.Add(getDriver);
            setUpData.SetBounds(x, 225, 146, 27);
            setUpData.Click += delegate { if (app.Services != null) using (var f = new GameDataSetup(app.Services.Data)) f.ShowDialog(this); };
            tiles.Controls.Add(setUpData);
            // After installing PawnIO in the browser, coming back here updates the hint and hides the button.
            Activated += delegate { if (Current.Kind == "ctemp" || Current.Kind == "fan") { loading = true; ShowArg(); loading = false; } };
            hint.SetBounds(x, 304, w, 110);
            tiles.Controls.Add(hint);
            hint.TextChanged += delegate { ArrangeEditor(); };   // it may need more room
            tiles.Controls.Add(colourLabel);
            colourBox.DrawMode = DrawMode.OwnerDrawFixed;
            foreach (string n in TileKinds.ColourNames) colourBox.Items.Add(n);
            colourBox.DrawItem += (s, e) => {
                e.DrawBackground();
                if (e.Index < 0) return;
                using (var brush = new SolidBrush(Swatches[e.Index])) e.Graphics.FillRectangle(brush, e.Bounds.X + 3, e.Bounds.Y + 3, 18, e.Bounds.Height - 6);
                TextRenderer.DrawText(e.Graphics, TileKinds.ColourNames[e.Index], e.Font, new Point(e.Bounds.X + 26, e.Bounds.Y + 1), e.ForeColor);
            };
            colourBox.SetBounds(x, 447, w / 2 - 4, 24);
            tiles.Controls.Add(iconLabel);
            iconButton.SetBounds(x + w / 2 + 4, 446, w / 2 - 4, 26);
            iconButton.Click += delegate {
                using (var p = new IconPicker(Current.Icon == "auto" ? Icons.For(Current) : Current.Icon))
                {
                    if (p.ShowDialog(this) != DialogResult.OK) return;
                    Current.Icon = p.Chosen;
                    ShowTileIcon();
                    Commit();
                }
                // The notification about new firmware is easy to miss, and without it a picture looks as if it has not worked.
                if (Pictures.Is(Current.Icon) && TooOldForPictures(deckId) && MessageBox.Show(this, "This deck needs new firmware before a picture can fill a tile. Until then it shows a small one.\n\nUpdate the deck now? "
                    + "It takes under a minute, and it keeps your tiles.", "HoboDeck", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) app.UpdateDeck(deckId);
            };
            tiles.Controls.Add(iconButton);
            colourBox.SelectedIndexChanged += delegate { if (!loading && colourBox.SelectedIndex >= 0) { Current.Colour = colourBox.SelectedIndex; Commit(); } };
            tiles.Controls.Add(colourBox);

            var about = new LinkLabel { Text = "Help with this tile (F1)", AutoSize = true, Location = new Point(x - 3, High - 32) };
            about.LinkClicked += delegate { ShowHelp(Help.For(Current.Kind)); };
            tiles.Controls.Add(about);
            var form = this.Controls;
            foreach (Control c in new Control[] { argLabel, examples, argBox, mediaBox, screenBox, fanBox, choiceBox, pickGame, setUpData, findPlace, fahrenheit, closeBox, editSub, autoBox, flipBox, presetBox, stepsBox, record, addOpenApp, addFile, pickApp, outBox, browse, soundLabel, soundLevel, soundTrim, againBox, testSound, getDriver })
                settingAt[c] = c.Top;
            foreach (Control c in tiles.Controls) if (c is Label) c.BackColor = Color.Transparent;   // the panes behind are painted

            Commit();
            ShowPages(0);
            // Captions behind everything, the link in front of its caption: the box below then keeps its top border.
            examples.SendToBack();
            argLabel.SendToBack();
            form.AddRange(tabs);
            form.Add(tiles);
            form.Add(settings);
            form.Add(callPage);
            form.Add(connections);
            form.Add(alertsPage);
            form.Add(help);
            Theme.Apply(this, "HoboDeck", "Set up your deck's tiles and settings");
            ShowTab(0);
        }

        // The Tiles tab: the pages on the left, the squares and the page's own settings in the middle, and on the right
        // the chosen square's, of which only the ones that kind of tile uses are shown.
        const int Side = 204, Mid = 216, Editor = 660, CardTop = 354, RowHigh = 44;
        readonly List<Button> tools = new List<Button>(), files = new List<Button>();
        Button up, down;
        readonly Label pageTitle = new Label { Font = new Font("Segoe UI Semibold", 10f), AutoEllipsis = true, UseMnemonic = false };
        readonly LinkLabel addIcons = new LinkLabel { Text = "Give this page's tiles their usual icons", AutoSize = true };
        readonly Label kindLabel = new Label { Text = "What this square does", AutoSize = true };
        readonly Label nameLabel = new Label { Text = "Label (blank for the usual one)", AutoSize = true };
        readonly Label colourLabel = new Label { Text = "Colour", AutoSize = true }, iconLabel = new Label { Text = "Icon", AutoSize = true };
        readonly Dictionary<Control, int> settingAt = new Dictionary<Control, int>();   // where each was put, before the unused ones closed up
        readonly HashSet<Control> wanted = new HashSet<Control>();
        readonly Label gamesLabel = new Label { Text = "Show with these apps", AutoSize = true };

        static Button SideButton(string text, string says, Action action, ToolTip tip)
        {
            var b = new Button { Text = text };
            tip.SetToolTip(b, says);
            if (action != null) b.Click += delegate { action(); };
            return b;
        }

        // Visible reads back false while the window or tab is not on screen, so what is wanted is kept as well.
        void Show(bool on, params Control[] which)
        {
            foreach (Control c in which)
            {
                c.Visible = on;
                if (on) wanted.Add(c); else wanted.Remove(c);
            }
        }

        // The left pane, from the bottom up. Choosing or sending to a deck only appears when there is more than one.
        void ArrangeSide(bool several, bool others)
        {
            int y = High - 12;
            deckBox.Visible = several;
            // Only one that is not connected can go, as it would come straight back.
            dropDeck.Visible = several && deckId != null && !app.Decks().Exists(d => d.Id == deckId);
            nameDeck.Visible = several && deckId != null;
            int right = Side - 12;
            if (dropDeck.Visible) dropDeck.SetBounds(right -= 28, 10, 28, 28);
            if (nameDeck.Visible) nameDeck.SetBounds(right -= 28, 10, 28, 28);
            deckBox.Width = right - 12 - (nameDeck.Visible ? 4 : 0);
            deckBox.DropDownWidth = Side + 40;   // the names are cut short in the box
            sendPage.Visible = others;
            if (others) { sendPage.SetBounds(12, y - 28, Side - 24, 28); y -= 34; }
            for (int i = 0; i < files.Count; i++) files[i].SetBounds(12 + i * 92, y - 28, 88, 28);
            y -= 38;
            for (int i = 0; i < tools.Count; i++) tools[i].SetBounds(12 + i * 36, y - 30, 34, 30);
            y -= 38;
            int top = several ? 46 : 10;
            pageList.SetBounds(6, top, Side - 12, y - top);
        }

        // The right pane: closes the gaps left by settings this kind of tile does not have.
        void ArrangeEditor()
        {
            if (settingAt.Count == 0) return;
            int y = kindBox.Bottom + 14, first = int.MaxValue, last = y;
            foreach (Control c in settingAt.Keys) if (wanted.Contains(c)) first = Math.Min(first, settingAt[c]);
            foreach (Control c in settingAt.Keys)
                if (wanted.Contains(c))
                {
                    c.Top = y + settingAt[c] - first;
                    last = Math.Max(last, c.Bottom + 8);
                }
            y = last;
            hint.SetBounds(hint.Left, y, hint.Width, TextRenderer.MeasureText(hint.Text, hint.Font, new Size(hint.Width - 6, 0), TextFormatFlags.WordBreak).Height + 4);
            y = hint.Bottom + 14;
            nameLabel.Location = new Point(labelBox.Left - 3, y);
            labelBox.Top = y + 21;
            y = labelBox.Bottom + 12;
            colourLabel.Location = new Point(colourBox.Left - 3, y);
            iconLabel.Location = new Point(iconButton.Left - 3, y);
            colourBox.Top = y + 21;
            iconButton.Top = y + 20;
            tiles.Invalidate();
        }

        void DrawPanes(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.FillRectangle(Brushes.White, 0, 0, Side, High);
            g.FillRectangle(Brushes.White, Editor, 0, Wide - Editor, High);
            using (var line = new Pen(Theme.Border))
            {
                g.DrawLine(line, Side, 0, Side, High);
                g.DrawLine(line, Editor, 0, Editor, High);
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (System.Drawing.Drawing2D.GraphicsPath p = Theme.Round(new Rectangle(Mid, CardTop, 432, RowHigh * CardRows), 8))
                {
                    g.FillPath(Brushes.White, p);
                    g.DrawPath(line, p);
                }
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.Default;
                for (int i = 1; i < CardRows; i++) g.DrawLine(line, Mid + 1, CardTop + i * RowHigh, Mid + 431, CardTop + i * RowHigh);
            }
        }

        const int CardRows = 4;

        // The deck starts on the page marked for it, else on the first it shows.
        bool IsStart(int i)
        {
            int marked = pages.FindIndex(p => p.First && !p.Hidden);
            return i == (marked >= 0 ? marked : pages.FindIndex(p => !p.Hidden));
        }

        void ShowStart()
        {
            bool was = loading;
            loading = true;
            startBox.Checked = pageIndex < pages.Count && IsStart(pageIndex);
            loading = was;
            pageList.Invalidate();
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            return base.ProcessDialogKey(keyData);
        }

        readonly Label liveLabel = new Label { Text = "Fill empty squares", AutoSize = true };
        readonly ComboBox liveBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Fill empty squares with" };
        readonly List<string> liveIds = new List<string>();

        void ListLive()
        {
            bool was = loading;
            loading = true;
            string now = pages[pageIndex].Live;
            liveBox.Items.Clear();
            liveIds.Clear();
            if (app.Services != null) foreach (KeyValuePair<string, string> s in app.Services.Live.Sources()) { liveIds.Add(s.Key); liveBox.Items.Add(s.Value); }
            if (!liveIds.Contains(now)) { liveIds.Add(now); liveBox.Items.Add(LiveName(now)); }
            liveBox.SelectedIndex = liveIds.IndexOf(now);
            loading = was;
        }

        string LiveName(string source) { return source == "" ? "Nothing" : app.Services == null ? source : app.Services.Live.NameOf(source); }

        readonly TextBox gamesBox = new TextBox();
        readonly CheckBox onlyOpen = new Switch { Text = "Skip this page unless one of them is open" };
        readonly Button addGame = new Button { Text = "Add..." };

        // The program of the game HoboDeck sees now, such as SnowRunner.exe, or null.
        public Func<string> CurrentGame;

        readonly LinkLabel examples = new LinkLabel { Text = "Examples..." };

        void ShowExamples()
        {
            string[][] list = TileKinds.Examples(Current.Kind);
            if (list == null) return;
            var menu = new ContextMenuStrip();
            foreach (string[] e in list)
            {
                string[] example = e;
                menu.Items.Add(example[0], null, delegate { UseExample(example, list); });
            }
            menu.Show(examples, new Point(0, examples.Height));
        }

        void UseExample(string[] example, string[][] list)
        {
            TileDef t = Current;
            bool blank = t.Kind == "smart" ? !t.Sub.Exists(p => p.Kind != "") : string.IsNullOrWhiteSpace(t.Arg);
            if (!blank && t.Arg != example[1] && !Array.Exists(list, e => e[1] == t.Arg)
                && MessageBox.Show(this, t.Kind == "smart" ? "Replace this smart tile's settings with the example?" : "Replace what is in this square's box with the example?", "HoboDeck", MessageBoxButtons.OKCancel) != DialogResult.OK)
                return;
            t.Arg = example[1];
            if (t.Kind == "smart") t.Sub = Smart.Example(Array.IndexOf(list, example));
            // A blank label, or one from another example, takes this one's.
            if (string.IsNullOrWhiteSpace(t.Label) || Array.Exists(list, e => e[2] == t.Label)) t.Label = example[2];
            loading = true;
            labelBox.Text = t.Label;
            ShowArg();
            loading = false;
            Commit();
            ShowStepsProblem();
        }

        // The tile being edited, or what holding it does, or what a smart one does.
        TileDef Current
        {
            get
            {
                TileDef t = At(slot);
                if (part > 0) return t.Sub[part - 1];
                if (!holding) return t;
                return doubled ? t.Double ?? (t.Double = new TileDef()) : t.Hold ?? (t.Hold = new TileDef());
            }
        }

        bool holding;                        // or double tapping
        int part;                            // a smart tile's Then (1) or Otherwise (2) is being edited
        string[] kinds = TileKinds.Sorted;   // the ones in the list now
        bool doubled;                        // while holding is set: what a double tap does, not a hold
        readonly Button[] modes = new Button[5];   // tapped or If, held, Then, Otherwise, double tap
        readonly Button iconButton = new Button { ImageAlign = ContentAlignment.MiddleLeft };
        readonly Button findPlace = new Button { Text = "Find place" };
        readonly CheckBox fahrenheit = new Switch { Text = "Fahrenheit" };

        internal const int DoubleSince = 21;   // the first firmware with double tap
        internal bool TooOldForDouble(string id) { return app.Decks().Exists(d => d.Id == id && d.Firmware > 0 && d.Firmware < DoubleSince); }
        internal bool TooOldForPictures(string id) { return app.Decks().Exists(d => d.Id == id && d.Firmware > 0 && d.Firmware < Pictures.Since); }

        void ShowTileIcon()
        {
            string spec = Icons.Resolve(Current);
            bool can = !holding && part == 0 && TileKinds.CanHold(Current);   // volume tiles have no room for one
            iconButton.Enabled = can;
            iconButton.Image = can ? Icons.Small(spec, false) : null;
            iconButton.Text = !can || iconButton.Image == null ? "None" : Current.Icon == "auto" ? "     Usual" : Pictures.Is(spec) ? "     Fills tile" : "     Chosen";
        }

        void AddIcons()
        {
            foreach (TileDef t in pages[pageIndex].Tiles)
            {
                if (t.Icon == "") t.Icon = "auto";
                if (t.Kind == "submenu" && t.Sub != null) foreach (TileDef s in t.Sub) if (s.Icon == "") s.Icon = "auto";
            }
            Commit();
            SelectSquare(slot);
        }

        static string FileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '-');
            return name;
        }

        static string Listed(List<TileDef> tiles)
        {
            List<string> names = tiles.ConvertAll(t => "  " + TileKinds.Label(t) + ": " + (t.Arg.Length > 70 ? t.Arg.Substring(0, 70) + "..." : t.Arg).Replace("\r", "").Replace("\n", ", "));
            if (names.Count > 8) { int more = names.Count - 7; names.RemoveRange(7, more); names.Add("  and " + more + " more"); }
            return string.Join("\n", names);
        }

        void SavePages(bool all)
        {
            List<TilePage> which = all ? pages : new List<TilePage> { pages[pageIndex] };
            bool leaveOut = false;
            List<TileDef> secret = PageFile.PrivateTiles(which);
            if (secret.Count > 0)
            {
                DialogResult r = MessageBox.Show(this, "These tiles' settings will be in the file as you typed them, and may hold passwords, tokens or private addresses:\n\n" + string.Join("\n", secret.ConvertAll(t => "  " + TileKinds.Label(t))) +
                    "\n\nLeave those settings out? Choose Yes if anyone else will have the file.", "HoboDeck", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, all ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1);
                if (r == DialogResult.Cancel) return;
                leaveOut = r == DialogResult.Yes;
            }
            using (var d = new SaveFileDialog { Title = all ? "Back up this deck's pages" : "Save this page", Filter = PageFile.Filter, FileName = all ? "HoboDeck pages " + DateTime.Now.ToString("yyyy-MM-dd") : FileName(pages[pageIndex].Name), DefaultExt = "hobodeck" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { PageFile.Save(d.FileName, which, leaveOut); }
                catch (Exception e) { Log.Write("save pages: " + e.Message); MessageBox.Show(this, "The file could not be saved:\n\n" + e.Message, "HoboDeck"); }
            }
        }

        void OpenPages()
        {
            List<TilePage> got;
            using (var d = new OpenFileDialog { Title = "Open HoboDeck pages", Filter = PageFile.Filter })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { got = PageFile.Open(d.FileName); }
                catch (Exception e) { Log.Write("open pages: " + e.Message); MessageBox.Show(this, "That is not a HoboDeck page file.", "HoboDeck"); return; }
            }
            List<TileDef> acts = PageFile.ActingTiles(got);
            if (acts.Count > 0 && MessageBox.Show(this, "Tiles in this file open programs, press keys or send web requests when tapped:\n\n" + Listed(acts) + "\n\nOnly add pages from someone you trust. Add them?",
                                                  "HoboDeck", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            List<TileDef> alone = PageFile.SelfActing(got);
            if (alone.Count > 0 && MessageBox.Show(this, "These tiles are set to act by themselves, without a tap:\n\n" + Listed(alone) + "\n\nLet them? Choose No to have them wait for a tap.",
                                                   "HoboDeck", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) foreach (TileDef t in alone) t.Auto = false;
            DialogResult how = got.Count == 1 ? DialogResult.No : MessageBox.Show(this, "This file has " + got.Count + " pages: " + string.Join(", ", got.ConvertAll(p => p.Name)) +
                                                  ".\n\nPut them in place of the pages this deck has now? Choose No to add them after those.", "HoboDeck", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (how == DialogResult.Cancel) return;
            UsePages(got, how == DialogResult.Yes);
        }

        void AddReadyPages()
        {
            List<TilePage> got;
            string pack, id = null, address;
            using (var f = new ReadyPages()) { if (f.ShowDialog(this) != DialogResult.OK) return; got = f.Chosen; pack = f.Pack; }
            TilePage had = got.ConvertAll(p => ReadyPage.Before(pages, p)).Find(p => p != null);
            UsePages(got, false);
            if (had != null) MessageBox.Show(this, "Added. Your page " + had.Name + " already shows with this app, so it still comes up instead of the new one. To change that, clear its Show with these apps box, or move the new page above it.", "HoboDeck");
            if (pack != null) Packs.Locate(pack, out id, out address);
            if (id != null && app.Services != null && !config.Packs.Exists(p => p.Id == id)) using (var f = new PacksSetup(config, app.Services.Packs, pack)) f.ShowDialog(this);
        }

        void UsePages(List<TilePage> got, bool replace)
        {
            // There is always one Discord page. A file's takes its place only if that is what the file is for.
            TilePage its = got.Find(p => p.Discord);
            got.RemoveAll(p => p.Discord);
            int have = pages.FindIndex(p => p.Discord);
            if (its != null && have >= 0 && (replace || got.Count == 0))
            {
                if (!replace) its.First = pages[have].First;
                pages[have] = its;
            }
            if (got.Count == 0)
            {
                if (its != null && have < 0) MessageBox.Show(this, "This file only has a Discord page. Set up Discord on the Connections tab first, then open it again.", "HoboDeck");
                Commit();
                ShowPages(Math.Max(0, have));
                return;
            }
            if (replace && have >= 0) got.Insert(0, pages[have]);
            int first = replace ? 0 : pages.Count;
            if (replace) pages = got; else PageFile.Add(pages, got);
            pageIndex = first;
            subOf = -1;
            holding = false;
            part = 0;
            slot = 0;
            Commit();
            ShowPages(first);
        }

        void SetPlace(string arg)
        {
            string[] p = (arg ?? "").Split('|');
            if (p.Length < 3) return;
            Current.Arg = p[0] + "|" + p[1] + "|" + p[2] + (fahrenheit.Checked ? "|f" : "");
            Commit();
        }

        void FindPlace()
        {
            string name = argBox.Text.Trim();
            if (name == "") { hint.Text = "Type the name of a town first."; return; }
            TileDef tile = Current;
            findPlace.Enabled = false;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate {
                List<KeyValuePair<string, string>> found = null;
                string why = null;
                try { found = Weather.Find(name); }
                catch (Exception e) { why = Http.Why(e); Log.Write("find place: " + why); }
                try
                {
                    BeginInvoke((Action)delegate {
                        findPlace.Enabled = true;
                        if (Current != tile || tile.Kind != "weather") return;   // another square has been chosen meanwhile
                        if (found == null) { hint.Text = "The weather service could not be reached (" + why.ToLowerInvariant() + ")."; return; }
                        if (found.Count == 0) { hint.Text = "No place called that was found."; return; }
                        var menu = new ContextMenuStrip();
                        foreach (KeyValuePair<string, string> f in found)
                        {
                            string to = f.Value;
                            menu.Items.Add(f.Key.Replace("&", "&&"), null, delegate {
                                if (Current != tile) return;
                                SetPlace(to);
                                loading = true;
                                ShowArg();
                                loading = false;
                            });
                        }
                        menu.Show(findPlace, new Point(0, findPlace.Height));
                    });
                }
                catch (InvalidOperationException) { }   // the window has closed
            });
        }

        List<int> SubSlots { get { return Submenu.Slots(subOf, pages[pageIndex].Tiles[subOf].Arg, false); } }

        // Can be edited now: any square of a page, or the ones a submenu covers.
        bool Inside(int s) { return subOf < 0 ? !OnDiscord || s == TilePage.Own : SubSlots.Contains(s); }

        TileDef At(int s)
        {
            TilePage p = pages[pageIndex];
            return subOf >= 0 && Inside(s) ? p.Tiles[subOf].Sub[SubSlots.IndexOf(s)] : p.Tiles[s];
        }

        // As the deck names it.
        string IdOf(int s) { return subOf < 0 ? "p" + Place + "s" + s : "p" + Place + "s" + subOf + "k" + SubSlots.IndexOf(s); }

        void ClickSquare(int s)
        {
            if (Inside(s)) { SelectSquare(s); return; }
            if (OnDiscord)
            {
                if (subOf < 0) return;   // the call's own squares
                s = TilePage.Own;
            }
            // The button that opened the submenu closes it, as on the deck; so does any square outside it.
            subOf = -1;
            submenuShown(Place, -1);
            SelectSquare(s);
        }

        void OpenSub()
        {
            if (subOf >= 0 || Current.Kind != "submenu") return;
            Current.Normalise();
            subOf = slot;
            submenuShown(Place, subOf);
            SelectSquare(SubSlots[0]);
        }

        // Follows Discord being set up, which gives every deck a page for it.
        public void ShowDiscord()
        {
            if (!config.DiscordReady || pages.Exists(p => p.Discord)) { ShowUnder(); return; }
            TilePage its = config.PagesCopy(profile).Find(p => p.Discord);
            if (its == null) return;
            if (subOf >= 0) submenuShown(Place, -1);
            subOf = -1;
            pages.Insert(0, its);
            pageIndex = 0;
            before = null;   // there is no undoing it
            Commit();
            ShowPages(0);
        }

        // What is under the squares: a page's settings, which for the Discord page are different ones.
        void ShowUnder()
        {
            bool was = loading, on = OnDiscord;
            loading = true;
            TilePage p = pages[pageIndex];
            discordBox.Visible = on;
            discordBox.Checked = !p.Hidden;
            for (int i = 0; i < extraBoxes.Length; i++) { extraBoxes[i].Visible = on; extraBoxes[i].Checked = p.Shows(TilePage.Extras[i]); }
            onlyOpen.Visible = liveBox.Visible = liveLabel.Visible = !on;
            liveLabel.Location = new Point(Mid + 11, CardTop + 3 * RowHigh + 14);
            if (!on) ListLive();
            startBox.Width = on ? 196 : 404;
            startBox.Enabled = !p.Hidden;
            int y = CardTop + (on ? 3 : 1) * RowHigh;
            gamesLabel.Location = new Point(Mid + 11, y + 14);
            gamesBox.Top = y + 10;
            addGame.Top = y + 9;
            addIcons.Top = CardTop + CardRows * RowHigh + 10;
            tools[1].Enabled = tools[4].Enabled = !on;
            loading = was;
            ShowUse();
            ShowStart();
            tiles.Invalidate();
        }

        public static TilePage StarterPage()
        {
            var p = new TilePage { Name = "PC" };
            foreach (string k in new[] { "cpu", "gpu", "screenshot", "ram", "vram", "mic" })
                p.Tiles.Add(new TileDef { Kind = k, Colour = TileKinds.DefaultColour(k), Icon = "auto" });
            return p;
        }

        readonly ComboBox deckBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Deck" };
        readonly List<string> deckIds = new List<string>();
        readonly Label usedBy = new Label { ForeColor = SystemColors.GrayText };

        // This page's place among every deck's, which its tiles' ids are made from.
        int Place { get { return config.PlaceOf(profile, pageIndex); } }

        // The decks plugged in, then others seen before, whose pages can be changed ready for next time.
        List<DeckInfo> DeckChoices()
        {
            List<DeckInfo> all = app.Decks();
            foreach (DeckInfo d in config.KnownDecks())
                if (!all.Exists(x => x.Id == d.Id)) all.Add(new DeckInfo { Id = d.Id, Name = (string.IsNullOrWhiteSpace(d.Name) ? "Deck" : d.Name) + " (not plugged in)" });
            return all;
        }

        void ListDecks()
        {
            bool was = loading;
            loading = true;
            List<DeckInfo> all = DeckChoices();
            deckBox.Items.Clear();
            deckIds.Clear();
            foreach (DeckInfo d in all) { deckBox.Items.Add(d.Name); deckIds.Add(d.Id); }
            // The first deck ever may have been plugged in since; it took the pages being edited.
            if (deckId == null && all.Count > 0 && config.ProfileOf(all[0].Id) == profile) deckId = all[0].Id;
            if (all.Count == 0) { deckBox.Items.Add("No deck found yet"); deckIds.Add(null); }
            deckBox.SelectedIndex = Math.Max(0, deckIds.IndexOf(deckId));
            loading = was;
            ArrangeSide(all.Count > 1, all.Exists(d => config.ProfileOf(d.Id) != profile));
        }

        readonly Button dropDeck = new Button { Text = "\uE74D", FlatStyle = FlatStyle.Flat, AccessibleName = "Remove this deck" };

        readonly Button nameDeck = new Button { Text = "\uE70F", FlatStyle = FlatStyle.Flat, AccessibleName = "Rename this deck" };

        internal void RenameDeck(string to)
        {
            config.RenameDeck(deckId, to);
            ListDecks();
        }

        void AskRemoveDeck()
        {
            int n = pages.Count;
            if (MessageBox.Show(this, "Remove this deck from HoboDeck?\n\nIts " + (n == 1 ? "page" : n + " pages") + " and settings will be deleted, which cannot be undone. Your other decks are not affected.\n\n"
                    + "To keep its pages, click No, then Save... to put them in a file.", "HoboDeck", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes) RemoveDeck();
        }

        internal void RemoveDeck()
        {
            if (app.Decks().Exists(d => d.Id == deckId)) { ListDecks(); return; }   // plugged in since
            if (subOf >= 0) { submenuShown(Place, -1); subOf = -1; }
            if (!config.RemoveDeck(deckId)) return;
            string next = DeckChoices()[0].Id;
            app.ChooseDeck(next);
            EditDeck(next);
        }

        readonly Button sendPage = new Button { Text = "Copy or move..." };

        void ShowSendMenu()
        {
            // One too old to say which it is shares another's pages, so there is nothing to send it.
            List<DeckInfo> others = DeckChoices().FindAll(d => config.ProfileOf(d.Id) != profile);
            var menu = new ContextMenuStrip();
            foreach (bool move in OnDiscord ? new[] { false } : new[] { false, true })
            {
                if (move && others.Count > 0) menu.Items.Add(new ToolStripSeparator());
                foreach (DeckInfo d in others)
                {
                    DeckInfo to = d;
                    bool moving = move;
                    menu.Items.Add(((move ? "Move to " : "Copy to ") + d.Name).Replace("&", "&&"), null, delegate { SendPage(to, moving); });
                }
            }
            if (others.Count == 0) menu.Items.Add("Plug in another deck first").Enabled = false;
            menu.Show(sendPage, new Point(0, 0), ToolStripDropDownDirection.AboveRight);
        }

        // The other deck has a Discord page already, so it only takes on this one's settings and square.
        void SendDiscord(DeckInfo to, string target)
        {
            List<TilePage> theirs = config.PagesCopy(target);
            int at = theirs.FindIndex(p => p.Discord);
            if (at < 0) return;
            TilePage copy = pages[pageIndex].Copy();
            copy.First = theirs[at].First;
            theirs[at] = copy;
            config.SetPages(target, theirs);
            changed(config.PlaceOf(target, at));
            usedBy.Text = "The Discord page of " + to.Name + " is now set up like this one.";
        }

        // Puts this page after another deck's own, and shows it there.
        internal void SendPage(DeckInfo to, bool move)
        {
            string target = config.ProfileOf(to.Id), name = pages[pageIndex].Name;
            if (target == profile) return;
            if (OnDiscord) { SendDiscord(to, target); return; }
            List<TilePage> theirs = config.PagesCopy(target);
            PageFile.Add(theirs, new List<TilePage> { pages[pageIndex].Copy() });
            config.SetPages(target, theirs);
            if (move) RemovePage();
            changed(config.PlaceOf(target, theirs.Count - 1));
            string now = theirs[theirs.Count - 1].Name;
            usedBy.Text = "\"" + name + "\" was " + (move ? "moved" : "copied") + " to " + to.Name + (now == name ? "." : " as \"" + now + "\", as it already has a page of that name.");
        }

        void RemovePage()
        {
            if (subOf >= 0) { submenuShown(Place, -1); subOf = -1; }
            pages.RemoveAt(pageIndex);
            if (!pages.Exists(p => !p.Hidden)) { var p = new TilePage(); p.Normalise(); pages.Add(p); }
            pageIndex = Math.Min(pageIndex, pages.Count - 1);   // the last page may have gone
            Commit();
            ShowPages(pageIndex);
        }

        void ShowUse()
        {
            bool here = app.Decks().Exists(d => d.Id == deckId);
            usedBy.Text = here || deckId == null ? OnDiscord ? "Your call fills this page by itself, people first. The last square is yours: give it any tile, or a submenu full of them." : pages[pageIndex].Live == Live.Script ? "Your scripts fill the empty squares: HoboDeck --tile \"Name\" \"Value\" --page \"" + pages[pageIndex].Name + "\". Tiles you add keep theirs."
                                                 : pages[pageIndex].Live != "" ? "The empty squares fill themselves. Tiles you add keep their squares, and the list has the rest." : "Drag a square onto another to swap them, or onto a page's name to move it there. In portrait they run two to a row."
                                                 : "This deck is not plugged in, so it will show your changes when it next is.";
        }

        void EditDeck(string id)
        {
            string now = config.ProfileOf(id);
            if (id == deckId && now == profile) return;
            if (subOf >= 0) submenuShown(Place, -1);
            deckId = id;
            profile = now;
            before = null;   // undo is for the deck on show
            pages = config.PagesCopy(profile);
            pageIndex = slot = 0;
            subOf = -1;
            holding = false;
            part = 0;
            if (pages.Count == 0) { var p = new TilePage { Name = "Page 1" }; p.Normalise(); pages.Add(p); }
            Commit();
            ListDecks();
            ShowPages(0);
        }

        void ShowPages(int select)
        {
            pageIndex = Math.Max(0, Math.Min(select, pages.Count - 1));
            ListPages();
            SelectPage(pageIndex);
        }

        void ListPages()
        {
            bool was = loading;
            loading = true;
            pageList.Items.Clear();
            foreach (TilePage p in pages) pageList.Items.Add(p.Hidden ? p.Name + " (hidden)" : p.Name);
            pageList.SelectedIndex = pageIndex;
            loading = was;
        }

        void SelectPage(int index)
        {
            pageIndex = index;
            subOf = -1;
            holding = false;
            part = 0;
            if (OnDiscord) slot = TilePage.Own;
            submenuShown(Place, -1);
            loading = true;
            gamesBox.Text = pages[index].Games ?? "";
            onlyOpen.Checked = pages[index].OnlyOpen;
            onlyOpen.Enabled = gamesBox.Text.Trim() != "";
            loading = false;
            pageTitle.Text = pages[index].Name;
            up.Enabled = index > 0;
            down.Enabled = index < pages.Count - 1;
            ShowUnder();
            changed(Place);
            DrawSquares();
            SelectSquare(slot);
        }

        void MovePage(int by)
        {
            int to = pageIndex + by;
            if (to < 0 || to >= pages.Count) return;
            TilePage p = pages[pageIndex];
            pages.RemoveAt(pageIndex);
            pages.Insert(to, p);
            Commit();
            ShowPages(to);
        }

        void DragSquare(int from, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !Inside(from) || At(from).Kind == "") return;
            Size slack = SystemInformation.DragSize;
            if (dragFrom < 0 && Math.Abs(e.X - dragStart.X) < slack.Width && Math.Abs(e.Y - dragStart.Y) < slack.Height) return;
            dragFrom = from;
            Point at = new Point(squares[from].Left + e.X, squares[from].Top + e.Y);
            int over = Array.FindIndex(squares, b => b.Bounds.Contains(at));
            if (over >= 0 && !Inside(over)) over = -1;
            int page = over >= 0 ? -1 : PageAt(at);
            bool full = page >= 0 && RoomOn(page, from) < 0;
            if (full) { usedBy.Text = "\"" + pages[page].Name + "\" is full. Empty one of its squares first."; page = -1; }
            squares[from].Cursor = over < 0 && page < 0 ? Cursors.No : Cursors.SizeAll;
            if (page != dropPage)
            {
                dropPage = page;
                pageList.Invalidate();
            }
            if (over == dropOn) return;
            dropOn = over;
            DrawSquares();
        }

        // The other page whose name is here in the list, or -1.
        int PageAt(Point at)
        {
            if (!pageList.Bounds.Contains(at)) return -1;
            Point p = new Point(at.X - pageList.Left, at.Y - pageList.Top);
            for (int i = pageList.TopIndex; i < pages.Count; i++) if (pageList.GetItemRectangle(i).Contains(p)) return i == pageIndex ? -1 : i;
            return -1;
        }

        // The square a tile would take on another page: the same one if that is empty, otherwise the first that is, or -1.
        int RoomOn(int page, int like)
        {
            List<TileDef> t = pages[page].Tiles;
            if (pages[page].Discord) return t[TilePage.Own].Kind == "" ? TilePage.Own : -1;
            return t[like].Kind == "" ? like : t.FindIndex(x => x.Kind == "");
        }

        void TileToPage(int from, int page)
        {
            int to = RoomOn(page, from);
            if (to < 0) { DrawSquares(); return; }
            TileDef moved = At(from);
            string was = IdOf(from);
            if (subOf < 0) pages[pageIndex].Tiles[from] = new TileDef();
            else pages[pageIndex].Tiles[subOf].Sub[SubSlots.IndexOf(from)] = new TileDef();
            pages[page].Tiles[to] = moved;
            swapped(was, "p" + config.PlaceOf(profile, page) + "s" + to);
            holding = false;
            part = 0;
            Commit();
            SelectSquare(from);
            usedBy.Text = "\"" + TileKinds.Label(moved) + "\" was moved to the page \"" + pages[page].Name + "\".";
        }

        void DropSquare(MouseEventArgs e)
        {
            int from = dragFrom, to = dropOn, page = dropPage;
            dragFrom = dropOn = dropPage = -1;
            pageList.Invalidate();
            if (from < 0) return;
            squares[from].Cursor = Cursors.Default;
            if (e.Button == MouseButtons.Left && to >= 0 && to != from) SwapSquares(from, to);
            else if (e.Button == MouseButtons.Left && page >= 0) TileToPage(from, page);
            else DrawSquares();
        }

        void SwapSquares(int from, int to)
        {
            List<TileDef> t = subOf < 0 ? pages[pageIndex].Tiles : pages[pageIndex].Tiles[subOf].Sub;
            int a = subOf < 0 ? from : SubSlots.IndexOf(from), b = subOf < 0 ? to : SubSlots.IndexOf(to);
            TileDef moved = t[a];
            t[a] = t[b];
            t[b] = moved;
            swapped(IdOf(from), IdOf(to));
            Commit();
            SelectSquare(to);
        }

        void DrawSquares()
        {
            string menu = subOf < 0 ? "" : TileKinds.Label(pages[pageIndex].Tiles[subOf]);
            if (menu.Length > 14) menu = menu.Substring(0, 13) + "...";
            int[] call = Tray.CallButtons(1, pages[pageIndex].Shows("game"), pages[pageIndex].Shows("mic"), pages[pageIndex].Shows("whisper"), pages[pageIndex].Shows("music"), pages[pageIndex].Tiles[TilePage.Own].Kind != "");
            gridLabel.Text = subOf < 0 ? "Changes go to the deck straight away" : "Buttons in \"" + menu + "\". Click it again to go back to the page";
            for (int i = 0; i < 6; i++)
            {
                TileDef t = At(i);
                bool empty = t.Kind == "";
                Button b = squares[i];
                if (OnDiscord && i != TilePage.Own && !Inside(i))
                {
                    // What the call puts there, more or less: it depends on who is in it.
                    int extra = Array.IndexOf(call, i);
                    b.Image = null;
                    b.BackgroundImage = null;
                    b.Text = new[] { "Mic", "Whisper", "Music", "Game" }.ElementAtOrDefault(extra) ?? "People in\nyour call";
                    b.AccessibleName = "Square " + (i + 1) + ": filled by the call, " + b.Text.Replace("\n", " ");
                    b.BackColor = Color.FromArgb(226, 228, 236);
                    b.ForeColor = SystemColors.GrayText;
                    b.FlatAppearance.BorderColor = Theme.Border;
                    b.FlatAppearance.BorderSize = 2;
                    continue;
                }
                string kind = TileKinds.Names[Array.IndexOf(TileKinds.All, t.Kind)].Split('(')[0].Trim();
                b.Image = empty ? plus : i == subOf || !TileKinds.CanHold(t) ? null : Icons.Small(Icons.Resolve(t), Inside(i));
                if (empty && subOf < 0 && pages[pageIndex].Live != "") b.Image = null;
                b.Text = empty ? subOf < 0 && pages[pageIndex].Live != "" ? "Filled by\n" + LiveName(pages[pageIndex].Live) : "" : TileKinds.Label(t) + (t.Hold != null && t.Hold.Kind != "" ? "\nHold: " + TileKinds.Label(t.Hold) : t.Double != null && t.Double.Kind != "" ? "\nTwice: " + TileKinds.Label(t.Double) : b.Image == null && kind != TileKinds.Label(t) ? "\n" + kind : "");
                b.AccessibleName = "Square " + (i + 1) + ": " + (empty ? "empty" : TileKinds.Label(t) + ", " + kind);
                b.TextImageRelation = TextImageRelation.ImageAboveText;
                Bitmap full = b.Image != null && Inside(i) && Pictures.Is(t.Icon) ? Icons.Full(t.Icon, b.Width, b.Height) : null;
                b.BackgroundImage = full;
                if (full != null) { b.Image = null; b.Text = ""; }
                b.BackColor = empty ? (i == slot ? Color.FromArgb(236, 238, 255) : Color.White) : i == slot ? Color.FromArgb(70, 74, 96) : Color.FromArgb(43, 45, 56);
                b.ForeColor = empty ? SystemColors.GrayText : Color.White;
                b.FlatAppearance.BorderColor = empty ? Theme.Border : Swatches[t.Colour % 6];
                b.FlatAppearance.BorderSize = 2;
                if (i == subOf)
                {
                    b.Text = TileKinds.Label(t) + "\n(click to go back)";
                    b.BackColor = Swatches[t.Colour % 6];   // lit, as on the deck
                }
                else if (!Inside(i))
                {
                    b.BackColor = Color.FromArgb(226, 228, 236);
                    b.ForeColor = SystemColors.GrayText;
                    b.FlatAppearance.BorderColor = Theme.Border;
                }
            }
            addIcons.Visible = pages[pageIndex].Tiles.Exists(t => t.Kind != "" && t.Icon == "" && TileKinds.CanHold(t) && Icons.For(t) != "");
            tiles.Invalidate();
        }

        static readonly Bitmap plus = Icons.Draw("g:E710", 20, Color.FromArgb(150, 155, 172));

        // A ring around the chosen square, drawn on the window behind it, so it shows whatever the tile's colour.
        void DrawRing(object sender, PaintEventArgs e)
        {
            int on = dropOn >= 0 ? dropOn : slot;   // while dragging, where the tile would land
            if (on < 0 || on >= squares.Length || squares[on] == null) return;
            Rectangle r = squares[on].Bounds;
            r.Inflate(3, 3);   // in the 6 pixels between the squares, clear of both
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var pen = new Pen(Theme.Accent, 2)) e.Graphics.DrawRectangle(pen, r);
        }

        void SelectSquare(int s, bool keepMode = false)
        {
            // Holding needs something to hold; volume tiles mute when held.
            slot = s;
            bool can = TileKinds.CanHold(At(s));
            holding = keepMode && holding && can;
            doubled &= holding;
            bool smart = At(s).Kind == "smart";
            if (smart) At(s).Normalise();
            part = keepMode && smart && !holding ? part : 0;
            kindLabel.Visible = !can;
            int all = kindBox.Width, left = kindBox.Left;
            foreach (int i in new[] { 0, 2, 3, 1, 4 })
            {
                bool shown = smart || i < 2 || i == 4;
                modes[i].Visible = can && shown;
                int wide = !smart ? (i == 0 ? 98 : i == 1 ? 86 : all - 184) : i == 0 ? 34 : i == 2 ? 46 : i == 3 ? 76 : i == 1 ? 50 : all - 206;
                modes[i].Text = i == 0 ? (smart ? "If" : "When tapped") : i == 1 ? (smart ? "Held" : "When held") : i == 4 ? (smart ? "Double" : "Double tap") : i == 2 ? "Then" : "Otherwise";
                modes[i].SetBounds(left, 12, wide, 28);
                if (shown) left += wide;
            }
            for (int i = 0; i < 5; i++)
            {
                bool on = i == 1 || i == 4 ? holding && doubled == (i == 4) : !holding && part == (i == 0 ? 0 : i - 1);
                modes[i].BackColor = on ? Theme.Accent : Color.White;
                modes[i].ForeColor = on ? Color.White : Theme.Ink;
            }
            loading = true;
            TileDef t = Current;
            string[] list = holding || part > 0 ? TileKinds.SortedHold : TileKinds.Sorted;
            if (kinds != list || kindBox.Items.Count == 0)
            {
                kinds = list;
                kindBox.Items.Clear();
                foreach (string k in kinds) kindBox.Items.Add(k == "" && list == TileKinds.SortedHold ? "Nothing" : TileKinds.Name(k));
            }
            kindBox.SelectedIndex = Math.Max(0, Array.IndexOf(kinds, t.Kind));
            labelBox.Text = t.Label;
            colourBox.SelectedIndex = t.Colour % 6;
            ShowArg();
            loading = false;
            DrawSquares();
        }

        // The fans the PC reports now, with their speeds; one chosen earlier that is not found stays listed.
        void ListFans(string current)
        {
            fanBox.Items.Clear();
            fanArgs.Clear();
            string why;
            foreach (Fan f in Sensors.Fans(out why))
            {
                fanBox.Items.Add(f.Name + " - " + Math.Round(f.Rpm) + " rpm");
                fanArgs.Add(f.Id + "|" + f.Name);
            }
            if (!string.IsNullOrEmpty(current) && !fanArgs.Contains(current))
            {
                fanBox.Items.Add(TileKinds.Label(Current) + (why == null ? " (not found)" : ""));
                fanArgs.Add(current);
            }
            if (fanArgs.Count == 0) { fanBox.Items.Add(why == null ? "No fans found" : "Fans need: " + why.ToLowerInvariant()); fanArgs.Add(""); }
            int at = fanArgs.IndexOf(current ?? "");
            if (at < 0 && fanArgs[0] != "")
            {
                // A new fan tile starts on the first fan that is turning.
                at = 0;
                for (int i = 0; i < fanBox.Items.Count; i++) if (!fanBox.Items[i].ToString().EndsWith(" 0 rpm")) { at = i; break; }
                Current.Arg = fanArgs[at];
                Commit();
            }
            fanBox.SelectedIndex = Math.Max(0, at);
        }

        void ListChoices(TileDef t)
        {
            string[] names;
            if (TileKinds.IsMenu(t.Kind))
            {
                string after = Submenu.Closes(t.Arg) ? "|close" : "";
                names = Submenu.ShapeNames;
                choiceArgs = Array.ConvertAll(Submenu.Shapes, s => s + after);
            }
            else if (t.Kind == "page")
            {
                var to = new List<string> { "Next page", "Previous page" };
                var args = new List<string> { "", "prev" };
                if (config.DiscordIn(profile) || t.Arg == "discord") { to.Add("Discord"); args.Add("discord"); }
                foreach (TilePage p in pages) if (!p.Discord && !args.Contains("go|" + p.Name)) { to.Add("Page: " + p.Name); args.Add("go|" + p.Name); }
                if (!args.Contains(t.Arg ?? "")) { to.Add(TileKinds.DefaultLabel(t) + " (page not found)"); args.Add(t.Arg); }
                names = to.ToArray();
                choiceArgs = args.ToArray();
            }
            else if (t.Kind == "obs")
            {
                var does = new List<string>(Obs.ActionNames);
                var args = new List<string>(Obs.Actions);
                foreach (string s in app.ObsScenes()) { does.Add("Scene: " + s); args.Add("scene|" + s); }
                foreach (string s in app.ObsInputs()) { does.Add("Mute: " + s); args.Add("mute|" + s); }
                if (!args.Contains(t.Arg ?? "")) { does.Add((t.Arg.StartsWith("mute|") ? "Mute: " : "Scene: ") + TileKinds.DefaultLabel(t)); args.Add(t.Arg); }
                names = does.ToArray();
                choiceArgs = args.ToArray();
            }
            else if (t.Kind == "appvol")
            {
                var apps = new List<string> { "Whichever browser or music app plays" };
                var args = new List<string> { "" };
                try
                {
                    foreach (AppVolume a in Apps.List(Audio.Sessions())) { apps.Add(a.Name); args.Add(a.Exe + "|" + a.Name); }
                }
                catch (Exception e) { Log.Write("app volumes: " + e.Message); }
                // Matched by program, as an update can change an app's name.
                string exe = (t.Arg ?? "").Split('|')[0];
                int known = args.FindIndex(x => string.Equals(x.Split('|')[0], exe, StringComparison.OrdinalIgnoreCase));
                if (known >= 0) args[known] = t.Arg ?? "";
                else { apps.Add(TileKinds.DefaultLabel(t) + " (not running)"); args.Add(t.Arg); }
                names = apps.ToArray();
                choiceArgs = args.ToArray();
            }
            else if (t.Kind == "calendar") { names = new[] { "The next event", "The one after that", "The next, not all-day ones" }; choiceArgs = new[] { "", "2", "timed" }; }
            else if (t.Kind == "twitch")
            {
                // Showing a number is no use when holding.
                int skip = holding || part > 0 ? 2 : 0;
                names = new string[Twitch.Actions.Length - skip];
                choiceArgs = new string[names.Length];
                Array.Copy(Twitch.ActionNames, skip, names, 0, names.Length);
                Array.Copy(Twitch.Actions, skip, choiceArgs, 0, names.Length);
                if (t.Arg.StartsWith("say|")) choiceArgs[names.Length - 1] = t.Arg;   // with its message
            }
            else if (t.Kind == "ha")
            {
                var things = new List<string>();
                var args = new List<string>();
                if (app.Services != null)
                    foreach (HomeAssistant.Entity h in app.Services.Home.List)
                    {
                        string arg = h.Id + "|" + h.Name;
                        if ((holding || part > 0) && !HomeAssistant.Tappable(arg)) continue;
                        // Matched by id, as it may have been renamed.
                        args.Add(t.Arg.Split('|')[0] == h.Id ? t.Arg : arg);
                        things.Add(HomeAssistant.Title(h.Id, h.Name));
                    }
                if (!args.Contains(t.Arg))
                {
                    things.Insert(0, t.Arg != "" ? HomeAssistant.Title(t.Arg.Split('|')[0], TileKinds.DefaultLabel(t)) : things.Count > 0 ? "Choose..." : "Connect Home Assistant first");
                    args.Insert(0, t.Arg);
                }
                names = things.ToArray();
                choiceArgs = args.ToArray();
            }
            else if (t.Kind == "steam")
            {
                // Changing what it does keeps the game.
                string id = Steam.IdIn(t.Arg), rest = id == null ? "" : t.Arg.Substring(t.Arg.IndexOf('|'));
                var does = new List<string>();
                var args = new List<string>();
                for (int i = 0; i < Steam.Actions.Length; i++)
                {
                    if ((holding || part > 0) && !Steam.Tappable(Steam.Actions[i])) continue;   // showing a number is no use when holding
                    does.Add(Steam.ActionNames[i]);
                    args.Add(Steam.Actions[i] + (Steam.OneGame(Steam.Actions[i]) ? rest : ""));
                }
                names = does.ToArray();
                choiceArgs = args.ToArray();
                if (Steam.OneGame(t.Arg)) ListSteamGames(t.Arg);
            }
            else if (t.Kind == "epic")
            {
                string id = Epic.IdIn(t.Arg), rest = id == null ? "" : t.Arg.Substring(t.Arg.IndexOf('|'));
                names = Epic.ActionNames;
                choiceArgs = Array.ConvertAll(Epic.Actions, a => a + (Epic.OneGame(a) ? rest : ""));
                if (Epic.OneGame(t.Arg)) ListEpicGames(t.Arg);
            }
            else if (t.Kind == "light") { names = ListLights(t); ListLightActions(t); }
            else if (t.Kind == "pack") names = ListPacks(t);
            else if (t.Kind == "obshealth") { names = Obs.HealthNames; choiceArgs = Obs.HealthArgs; }
            else if (t.Kind == "fps") { names = Fps.Names; choiceArgs = Fps.Args; }
            else if (t.Kind == "dcall") { names = DiscordCall.Names; choiceArgs = DiscordCall.Args; }
            else if (t.Kind == "gamedata") { names = GameData.Names; choiceArgs = GameData.Args; }
            else if (t.Kind == "server") names = ListServers(t);
            else if (t.Kind == "smart") names = ListConditions(t);
            else if (t.Kind == "clock") { names = new[] { "24-hour (21:30)", "12-hour (9:30 PM)" }; choiceArgs = new[] { "", "12h" }; }
            else { names = new[] { "Download and upload", "Download only", "Upload only" }; choiceArgs = new[] { "", "down", "up" }; }
            choiceBox.Items.Clear();
            foreach (string n in names) choiceBox.Items.Add(n);
            choiceBox.SelectedIndex = Math.Max(0, Array.IndexOf(choiceArgs, t.Arg ?? ""));
            choiceBox.DropDownWidth = t.Kind == "server" ? 460 : t.Kind == "gamedata" || t.Kind == "pack" ? 400 : choiceBox.Width;   // these are long
        }

        // Each light with what this tile does to it, so choosing another keeps that.
        // The tile of a pack that this one is, or null.
        PackTile PackOf(TileDef t)
        {
            Pack p;
            string id;
            return t.Kind != "pack" || app.Services == null ? null : app.Services.Packs.Find(t.Arg, out p, out id);
        }

        string[] ListPacks(TileDef t)
        {
            var names = new List<string>();
            var args = new List<string>();
            string at = Packs.TileIn(t.Arg);
            if (app.Services != null)
                foreach (KeyValuePair<string, Pack> p in app.Services.Packs.All())
                    foreach (PackTile x in p.Value.Tiles)
                    {
                        names.Add(p.Value.Name + ": " + x.Name);
                        args.Add(p.Key + "#" + x.Id == at ? t.Arg : Packs.Setting(p.Key, x, ""));
                    }
            if (!args.Contains(t.Arg))
            {
                names.Insert(0, at != "" ? TileKinds.DefaultLabel(t) + " (not added)" : names.Count == 0 ? "Add one on the Connections tab" : "Choose a tile");
                args.Insert(0, t.Arg);
            }
            choiceArgs = args.ToArray();
            return names.ToArray();
        }

        string[] ListLights(TileDef t)
        {
            string action = Lights.ActionIn(t.Arg);
            var names = new List<string>();
            var args = new List<string>();
            if (app.Services != null)
                foreach (Lamp l in app.Services.Lights.List())
                {
                    names.Add(l.Name);
                    args.Add(l.Id == Lights.LampIn(t.Arg) ? t.Arg : Lights.Setting(l.Id, action, l.Name));
                }
            if (!args.Contains(t.Arg))
            {
                bool none = Lights.LampIn(t.Arg) == "";
                names.Insert(0, !none ? TileKinds.DefaultLabel(t) + " (not found)" : app.Services == null || app.Services.Lights.Boxes.Count == 0 ? "Set up on the Connections tab" : names.Count == 0 ? "Asking your lights..." : "Choose a light");
                args.Insert(0, t.Arg);
            }
            choiceArgs = args.ToArray();
            return names.ToArray();
        }

        void ListLightActions(TileDef t)
        {
            string[] p = (t.Arg ?? "").Split(new[] { '|' }, 3);
            if (p.Length < 3) return;
            pickArgs = Array.ConvertAll(Lights.Actions, a => Lights.Setting(p[0], a, p[2]));
            pickGame.Items.Clear();
            foreach (string n in Lights.ActionNames) pickGame.Items.Add(n);
            pickGame.SelectedIndex = Math.Max(0, Array.IndexOf(Lights.Actions, p[1]));
        }

        string[] ListConditions(TileDef t) { return Conditions(t.Arg, app, out choiceArgs); }

        // What can be looked at, for smart tiles and alerts, and the setting for each.
        internal static string[] Conditions(string arg, AppActions app, out string[] settings)
        {
            var t = new TileDef { Arg = arg };
            var names = new List<string>(Smart.Names);
            // Going from one that asks for an app to the other keeps the app.
            bool app1 = Smart.What(t.Arg) == "app" || Smart.What(t.Arg) == "front";
            var args = new List<string>(Array.ConvertAll(Smart.Args, a => Smart.Typed(a) && Smart.What(a) == Smart.What(t.Arg) ? t.Arg : app1 && (a == "app|" || a == "front|") ? a + Smart.Detail(t.Arg) : a));
            foreach (string s in app.ObsScenes()) { names.Add("OBS is showing: " + s); args.Add("scene|" + s); }
            if (app.Services != null)
                foreach (HomeAssistant.Entity h in app.Services.Home.List)
                {
                    if (!HomeAssistant.HasState(h.Id)) continue;
                    names.Add("On: " + HomeAssistant.Title(h.Id, h.Name));
                    args.Add(Smart.What(t.Arg) == "ha" && t.Arg.Split('|')[1] == h.Id ? t.Arg : "ha|" + h.Id + "|" + h.Name);
                }
            if (!args.Contains(t.Arg)) { names.Add((t.Arg.StartsWith("scene|") ? "OBS is showing: " : "On: ") + t.Arg.Substring(t.Arg.LastIndexOf('|') + 1)); args.Add(t.Arg); }
            settings = args.ToArray();
            return names.ToArray();
        }

        // The ones Steam remembers, once they have said what they are.
        string[] ListServers(TileDef t)
        {
            var names = new List<string>();
            var args = new List<string>();
            List<KnownServer> seen = GameServers.Seen(ServersSeen);
            if (seen != null)
                foreach (KnownServer s in seen)
                {
                    bool chosen = GameServers.AddressIn(t.Arg) == s.Address;
                    if (chosen && GameServers.Nameless(t.Arg)) { t.Arg = GameServers.Setting(s); Commit(); }
                    names.Add(GameServers.Line(s));
                    args.Add(chosen ? t.Arg : GameServers.Setting(s));
                }
            names.Insert(0, seen == null ? "Asking your servers..." : seen.Count == 0 ? "None found, so type an address below" : "Pick a server, or type an address below");
            args.Insert(0, args.Contains(t.Arg) ? "" : t.Arg);
            choiceArgs = args.ToArray();
            return names.ToArray();
        }

        void ServersSeen()
        {
            try
            {
                BeginInvoke((Action)delegate {
                    if (Current.Kind != "server") return;
                    bool was = loading;
                    loading = true;
                    ListChoices(Current);
                    loading = was;
                });
            }
            catch (InvalidOperationException) { }   // the window has closed
        }

        void ListSteamGames(string arg)
        {
            List<SteamGame> all;
            try { all = Steam.Read(); }
            catch (Exception e) { Log.Write("steam: " + e.Message); all = new List<SteamGame>(); }
            ListGames(arg, Steam.What(arg), Steam.IdIn(arg), Steam.Root == null ? "Steam was not found" : null, all.ConvertAll(g => new[] { g.Id, g.Name }));
        }

        void ListEpicGames(string arg)
        {
            List<EpicGame> all;
            try { all = Epic.Read(); }
            catch (Exception e) { Log.Write("epic: " + e.Message); all = new List<EpicGame>(); }
            ListGames(arg, Epic.What(arg), Epic.IdIn(arg), Epic.Root == null ? "Epic's launcher was not found" : null, all.ConvertAll(g => new[] { g.Id, g.Name }));
        }

        // Each game is its id and name.
        void ListGames(string arg, string what, string id, string missing, List<string[]> all)
        {
            var names = new List<string>();
            var args = new List<string>();
            if (what == "close" || id == null)
            {
                names.Add(what == "close" ? "Whichever is being played" : missing ?? (all.Count == 0 ? "No games are installed" : "Choose a game..."));
                args.Add(what);
            }
            foreach (string[] g in all)
            {
                names.Add(g[1]);
                args.Add(g[0] == id ? arg : what + "|" + g[0] + "|" + g[1]);
            }
            if (!args.Contains(arg)) { names.Add(arg.Split(new[] { '|' }, 3)[2 < arg.Split('|').Length ? 2 : 0] + " (not installed)"); args.Add(arg); }
            pickGame.Items.Clear();
            foreach (string n in names) pickGame.Items.Add(n);
            pickArgs = args.ToArray();
            pickGame.SelectedIndex = args.IndexOf(arg);
        }

        // Every output plugged in now, ticked if chosen; a chosen one that is unplugged stays chosen but unlisted.
        void ListOutputs(string arg)
        {
            outBox.Items.Clear();
            outIds.Clear();
            var chosen = new List<string>((arg ?? "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries));
            try
            {
                foreach (AudioOutputs.Device d in AudioOutputs.All())
                {
                    outIds.Add(d.Id);
                    outBox.Items.Add(d.Name, chosen.Contains(d.Id));
                }
            }
            catch (Exception e) { Log.Write("audio outputs: " + e.Message); }
        }

        // Says which macro line cannot be run, if any.
        void ShowStepsProblem()
        {
            TileDef t = Current;
            if (t.Kind != "macro" && t.Kind != "toggle") return;
            string bad = Macro.Problem(t.Arg);
            hint.Text = bad == null ? (t.Kind == "macro" ? Macro.Help : "Lit while on. Without a line of ---, the same steps run both ways.")
                                    : "Not understood: \"" + bad + "\". " + Macro.Help;
        }

        static string SmartHint(TileDef t)
        {
            string what = Smart.What(t.Arg);
            string first = what == "time" ? (Smart.Times(Smart.Detail(t.Arg)) == null ? "Not understood: write two times, such as 18:00-23:00. " : "From the first time up to the second, which can be the next morning. ")
                         : what == "app" || what == "front" ? "The app's program, such as obs64.exe. " : what == "obs" || what == "scene" ? "Connect OBS once with OBS setup on the Connections tab. "
                         : what == "call" || what == "dmic" ? "Needs Discord set up on the Connections tab. " : "";
            if (t.Auto) return first + "Does Then as soon as this becomes true, and Otherwise when it stops, while the deck is connected. Things with an on and an off are turned on by Then and off by Otherwise. A tap still works. It never goes live or closes a game by itself.";
            return first + "Checked each time you tap. Choose what happens under Then and Otherwise. The tile shows which of them a tap would do now, and is lit while the If is true.";
        }

        void AddLine(string line)
        {
            string now = stepsBox.Text.TrimEnd();
            stepsBox.Text = (now == "" ? "" : now + "\r\n") + line;
            stepsBox.SelectionStart = stepsBox.TextLength;
            stepsBox.ScrollToCaret();
        }

        // Adds what is pressed to the steps. A toggle's second recording is what turns it off.
        void RecordKeys()
        {
            TileDef t = Current;
            string now = (t.Arg ?? "").Trim('\n');
            bool off = t.Kind == "toggle" && now != "" && !("\n" + now).Contains("\n---");
            string about = "Switch to the app you want and do your keys there. They work as usual while they are recorded" + (off ? ", as the steps that turn this off" : "") + ". Mouse clicks are not recorded.\n\nDo not type passwords: the steps are saved as plain text.";
            using (var f = new RecordForm(about))
            {
                if (f.ShowDialog(this) != DialogResult.OK || f.Steps == "") return;
                stepsBox.Text = ((now == "" ? "" : now + "\n" + (off ? "---\n" : "")) + f.Steps).Replace("\n", "\r\n");
            }
            stepsBox.SelectionStart = stepsBox.TextLength;
            stepsBox.ScrollToCaret();
        }

        // Lists the monitors connected now; one chosen earlier that is unplugged stays listed.
        void ListScreens(string current)
        {
            screenBox.Items.Clear();
            screenArgs.Clear();
            screenBox.Items.Add("The screen with the window in front");
            screenArgs.Add("");
            screenBox.Items.Add("All screens together");
            screenArgs.Add("all");
            foreach (TileActions.Monitor m in TileActions.Monitors())
            {
                screenBox.Items.Add(m.Name);
                screenArgs.Add(m.Device);
            }
            if (!screenArgs.Contains(current ?? ""))
            {
                screenBox.Items.Add(current + " (not connected)");
                screenArgs.Add(current);
            }
            screenBox.SelectedIndex = screenArgs.IndexOf(current ?? "");
        }

        void KindChanged()
        {
            TileDef t = Current;
            string kind = kinds[kindBox.SelectedIndex];
            if (kind == t.Kind) return;
            if (TileKinds.IsMenu(kind) && subOf >= 0)
            {
                loading = true;
                kindBox.SelectedIndex = Array.IndexOf(kinds, t.Kind);
                loading = false;
                MessageBox.Show(this, "A submenu cannot go inside another one.", "HoboDeck");
                return;
            }
            t.Kind = kind;
            // A submenu's five buttons and a smart tile's two parts share a place, but are not each other's.
            if (t.Sub != null && ((kind == "smart" && t.Sub.Count != 2) || (kind == "submenu" && t.Sub.Count == 2))) t.Sub = null;
            t.Normalise();
            if (kind == "submenu" && OnDiscord && !t.Sub.Exists(x => x.Kind != "")) t.Sub = CallTiles();
            t.Arg = kind == "smart" ? Smart.Args[0] : kind == "dcall" ? "stream" : kind == "submenu" && OnDiscord ? "page" : kind == "media" ? TileKinds.Media[0] : kind == "countdown" ? "5:00" : kind == "submenu" ? "2x2" : kind == "callmenu" ? "page" : kind == "obs" ? "record" : kind == "gamedata" ? "speed" : kind == "twitch" ? (holding || part > 0 ? "clip" : "viewers") : kind == "steam" || kind == "epic" ? (holding ? "close" : "game") : "";
            if (kind == "audioout")
                try { t.Arg = string.Join("\n", AudioOutputs.All().ConvertAll(d => d.Id)); }   // every output, to start with
                catch (Exception e) { Log.Write("audio outputs: " + e.Message); }
            t.Colour = TileKinds.DefaultColour(kind);
            t.Icon = "auto";
            Commit();
            SelectSquare(slot, true);
            if (doubled && kind != "" && TooOldForDouble(deckId) && MessageBox.Show(this, "This deck needs new firmware before it can tell a double tap from two single ones.\n\nUpdate the deck now? "
                    + "It takes under a minute, and it keeps your tiles.", "HoboDeck", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) app.UpdateDeck(deckId);
        }

        // What a new submenu on the Discord page starts with.
        static List<TileDef> CallTiles()
        {
            Func<string, string, TileDef> make = (kind, arg) => new TileDef { Kind = kind, Arg = arg, Colour = TileKinds.DefaultColour(kind), Icon = "auto" };
            return new List<TileDef> { make("dmic", ""), make("whisper", ""), make("dcall", "stream"), make("dcall", "deafen"), make("dcall", "leave") };
        }

        string ScriptHint()
        {
            List<string> heard = app.Services == null ? new List<string>() : app.Services.Scripts.Heard();
            return "A script fills this in by running HoboDeck --tile with this name. Help with this tile shows how." + (heard.Count == 0 ? "" : " Names used so far: " + string.Join(", ", heard.GetRange(0, Math.Min(5, heard.Count))) + ".");
        }

        void ShowArg()
        {
            TileDef t = Current;
            bool keys = t.Kind == "keys", open = t.Kind == "open", ping = t.Kind == "ping" || t.Kind == "script", media = t.Kind == "media", shot = t.Kind == "screenshot";
            // Set once: Visible reads back false while the window is not yet on screen.
            bool showArgLabel = keys || open || ping || media || shot;
            Show(shot, screenBox);
            if (shot) ListScreens(t.Arg);
            bool fan = t.Kind == "fan";
            Show(fan, fanBox);
            showArgLabel |= fan;
            if (fan) ListFans(t.Arg);
            bool countdown = t.Kind == "countdown", choice = t.Kind == "clock" || t.Kind == "net" || t.Kind == "appvol" || t.Kind == "page" || t.Kind == "obs" || t.Kind == "calendar" || t.Kind == "ha" || t.Kind == "twitch" || t.Kind == "steam" || t.Kind == "epic" || t.Kind == "smart" || t.Kind == "server" || t.Kind == "fps" || t.Kind == "gamedata" || t.Kind == "obshealth" || t.Kind == "light" || t.Kind == "pack" || t.Kind == "dcall" || TileKinds.IsMenu(t.Kind);
            bool server = t.Kind == "server";
            Show(t.Kind == "gamedata", setUpData);
            bool typed = t.Kind == "smart" && Smart.Typed(t.Arg);
            Show(typed && Smart.What(t.Arg) != "time", pickApp);
            Show(t.Kind == "macro" || t.Kind == "toggle", record);
            Show(t.Kind == "monitor", addOpenApp, addFile);
            bool weather = t.Kind == "weather", say = t.Kind == "twitch" && t.Arg.StartsWith("say|");
            PackTile fromPack = PackOf(t);
            bool asks = fromPack != null && fromPack.Asks != "";
            Show(weather, findPlace, fahrenheit);
            Show((t.Kind == "steam" && Steam.OneGame(t.Arg)) || (t.Kind == "epic" && Epic.OneGame(t.Arg)) || (t.Kind == "light" && Lights.LampIn(t.Arg) != ""), pickGame);
            if (weather) fahrenheit.Checked = t.Arg.EndsWith("|f");
            Show(t.Kind == "submenu", closeBox, editSub);
            Show(t.Kind == "smart" && !holding && part == 0, autoBox);
            autoBox.Checked = t.Auto;
            Show(!holding && part > 0 && At(slot).Kind == "smart" && At(slot).Auto && Smart.Switches(t), flipBox);
            flipBox.Text = "By itself, turn it " + (part == 1 ? "off, not on" : "on, not off");
            flipBox.Checked = t.Flip;
            if (t.Kind == "submenu") closeBox.Checked = Submenu.Closes(t.Arg);
            bool steps = t.Kind == "macro" || t.Kind == "toggle" || t.Kind == "web" || t.Kind == "webhook" || t.Kind == "monitor", outputs = t.Kind == "audioout";
            bool sound = t.Kind == "sound";
            SoundTile clip = sound ? SoundTile.Parse(t.Arg) : null;
            Show(sound, soundLabel, soundLevel, soundTrim, againBox, testSound);
            if (sound) { soundLevel.Value = clip.Volume / 5; ShowSoundLevel(); soundTrim.Set(clip.File, clip.From, clip.To); againBox.SelectedIndex = Array.IndexOf(SoundTile.AgainArgs, clip.Again); }
            showArgLabel |= countdown || choice || steps || outputs || sound || weather;
            Show(showArgLabel, argLabel);
            Show(TileKinds.Examples(t.Kind) != null, examples);
            Show(choice, choiceBox);
            Show(steps, stepsBox);
            Show(outputs, outBox);
            if (choice) ListChoices(t);
            if (steps) stepsBox.Text = (t.Arg ?? "").Replace("\n", "\r\n");
            if (outputs) ListOutputs(t.Arg);
            Show(keys || open || ping || countdown || sound || weather || say || typed || server || asks, argBox);
            settingAt[argBox] = say || typed || server || asks ? 225 : 195;
            argBox.ReadOnly = keys;
            Show(keys, presetBox);
            if (keys)
            {
                int preset = Array.FindIndex(TileKinds.KeyPresets, p => p[1] == t.Arg);
                presetBox.SelectedIndex = preset + 1;
            }
            argBox.BackColor = SystemColors.Window;
            Show(open || sound, browse);
            Show((t.Kind == "ctemp" || t.Kind == "fan") && !CpuTemp.DriverInstalled, getDriver);
            Show(media, mediaBox);
            argLabel.Text = keys ? "Shortcut (click here, then press it)" : open ? "Program, file or address" : t.Kind == "script" ? "Name the script uses" : ping ? "Address to ping" : fan ? "Which fan" : shot ? "Which screen" : countdown ? "How long (such as 5:00, 90 or 10m)"
                         : t.Kind == "clock" ? "Format" : t.Kind == "appvol" ? "Which app" : t.Kind == "page" ? "Go to" : t.Kind == "obs" ? "Action, scene or source" : TileKinds.IsMenu(t.Kind) ? "Size, with this button" : t.Kind == "net" ? "Show" : t.Kind == "macro" ? "Steps" : t.Kind == "monitor" ? "What to show, one to a line"
                         : t.Kind == "toggle" ? "Steps (on --- off)" : t.Kind == "web" ? "Address or file, then paths" : t.Kind == "webhook" ? "Request"
                         : weather ? "Town" : t.Kind == "calendar" ? "Show" : t.Kind == "light" ? "Light" : t.Kind == "pack" ? "Tile" : t.Kind == "ha" ? "Light, switch, scene or sensor" : t.Kind == "twitch" || t.Kind == "steam" || t.Kind == "epic" ? "Show or do"
                         : t.Kind == "smart" ? "If" : server ? "Server" : t.Kind == "fps" || t.Kind == "gamedata" || t.Kind == "obshealth" ? "Show" : outputs ? "Outputs to switch between" : sound ? "Sound file" : "Action";
            argBox.Text = keys || open || ping || countdown ? t.Arg : sound ? clip.File : weather ? t.Arg.Split('|')[0] : say ? t.Arg.Substring(4) : server ? GameServers.AddressIn(t.Arg) : typed ? Smart.Detail(t.Arg) : asks ? Packs.TextIn(t.Arg) : "";
            if (media) mediaBox.SelectedIndex = Math.Max(0, Array.IndexOf(TileKinds.Media, t.Arg));
            bool look = t.Kind != "" && !holding && part == 0;
            nameLabel.Visible = labelBox.Visible = colourLabel.Visible = colourBox.Visible = look;
            iconLabel.Visible = iconButton.Visible = look && TileKinds.CanHold(t);   // volume tiles have no room for one
            ShowTileIcon();
            switch (t.Kind)
            {
                case "keys": hint.Text = "Sent to whichever window is in front, so it reaches your game. Backspace clears it. Shortcuts Windows keeps for itself, such as Win+Alt+G, are in the list."; break;
                case "screenshot": hint.Text = "Saved to " + TileActions.ScreenshotFolder + ". The screen in front is the one your game is on."; break;
                case "sound": hint.Text = "WAV, MP3, M4A, WMA, FLAC and more. The volume and cuts are for this tile only: your file is not changed. Choose the output on the Settings tab. Friends hear it too with Call audio on."; break;
                case "soundstop": hint.Text = "Stops every sound tile that is playing."; break;
                case "snip": hint.Text = "Opens the Windows snipping bar to choose an area."; break;
                case "mic": hint.Text = "Mutes your default microphone in Windows. The tile lights up while muted."; break;
                case "calllive": hint.Text = "Sends your microphone and sound tiles to calls. Lit while your call can hear the mix. Set it up on the Call audio tab."; break;
                case "callmic": hint.Text = "How loud you are in calls, while call audio is on. Tap the top half for louder, the bottom for quieter, and hold to mute. The Settings tab can make it a slider."; break;
                case "callsnd": hint.Text = "How loud friends hear your sound tiles, while call audio is on. Tap the top half for louder, the bottom for quieter, and hold to mute. The Settings tab can make it a slider."; break;
                case "gamevol": hint.Text = "The game you are playing, as on the Discord page. Tap the top half for louder, the bottom for quieter, and hold to mute. The Settings tab can make it a slider."; break;
                case "obs": hint.Text = "Lit while on. Your scenes and audio sources are listed while OBS is open. Streaming needs a second tap, to be safe. Connect OBS once with OBS setup on the Connections tab."; break;
                case "obshealth": hint.Text = "Lights up when something is wrong, and says whether it is your internet, the encoder or the graphics card. Works while recording too. Connect OBS once with OBS setup on the Connections tab."; break;
                case "page": hint.Text = "Changes the page on the deck, like the button at its top left. Pages go round in the order of the list."; break;
                case "dcall":
                    hint.Text = (!DiscordCall.Extra(t.Arg) ? "Works while you are in a Discord call. " : t.Arg == "game" ? "Shows your game to the call, and does nothing when there is none. " : t.Arg == "camera" ? "Turns your camera on or off in the call. " : "Shows the game you are playing to the call. With no game, Discord opens so you can choose. Tap again to stop. ")
                              + (DiscordCall.Extra(t.Arg) ? "The first tap asks you in Discord to allow it, once." : "Needs Discord set up on the Connections tab.");
                    break;
                case "callmenu": hint.Text = "Tap to open the volumes of everyone in your Discord call, with Mic and Whisper in any spare squares. Tap it again to close. Needs Discord set up on the Connections tab."; break;
                case "submenu": hint.Text = "Tap to open its buttons over the squares around it, and tap it again to close them. Squares outside the menu keep working."; break;
                case "appvol": hint.Text = "Tap the top half of the tile for louder, the bottom for quieter, and hold it to mute. The Settings tab can make it a slider. A browser has one volume for all its tabs, YouTube included. Apps are listed once they have played a sound."; break;
                case "whisper": hint.Text = "Turns everyone in your Discord call down so you can concentrate; tap again to put them back. Needs Discord set up on the Connections tab."; break;
                case "dmic": hint.Text = "Mutes you in Discord, so your call sees it. It follows Discord's own mute button too. Needs Discord set up on the Connections tab."; break;
                case "mute": hint.Text = "Mutes the PC's speakers or headset. The tile lights up while muted."; break;
                case "open": hint.Text = "For example C:\\Games\\game.exe or https://example.com. To add options, put quotes around the path: \"C:\\Games\\game.exe\" -windowed"; break;
                case "script": hint.Text = ScriptHint(); break;
                case "ping": hint.Text = "A name or IP address, such as 1.1.1.1, your router or a game server. Pinged every 2 seconds while the page is on the deck."; break;
                case "gpu": case "vram": case "gtemp": hint.Text = "The graphics card in use, as Task Manager shows it."; break;
                case "fan":
                    hint.Text = !CpuTemp.DriverInstalled ? "Needs the free PawnIO driver: click Get PawnIO to download it. Then turn on Start as administrator on the Settings tab."
                              : !CpuTemp.IsAdmin ? "Needs HoboDeck started as administrator: see the Settings tab."
                              : "Fans showing 0 rpm are probably not plugged in. The bar shows how hard the fan is being driven.";
                    break;
                case "ctemp":
                    hint.Text = !CpuTemp.DriverInstalled ? "Needs the free PawnIO driver: click Get PawnIO to download it. Then turn on Start as administrator on the Settings tab."
                              : !CpuTemp.IsAdmin ? "Needs HoboDeck started as administrator: see the Settings tab." : "Read from the processor itself, as HWiNFO does.";
                    break;
                case "smart": hint.Text = SmartHint(t); break;
                case "": hint.Text = OnDiscord && subOf < 0 && !holding && part == 0 ? "This square is yours. Choose Submenu to start with mic, whisper, stream, deafen and leave, then change any of them. While it is empty, the game being played goes here." : part > 0 ? "Choose what a tap does when the If is " + (part == 1 ? "true." : "not true.") + " Nothing is fine too." : doubled ? "Choose something else for this tile to do when you tap it twice quickly. One tap then waits a moment, to see if another follows. Needs firmware 21." : holding ? "Choose something else for this tile to do when you hold it for a moment. The deck marks its corner. Needs firmware 16." : "Nothing is shown in this square."; break;
                case "media": hint.Text = "Works with whichever player Windows is controlling, like the media keys on a keyboard."; break;
                case "playing": hint.Text = "The song or video from Spotify, YouTube and most other players, with its picture. Tap to pause or play. Set Hold to Next track to skip."; break;
                case "weather": hint.Text = "Type a town, click Find place, then pick it from the list. From Open-Meteo, which needs no account. Shows the temperature now, and today's high and low."; break;
                case "calendar": hint.Text = "Lights up when an event is about to start. Add your calendar's address once with Calendar setup on the Connections tab."; break;
                case "pack": hint.Text = asks ? "In the box: " + fromPack.Asks + "." : "Tiles made by other people. Add packs with Tile packs setup on the Connections tab."; break;
                case "light": hint.Text = "Lit while on. Choose the light, then what a tap does. Find your lights once with Lights setup on the Connections tab. Hold can do another, such as Dimmer. Brightness control works like a volume tile."; break;
                case "ha": hint.Text = "Tap to switch it, or to run a scene or script. Lit while on. Sensors show their reading. Connect once with Home Assistant setup on the Connections tab, and the list fills up."; break;
                case "twitch": hint.Text = "Clips and markers need you to be live. Sign in once with Twitch setup on the Connections tab."; if (say) hint.Text = "Sent to your own chat, as you, each time you tap the tile."; break;
                case "steam":
                    string does = Steam.What(t.Arg);
                    hint.Text = does == "game" ? "Lists the games installed on this PC. Lit while you play it. Hold it to close the game, so save first: change that under When held."
                              : does == "close" ? (holding ? "Closes the game straight away" : "Asks for a second tap, then closes the game") + ", as its X would, so save first. If it is still open after a few seconds, do it again to force it."
                              : does == "players" ? "How many people are playing it now, from Steam. Checked every minute."
                              : does == "updates" ? "How many of your games are waiting for an update. Tap to open Steam's downloads."
                              : does.StartsWith("recent|") ? "Shows and starts the game you played last, or one before it. Put several in a submenu for a list of recent games."
                              : does.StartsWith("status|") ? "How your friends see you on Steam. You need to be signed in to Steam's friends list." : "Opens it in Steam on this PC.";
                    break;
                case "epic":
                    string will = Epic.What(t.Arg);
                    hint.Text = will == "game" ? "Lists the Epic games installed on this PC. Lit while you play it. Hold it to close the game, so save first: change that under When held."
                              : will == "close" ? (holding ? "Closes the game straight away" : "Asks for a second tap, then closes the game") + ", as its X would, so save first. If it is still open after a few seconds, do it again to force it."
                              : will.StartsWith("recent|") ? "Shows and starts the Epic game you played last, or one before it. It starts with the first game you play with HoboDeck open." : "Opens it in Epic's launcher on this PC.";
                    break;
                case "server": hint.Text = "Lists the servers Steam remembers that are answering now, favourites with a star. Lit while people are on it and there is room. Tap to join through Steam. If you are in a game, it asks for a second tap."; break;
                case "fps": hint.Text = "The frame rate of the game you are playing, measured by Windows. Nothing is added to the game. The 1% low covers the last 30 seconds."; break;
                case "gamedata": hint.Text = "From " + GameData.GamesWith(t.Arg) + ". The tile names the one it is hearing from. Some need setting up once."; break;
                case "clock": case "date": hint.Text = "Uses this PC's clock."; break;
                case "timer": hint.Text = "Tap to start, tap to pause, tap again to reset."; break;
                case "countdown": hint.Text = "Tap to start and to cancel. It lights up and beeps when it reaches zero."; break;
                case "net": hint.Text = "All network adapters together, in megabits per second, as Task Manager shows them."; break;
                case "audioout": hint.Text = "Each tap moves Windows' default output to the next ticked device. The tile shows the one in use."; break;
                case "macro": hint.Text = Macro.Help; break;
                case "monitor": hint.Text = "Each tap shows the next of these on your other screen, and your game keeps the focus. Give one a name with Controls = and its file. A line saying back goes the other way, handy for When held." + (TileActions.Monitors().Count > 2 ? " A line such as screen 3 picks the screen." : ""); break;
                case "toggle": hint.Text = "Lit while on. Uses macro steps (keys, wait, type, open, media, mute, mic). Without ---, the same steps run both ways."; break;
                case "webhook":
                    hint.Text = "Line 1: POST https://... (or GET, PUT...). Then any headers, such as Authorization: Bearer ..., a blank line, and the body. Saved as typed in hobodeck.json.";
                    break;
                case "web":
                    hint.Text = "Line 1: https://... or a file path. Line 2: JSON path of the value, such as current.temperature_2m. Line 3: one for the line under it. Blank paths show the text's first line.";
                    break;
                default: hint.Text = "Updated every second while the page is on the deck."; break;
            }
            ArrangeEditor();
        }

        void RecordShortcut(object sender, KeyEventArgs e)
        {
            if (Current.Kind != "keys") return;
            e.SuppressKeyPress = true;
            e.Handled = true;
            Keys k = e.KeyCode;
            if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin) return;
            bool win = (GetKeyState(0x5B) & 0x8000) != 0 || (GetKeyState(0x5C) & 0x8000) != 0;
            string text = k == Keys.Back && e.Modifiers == Keys.None && !win ? "" : Keyboard.Describe(k, e.Modifiers, win);
            if (k == Keys.Tab && e.Modifiers == Keys.None) return;
            argBox.Text = text;
            Current.Arg = text;
            Commit();
        }

        // Tab and the arrow keys would otherwise move focus instead of being recorded.
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            bool recording = argBox.Focused && argBox.ReadOnly && Current.Kind == "keys";   // F1 may be the shortcut
            if (tiles.Visible && !recording && (keyData == (Keys.Control | Keys.Z) || keyData == (Keys.Control | Keys.Y) || keyData == (Keys.Control | Keys.Shift | Keys.Z)))
            {
                if (keyData == (Keys.Control | Keys.Z)) Undo(past, future); else Undo(future, past);
                return true;
            }
            if (keyData == Keys.F1 && !recording)
            {
                if (!help.Visible) ShowHelp(tiles.Visible ? Help.For(Current.Kind) : callPage.Visible ? "call-audio" : alertsPage.Visible ? "alerts" : settings.Visible ? "the-app-window" : "setting-up");
                return true;
            }
            if (argBox.Focused && argBox.ReadOnly && Current.Kind == "keys" && (keyData & Keys.KeyCode) != Keys.Tab)
            {
                RecordShortcut(argBox, new KeyEventArgs(keyData));
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // The pages as they were, and where the change was made.
        class Step { public List<TilePage> Pages; public int Page, Slot; }
        readonly List<Step> past = new List<Step>(), future = new List<Step>();
        const int MostSteps = 100;
        List<TilePage> before;       // as last saved; null for a deck just chosen
        Control typedIn;
        DateTime typedAt;

        static string Written(List<TilePage> p) { return new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = 64 << 20 }.Serialize(p); }

        // Called with each change. Letters typed one after another are undone together.
        void Remember()
        {
            List<TilePage> now = pages.ConvertAll(p => p.Copy());
            if (before == null) { past.Clear(); future.Clear(); typedIn = null; }
            else if (Written(before) != Written(now))
            {
                Control c = ActiveControl is TextBox || ActiveControl is TrackBar ? ActiveControl : null;
                bool more = c != null && c == typedIn && past.Count > 0 && past[past.Count - 1].Page == pageIndex && past[past.Count - 1].Slot == slot && (DateTime.UtcNow - typedAt).TotalSeconds < 1.5;
                typedIn = c;
                typedAt = DateTime.UtcNow;
                if (!more) past.Add(new Step { Pages = before, Page = pageIndex, Slot = slot });
                if (past.Count > MostSteps) past.RemoveAt(0);
                future.Clear();
            }
            before = now;
            undo.Enabled = past.Count > 0;
            redo.Enabled = future.Count > 0;
        }

        // Takes a step from one list, leaving the way back in the other.
        void Undo(List<Step> from, List<Step> to)
        {
            if (from.Count == 0) return;
            Step s = from[from.Count - 1];
            from.RemoveAt(from.Count - 1);
            to.Add(new Step { Pages = pages.ConvertAll(p => p.Copy()), Page = s.Page, Slot = s.Slot });
            if (subOf >= 0) submenuShown(Place, -1);
            subOf = -1;
            holding = false;
            part = 0;
            pages = s.Pages.ConvertAll(p => p.Copy());
            pageIndex = Math.Min(s.Page, pages.Count - 1);
            slot = s.Slot;
            before = pages.ConvertAll(p => p.Copy());
            typedIn = null;
            Commit();
            ShowPages(pageIndex);
        }

        void Commit()
        {
            Remember();
            config.SetPages(profile, pages);
            DrawSquares();
            changed(Place);
        }

        string Ask(string question, string start) { return Ask(this, question, start); }

        internal static string Ask(Form owner, string question, string start)
        {
            using (var f = new Form { Text = "HoboDeck", FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
                                      StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(300, 110), Font = owner.Font })
            {
                var box = new TextBox { Text = start, MaxLength = 20, Location = new Point(12, 36), Width = 276 };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(132, 72), Size = new Size(75, 28) };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(213, 72), Size = new Size(75, 28) };
                f.Controls.AddRange(new Control[] { new Label { Text = question, AutoSize = true, Location = new Point(12, 12) }, box, ok, cancel });
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                Theme.Apply(f, "HoboDeck", null);
                if (f.ShowDialog(owner) != DialogResult.OK) return null;
                string name = HoboDeck.Text.Ascii(box.Text);
                return name == "" ? null : name;
            }
        }

        [DllImport("user32.dll")] static extern short GetKeyState(int key);
    }
}
