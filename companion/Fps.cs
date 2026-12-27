// The frame rate tile. Windows itself reports each picture a game hands over to be shown, to any program run as
// administrator that asks. Nothing is put into the game and nothing of its is read, which is how tools such as
// Intel's PresentMon work too. The numbers and offsets here are those of evntrace.h and evntcons.h on 64-bit Windows.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace HoboDeck
{
    // When each frame came, for one program. Times are in Windows' 100 ns ticks.
    class FrameTimes
    {
        const long Second = 10000000;
        public const int Keep = 30;          // seconds that the 1% low looks back over
        readonly Queue<long> at = new Queue<long>();
        long last;

        public void Add(long t)
        {
            if (t <= last) return;
            last = t;
            at.Enqueue(t);
            while (at.Count > 0 && t - at.Peek() > Keep * Second) at.Dequeue();
        }

        public long Last { get { return last; } }

        public double Rate()
        {
            int n = 0;
            long first = last;
            foreach (long t in at) if (last - t <= Second) { if (n++ == 0) first = t; }
            return n < 2 || last == first ? 0 : (n - 1) * (double)Second / (last - first);
        }

        // The frame rate of the slowest one in a hundred, which is what stutter feels like. 0 until there is enough to go on.
        public double Low()
        {
            var took = new List<long>();
            long before = 0;
            foreach (long t in at) { if (before != 0 && t - before < 2 * Second) took.Add(t - before); before = t; }   // longer is a pause, not a frame
            if (took.Count < 100) return 0;
            took.Sort();
            int slow = Math.Max(1, took.Count / 100);
            double total = 0;
            for (int i = 0; i < slow; i++) total += took[took.Count - 1 - i];
            return slow * (double)Second / total;
        }
    }

    class Fps
    {
        public static readonly string[] Args = { "", "low", "time" };
        public static readonly string[] Names = { "Frames per second", "1% low (the slowest moments)", "Frame time (ms)" };
        public static string DefaultLabel(string arg) { return arg == "low" ? "1% low" : arg == "time" ? "Frame time" : "FPS"; }

        static readonly Guid Dxgi = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9"), D3d9 = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9"),
                             Kernel = new Guid("802EC45A-1E99-4B83-9920-87C98277BA9D");
        const ushort DxgiPresent = 42, DxgiPresentOverlay = 55, D3d9Present = 1, KernelPresent = 184;
        const int IdleSeconds = 10;

        readonly string session;
        readonly object gate = new object();
        // By where the frames came from. Vulkan and OpenGL games are seen only by the kernel.
        readonly Dictionary<ulong, FrameTimes> chains = new Dictionary<ulong, FrameTimes>();
        FrameTimes kernel = new FrameTimes();
        int[] pids = new int[0];
        string game, why;
        DateTime wantedAt;
        ulong handle;
        bool running;
        EventCallback callback;   // kept, so that it is not cleaned up while Windows uses it

        public Fps(string session = "HoboDeck-frames") { this.session = session; }

        // Called every second while such a tile is on show, with the game's program.
        public void Want(string path)
        {
            int[] now = path == null ? new int[0] : Find(path);
            lock (gate)
            {
                wantedAt = DateTime.UtcNow;
                if (path != game || !Same(now, pids)) { chains.Clear(); kernel = new FrameTimes(); game = path; }
                pids = now;
                if (running) return;
                running = true;
            }
            new Thread(Listen) { IsBackground = true, Name = "frames" }.Start();
        }

        static bool Same(int[] a, int[] b) { return a.Length == b.Length && Array.TrueForAll(a, x => Array.IndexOf(b, x) >= 0); }

        static int[] Find(string path)
        {
            var ids = new List<int>();
            foreach (Process p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
                using (p) if (string.Equals(Games.PathOf((uint)p.Id), path, StringComparison.OrdinalIgnoreCase)) ids.Add(p.Id);
            return ids.ToArray();
        }

        public TileView Describe(string arg)
        {
            lock (gate)
            {
                if (why != null) return new TileView { Value = "--", Detail = why };
                if (game == null) return new TileView { Value = "--", Detail = "No game" };
                FrameTimes f = Best();
                if (f == null) return new TileView { Value = "--", Detail = "Waiting" };
                double rate = f.Rate(), low = f.Low();
                string lowText = low > 0 ? "1% low " + Whole(low) : "";
                switch (arg)
                {
                    case "low": return new TileView { Value = low > 0 ? Whole(low) : "--", Detail = low > 0 ? "of " + Whole(rate) + " fps" : "Measuring" };
                    case "time": return new TileView { Value = rate > 0 ? (1000 / rate).ToString("0.0", CultureInfo.InvariantCulture) : "--", Detail = "ms" };
                    default: return new TileView { Value = rate > 0 ? Whole(rate) : "--", Detail = lowText };
                }
            }
        }

        static string Whole(double d) { return Math.Round(d).ToString("0", CultureInfo.InvariantCulture); }

        // The busiest source that is still going, or null. The kernel's count is used only when the others miss most of it.
        FrameTimes Best()
        {
            long now = DateTime.UtcNow.ToFileTimeUtc(), old = now - 3 * 10000000L;   // events arrive up to a second late
            FrameTimes best = null;
            foreach (FrameTimes f in chains.Values) if (f.Last > old && (best == null || f.Rate() > best.Rate())) best = f;
            if (kernel.Last > old && (best == null || best.Rate() < kernel.Rate() * 0.4)) best = kernel;
            return best;
        }

        // ---- Windows' event tracing ----

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void EventCallback(IntPtr record);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern uint StartTraceW(out ulong handle, string name, IntPtr properties);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern uint ControlTraceW(ulong handle, string name, IntPtr properties, uint code);
        [DllImport("advapi32.dll")]
        static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint code, byte level, ulong any, ulong all, uint timeout, IntPtr parameters);
        [DllImport("advapi32.dll")]
        static extern ulong OpenTraceW(IntPtr logfile);
        [DllImport("advapi32.dll")]
        static extern uint ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll")]
        static extern uint CloseTrace(ulong handle);

        const int PropertiesSize = 120, NameRoom = 256;

        static IntPtr Properties()
        {
            int size = PropertiesSize + NameRoom;
            IntPtr p = Marshal.AllocHGlobal(size);
            Marshal.Copy(new byte[size], 0, p, size);
            Marshal.WriteInt32(p, 0, size);
            Marshal.WriteInt32(p, 40, 1);         // exact times
            Marshal.WriteInt32(p, 44, 0x20000);   // WNODE_FLAG_TRACED_GUID
            Marshal.WriteInt32(p, 48, 64);        // KB in each buffer
            Marshal.WriteInt32(p, 64, 0x100);     // straight to us, not to a file
            Marshal.WriteInt32(p, 68, 1);         // hand over at least once a second
            Marshal.WriteInt32(p, 116, PropertiesSize);
            return p;
        }

        public void Stop()
        {
            IntPtr p = Properties();
            try { ControlTraceW(0, session, p, 1); }
            finally { Marshal.FreeHGlobal(p); }
        }

        // Asks a provider for just the events counted here, so there is next to nothing to do for the rest.
        void Enable(Guid provider, ulong keyword, params ushort[] ids)
        {
            IntPtr list = Marshal.AllocHGlobal(4 + ids.Length * 2), filter = Marshal.AllocHGlobal(16), parameters = Marshal.AllocHGlobal(48);
            try
            {
                Marshal.WriteInt16(list, 0, 1);   // these ones, rather than all but these
                Marshal.WriteInt16(list, 2, (short)ids.Length);
                for (int i = 0; i < ids.Length; i++) Marshal.WriteInt16(list, 4 + i * 2, (short)ids[i]);
                Marshal.WriteInt64(filter, 0, list.ToInt64());
                Marshal.WriteInt32(filter, 8, 4 + ids.Length * 2);
                Marshal.WriteInt32(filter, 12, unchecked((int)0x80000200));   // EVENT_FILTER_TYPE_EVENT_ID
                Marshal.Copy(new byte[48], 0, parameters, 48);
                Marshal.WriteInt32(parameters, 0, 2);
                Marshal.WriteInt64(parameters, 32, filter.ToInt64());
                Marshal.WriteInt32(parameters, 40, 1);
                uint error = EnableTraceEx2(handle, ref provider, 1, 4, keyword, 0, 0, parameters);
                if (error != 0) Log.Write("frames: provider error " + error);
            }
            finally { Marshal.FreeHGlobal(list); Marshal.FreeHGlobal(filter); Marshal.FreeHGlobal(parameters); }
        }

        void Listen()
        {
            IntPtr log = IntPtr.Zero, name = IntPtr.Zero;
            string failed = null;
            try
            {
                Stop();   // one left by a copy that was ended by force
                IntPtr p = Properties();
                uint error;
                try { error = StartTraceW(out handle, session, p); }
                finally { Marshal.FreeHGlobal(p); }
                if (error != 0)
                {
                    failed = error == 5 ? "Needs admin" : "Not available";
                    Log.Write("frames: could not start, error " + error);
                    return;
                }
                Enable(Dxgi, ulong.MaxValue, DxgiPresent, DxgiPresentOverlay);
                Enable(D3d9, ulong.MaxValue, D3d9Present);
                Enable(Kernel, 0x8000000, KernelPresent);
                log = Marshal.AllocHGlobal(448);
                Marshal.Copy(new byte[448], 0, log, 448);
                name = Marshal.StringToHGlobalUni(session);
                Marshal.WriteIntPtr(log, 8, name);
                Marshal.WriteInt32(log, 28, 0x10000100);   // as it happens, in the newer form
                callback = Got;
                Marshal.WriteIntPtr(log, 424, Marshal.GetFunctionPointerForDelegate(callback));
                ulong trace = OpenTraceW(log);
                if (trace == ulong.MaxValue) { failed = "Not available"; Log.Write("frames: could not listen, error " + Marshal.GetLastWin32Error()); Stop(); return; }
                using (new Timer(delegate { bool idle; lock (gate) idle = DateTime.UtcNow - wantedAt > TimeSpan.FromSeconds(IdleSeconds); if (idle) Stop(); }, null, 1000, 1000))
                    ProcessTrace(new[] { trace }, 1, IntPtr.Zero, IntPtr.Zero);   // until the session stops
                CloseTrace(trace);
            }
            catch (Exception e) { failed = "Not available"; Log.Write("frames: " + e.Message); }
            finally
            {
                if (log != IntPtr.Zero) Marshal.FreeHGlobal(log);
                if (name != IntPtr.Zero) Marshal.FreeHGlobal(name);
                if (failed != null) { lock (gate) why = failed; Thread.Sleep(30000); }   // before the next try
                lock (gate) { running = false; if (failed == null) why = null; chains.Clear(); }
            }
        }

        void Got(IntPtr record)
        {
            try
            {
                int pid = Marshal.ReadInt32(record, 12);
                lock (gate)
                {
                    if (Array.IndexOf(pids, pid) < 0) return;
                    long time = Marshal.ReadInt64(record, 16);
                    ushort id = (ushort)Marshal.ReadInt16(record, 40), length = (ushort)Marshal.ReadInt16(record, 86);
                    if (id == KernelPresent) { kernel.Add(time); return; }
                    IntPtr data = Marshal.ReadIntPtr(record, 96);
                    if (length < 12) return;
                    if ((Marshal.ReadInt32(data, 8) & 1) != 0) return;   // only asking whether it could
                    ulong chain = (ulong)Marshal.ReadInt64(data, 0);
                    FrameTimes f;
                    if (!chains.TryGetValue(chain, out f)) { if (chains.Count > 20) chains.Clear(); chains[chain] = f = new FrameTimes(); }
                    f.Add(time);
                }
            }
            catch (Exception) { }   // nothing may go back into Windows from here
        }
    }
}
