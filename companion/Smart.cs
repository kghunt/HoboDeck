// Smart tiles: they look at something on the PC, and a tap does one thing or another. The setting is what to look at and
// a detail, such as app|obs64.exe or time|18:00-23:00. What to do is in the tile's Sub: Then, and Otherwise.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace HoboDeck
{
    static class Smart
    {
        public static readonly string[] Args = { "app|", "front|", "game|", "playing|", "mic|", "mute|", "time|18:00-23:00", "call|", "dmic|",
                                                 "obs|open", "obs|stream", "obs|record", "obs|buffer", "obs|cam" };
        public static readonly string[] Names = { "An app is open", "An app is in front", "A game is being played", "Music or a video is playing", "The microphone is muted",
                                                  "The PC's sound is muted", "It is between two times", "I am in a Discord call", "I am muted in Discord",
                                                  "OBS is open", "OBS is streaming", "OBS is recording", "OBS's replay buffer is on", "OBS's virtual camera is on" };

        public static string What(string arg) { return (arg ?? "").Split('|')[0]; }
        public static string Detail(string arg) { int at = (arg ?? "").IndexOf('|'); return at < 0 ? "" : arg.Substring(at + 1); }

        // Is the detail typed in, rather than part of the choice?
        public static bool Typed(string arg) { string w = What(arg); return w == "app" || w == "front" || w == "time"; }

        public static bool NeedsObs(TileDef t) { return t.Kind == "smart" && (What(t.Arg) == "obs" || What(t.Arg) == "scene"); }
        public static bool NeedsDiscord(TileDef t) { return t.Kind == "smart" && (What(t.Arg) == "call" || What(t.Arg) == "dmic"); }

        // The program's name without .exe or folders, in small letters, however it was typed.
        static string Bare(string exe)
        {
            exe = (exe ?? "").Trim().Trim('"');
            exe = exe.Substring(exe.LastIndexOfAny(new[] { '\\', '/' }) + 1).ToLowerInvariant();
            return exe.EndsWith(".exe") ? exe.Substring(0, exe.Length - 4) : exe;
        }

        public static bool Same(string a, string b) { return Bare(a) != "" && Bare(a) == Bare(b); }

        // The programs running, looked up at most once a second, as every smart tile on show asks.
        static readonly object gate = new object();
        static HashSet<string> running = new HashSet<string>();
        static DateTime looked = DateTime.MinValue;

        public static bool Running(string exe, bool fresh)
        {
            string name = Bare(exe);
            if (name == "") return false;
            lock (gate)
            {
                if ((DateTime.UtcNow - looked).TotalSeconds >= (fresh ? 0 : 0.9))
                {
                    var now = new HashSet<string>();
                    foreach (Process p in Process.GetProcesses()) using (p) now.Add(p.ProcessName.ToLowerInvariant());
                    running = now;
                    looked = DateTime.UtcNow;
                }
                return running.Contains(name);
            }
        }

        // "18:00-23:00", "9-17:30" and so on. Null when it is not two times.
        public static TimeSpan[] Times(string text)
        {
            string[] parts = (text ?? "").Split('-');
            if (parts.Length != 2) return null;
            var times = new TimeSpan[2];
            for (int i = 0; i < 2; i++)
            {
                string[] p = parts[i].Trim().Split(':');
                int h, m = 0;
                if (p.Length > 2 || !int.TryParse(p[0], out h) || (p.Length == 2 && !int.TryParse(p[1], out m)) || h < 0 || h > 24 || m < 0 || m > 59 || (h == 24 && m > 0)) return null;
                times[i] = new TimeSpan(h, m, 0);
            }
            return times;
        }

        // The end is not included. An end before the start is on the next day.
        public static bool Between(string text, TimeSpan now)
        {
            TimeSpan[] t = Times(text);
            if (t == null) return false;
            return t[0] <= t[1] ? now >= t[0] && now < t[1] : now >= t[0] || now < t[1];
        }

        // Has it an on and an off? A tap changes it; a smart tile acting by itself sets it.
        public static bool Switches(TileDef t)
        {
            switch (t.Kind)
            {
                case "mute": case "mic": case "dmic": case "whisper": case "calllive": return true;
                case "obs": string what = (t.Arg ?? "").Split('|')[0]; return what == "record" || what == "pause" || what == "buffer" || what == "cam" || what == "mute";
                case "light": return Lights.ActionIn(t.Arg) == "";
                case "dcall": return t.Arg == "deafen";
                case "ha":
                    string domain = (t.Arg ?? "").Split('.')[0];
                    return domain == "light" || domain == "switch" || domain == "fan" || domain == "input_boolean" || domain == "humidifier" || domain == "siren";
                default: return false;
            }
        }

        // May it be done with nobody tapping? Going live, showing yourself, leaving a call and closing a game always need somebody.
        public static bool Alone(TileDef t)
        {
            string arg = t.Arg ?? "";
            return t.Kind != "" && !(t.Kind == "dcall" && arg != "deafen") && !(t.Kind == "obs" && arg == "stream") && !(t.Kind == "steam" && arg.StartsWith("close")) && !(t.Kind == "epic" && arg.StartsWith("close"));
        }

        // What to do with the answer: Then, or Otherwise.
        public static TileDef Part(TileDef t, bool yes) { return t.Sub != null && t.Sub.Count > 1 ? t.Sub[yes ? 0 : 1] : new TileDef(); }

        public static string DefaultLabel(TileDef t)
        {
            var does = new List<string>();
            for (int i = 0; i < 2; i++) { TileDef p = Part(t, i == 0); if (p.Kind != "") does.Add(TileKinds.Label(p)); }
            return does.Count == 0 ? "Smart" : string.Join(" / ", does);
        }

        // Ready-made ones, in the order of TileKinds.Examples("smart"): what to do, then what to do otherwise.
        public static List<TileDef> Example(int i)
        {
            Func<string, string, string, TileDef> make = (kind, arg, label) => new TileDef { Kind = kind, Arg = arg, Label = label, Icon = "auto", Colour = TileKinds.DefaultColour(kind) };
            if (i == 0) return new List<TileDef> { make("obs", "replay", ""), make("open", TileKinds.Examples("open")[0][1], "OBS") };
            if (i == 1) return new List<TileDef> { make("dmic", "", ""), make("open", "discord:", "Discord") };
            return new List<TileDef> { make("keys", "Ctrl+Shift+S", "Clip"), make("open", "steam://open/main", "Steam") };
        }
    }
}
