// Per-application volume (Windows Core Audio) and "which game is running" detection.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace HoboDeck
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        void GetCount(out int count);
        void Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object obj);
        void OpenPropertyStore(int access, out IntPtr store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void GetAudioSessionControl(IntPtr sessionGuid, int flags, out IntPtr control);
        void GetSimpleAudioVolume(IntPtr sessionGuid, int flags, out IntPtr volume);
        void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        void GetState(out int state);
        void GetDisplayName(out IntPtr name);
        void SetDisplayName(IntPtr name, IntPtr ctx);
        void GetIconPath(out IntPtr path);
        void SetIconPath(IntPtr path, IntPtr ctx);
        void GetGroupingParam(out Guid param);
        void SetGroupingParam(IntPtr param, IntPtr ctx);
        void RegisterAudioSessionNotification(IntPtr client);
        void UnregisterAudioSessionNotification(IntPtr client);
        void GetSessionIdentifier(out IntPtr id);
        void GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        void SetMasterVolume(float level, IntPtr ctx);
        void GetMasterVolume(out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr ctx);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    class AudioSession
    {
        public string Path;
        public ISimpleAudioVolume Volume;
        public bool Active;   // playing something now
    }

    static class Audio
    {
        // Every app audio session on every active output device.
        public static List<AudioSession> Sessions()
        {
            var result = new List<AudioSession>();
            IMMDeviceCollection devices;
            ((IMMDeviceEnumerator)new MMDeviceEnumeratorCom()).EnumAudioEndpoints(0, 1, out devices);
            int count;
            devices.GetCount(out count);
            for (int d = 0; d < count; d++)
            {
                try
                {
                    IMMDevice device;
                    devices.Item(d, out device);
                    Guid iid = typeof(IAudioSessionManager2).GUID;
                    object manager;
                    device.Activate(ref iid, 23, IntPtr.Zero, out manager);
                    IAudioSessionEnumerator sessions;
                    ((IAudioSessionManager2)manager).GetSessionEnumerator(out sessions);
                    int n;
                    sessions.GetCount(out n);
                    for (int i = 0; i < n; i++)
                    {
                        object session;
                        sessions.GetSession(i, out session);
                        uint pid;
                        ((IAudioSessionControl2)session).GetProcessId(out pid);
                        string path = pid == 0 ? null : Games.PathOf(pid);
                        if (path == null) continue;
                        int state;
                        ((IAudioSessionControl2)session).GetState(out state);
                        result.Add(new AudioSession { Path = path, Volume = (ISimpleAudioVolume)session, Active = state == 1 });
                    }
                }
                catch (COMException) { }        // device unplugged mid-enumeration
                catch (InvalidCastException) { }
            }
            return result;
        }
    }

    class AppVolume
    {
        public string Exe, Name;   // chrome.exe, Google Chrome
        public int Volume;
        public bool Muted, Active;
    }

    // The volume of any one app, as in Windows' volume mixer. A browser has one volume for all its tabs.
    class Apps
    {
        // Browsers and players: one of these appears by itself while it plays.
        static readonly HashSet<string> Players = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe", "vivaldi.exe", "arc.exe", "zen.exe", "librewolf.exe",
            "spotify.exe", "vlc.exe", "mpc-hc64.exe", "mpv.exe", "itunes.exe", "applemusic.exe", "tidal.exe", "deezer.exe", "foobar2000.exe",
            "wmplayer.exe", "microsoft.media.player.exe", "youtube music.exe", "plex.exe"
        };
        const int KeepSeconds = 120;   // stays this long after pausing

        static readonly Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly object gate = new object();
        List<AppVolume> now = new List<AppVolume>();
        string player;
        DateTime played;

        // Every app Windows has a volume for, one entry each.
        public static List<AppVolume> List(List<AudioSession> sessions)
        {
            var list = new List<AppVolume>();
            foreach (AudioSession s in sessions)
            {
                string exe = System.IO.Path.GetFileName(s.Path);
                AppVolume a = list.Find(x => Same(x.Exe, exe));
                // One that is playing says more than an old silent one, perhaps on another output.
                if (a != null && (a.Active || !s.Active)) continue;
                if (a == null) list.Add(a = new AppVolume { Exe = exe, Name = NameOf(s.Path) });
                float level;
                bool mute;
                s.Volume.GetMasterVolume(out level);
                s.Volume.GetMute(out mute);
                a.Volume = (int)Math.Round(level * 100);
                a.Muted = mute;
                a.Active = s.Active;
            }
            return list;
        }

        // Returns true when the player on show has changed.
        public bool Poll(List<AudioSession> sessions) { return Update(List(sessions), DateTime.UtcNow); }

        public bool Update(List<AppVolume> list, DateTime time)
        {
            lock (gate)
            {
                AppVolume before = Find("");
                now = list;
                AppVolume a = player == null ? null : now.Find(x => Same(x.Exe, player));
                if (a == null || !a.Active)
                {
                    AppVolume other = now.Find(x => x.Active && Players.Contains(x.Exe));
                    if (other != null) a = other;
                    else if (a != null && (time - played).TotalSeconds > KeepSeconds) a = null;
                }
                player = a == null ? null : a.Exe;
                if (a != null && a.Active) played = time;
                return a == null ? before != null : before == null || before.Exe != a.Exe || before.Volume != a.Volume || before.Muted != a.Muted;
            }
        }

        // An app by its exe name; "" for the browser or music app that is playing.
        public AppVolume Find(string exe)
        {
            lock (gate)
            {
                string want = string.IsNullOrEmpty(exe) ? player : exe;
                return want == null ? null : now.Find(x => Same(x.Exe, want));
            }
        }

        public void Apply(string exe, char action)
        {
            lock (gate)
            {
                AppVolume a = Find(exe);
                if (a == null || !Program.IsVolume(action)) return;
                int volume = Program.Step(a.Volume, action, 100);
                bool mute = action == 'm' && !a.Muted;
                foreach (AudioSession s in Audio.Sessions())
                {
                    if (!Same(System.IO.Path.GetFileName(s.Path), a.Exe)) continue;
                    if (action != 'm') s.Volume.SetMasterVolume(volume / 100f, IntPtr.Zero);
                    s.Volume.SetMute(mute, IntPtr.Zero);
                }
                a.Volume = volume;
                a.Muted = mute;
            }
        }

        static string NameOf(string path)
        {
            lock (names)
            {
                string n;
                if (names.TryGetValue(path, out n)) return n;
                try { n = (System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription ?? "").Trim(); }
                catch (IOException) { n = ""; }
                if (n == "") n = System.IO.Path.GetFileNameWithoutExtension(path);
                return names[path] = n;
            }
        }

        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    class GameState
    {
        public string Path;
        public string Name;
        public int Volume = -1;   // percent, -1 = no audio session yet
        public bool Muted;

        public bool SameAs(GameState o)
        {
            return o != null && o.Path == Path && o.Volume == Volume && o.Muted == Muted;
        }
    }

    // The current game is the last foreground app that either lives in a game library folder
    // or filled its whole monitor. It stays current while alt-tabbed, until it exits.
    class Games
    {
        static readonly string[] LibraryFolders = {
            "\\steamapps\\common\\", "\\epic games\\", "\\xboxgames\\", "\\gog galaxy\\games\\", "\\gog games\\",
            "\\riot games\\", "\\ea games\\", "\\ubisoft game launcher\\games\\", "\\battle.net\\games\\"
        };
        static readonly HashSet<string> NotGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "explorer", "discord", "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "vlc", "mpc-hc64",
            "spotify", "claude", "code", "devenv", "steam", "steamwebhelper", "epicgameslauncher", "obs64", "wallpaper64",
            "wallpaper32", "applicationframehost", "searchhost", "lockapp", "shellexperiencehost", "startmenuexperiencehost",
            "powerpnt", "mstsc", "windowsterminal", "riotclientservices", "riotclientux", "hobodeck"
        };

        readonly Config config;
        readonly object gate = new object();
        GameState current;

        public Games(Config config) { this.config = config; }

        public GameState Current { get { lock (gate) return current; } }

        // Returns true when what the deck shows has changed.
        public bool Poll(List<AudioSession> sessions)
        {
            lock (gate)
            {
                string path = current == null ? null : current.Path;
                string front = ForegroundGame(sessions);
                if (front != null) path = front;
                else if (path != null && !IsRunning(path)) path = null;
                if (path == null)
                {
                    AudioSession found = sessions.Find(s => IsListed(s.Path));
                    if (found != null) path = found.Path;
                }

                GameState next = path == null ? null : Read(path, sessions);
                bool changed = next == null ? current != null : !next.SameAs(current);
                current = next;
                return changed;
            }
        }

        public void Apply(char action)
        {
            lock (gate)
            {
                if (current == null || current.Volume < 0) return;
                int volume = Program.Step(current.Volume, action, 100);
                bool mute = action == 'm' ? !current.Muted : false;
                foreach (AudioSession s in Audio.Sessions())
                {
                    if (!Same(s.Path, current.Path)) continue;
                    if (action != 'm') s.Volume.SetMasterVolume(volume / 100f, IntPtr.Zero);
                    s.Volume.SetMute(mute, IntPtr.Zero);
                }
                current = new GameState { Path = current.Path, Name = current.Name, Volume = volume, Muted = mute };
            }
        }

        static GameState Read(string path, List<AudioSession> sessions)
        {
            var g = new GameState { Path = path, Name = NiceName(path) };
            foreach (AudioSession s in sessions)
            {
                if (!Same(s.Path, path)) continue;
                float level;
                bool mute;
                s.Volume.GetMasterVolume(out level);
                s.Volume.GetMute(out mute);
                g.Volume = (int)Math.Round(level * 100);
                g.Muted = mute;
                break;
            }
            return g;
        }

        static string NiceName(string path)
        {
            try
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
                string n = (info.ProductName ?? "").Trim();
                if (n.Length > 1 && n.IndexOf("Unreal", StringComparison.OrdinalIgnoreCase) < 0) return n;
            }
            catch (IOException) { }
            int i = path.IndexOf(LibraryFolders[0], StringComparison.OrdinalIgnoreCase);
            if (i >= 0) return path.Substring(i + LibraryFolders[0].Length).Split('\\')[0];
            return System.IO.Path.GetFileNameWithoutExtension(path);
        }

        bool IsExcluded(string path)
        {
            string exe = System.IO.Path.GetFileNameWithoutExtension(path);
            return NotGames.Contains(exe) || config.NotGames.Exists(x => Same(x, exe));
        }

        bool IsListed(string path)
        {
            if (IsExcluded(path)) return false;
            string exe = System.IO.Path.GetFileNameWithoutExtension(path);
            if (config.Games.Exists(x => Same(x, exe))) return true;
            foreach (string f in LibraryFolders)
                if (path.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        string ForegroundGame(List<AudioSession> sessions)
        {
            IntPtr window = GetForegroundWindow();
            if (window == IntPtr.Zero) return null;
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            string path = PathOf(pid);
            if (path == null || IsExcluded(path)) return null;
            if (IsListed(path)) return path;
            return FillsMonitor(window) && sessions.Exists(s => Same(s.Path, path)) ? path : null;
        }

        static bool FillsMonitor(IntPtr window)
        {
            RECT w;
            var info = new MONITORINFO();
            info.Size = Marshal.SizeOf(typeof(MONITORINFO));
            if (!GetWindowRect(window, out w) || !GetMonitorInfo(MonitorFromWindow(window, 2), ref info)) return false;
            RECT m = info.Monitor;
            // A maximised window with a caption can also cover the monitor, so rule those out.
            bool caption = (GetWindowLong(window, -16) & 0x00C00000) == 0x00C00000;
            return !caption && w.Left <= m.Left && w.Top <= m.Top && w.Right >= m.Right && w.Bottom >= m.Bottom;
        }

        static bool IsRunning(string path)
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(System.IO.Path.GetFileNameWithoutExtension(path)))
                using (p)
                    if (Same(PathOf((uint)p.Id), path)) return true;
            return false;
        }

        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        // Limited-information access works for elevated and anti-cheat protected processes too.
        // A running program's process, the one with a window if there are several, or 0.
        public static int PidOf(string path)
        {
            int found = 0;
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(System.IO.Path.GetFileNameWithoutExtension(path)))
                using (p)
                {
                    if (!Same(PathOf((uint)p.Id), path)) continue;
                    if (p.MainWindowHandle != IntPtr.Zero) return p.Id;
                    if (found == 0) found = p.Id;
                }
            return found;
        }

        public static string PathOf(uint pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        struct MONITORINFO { public int Size; public RECT Monitor, Work; public int Flags; }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr w, out RECT r);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr w, int index);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr w, int flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO info);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
    }
}
