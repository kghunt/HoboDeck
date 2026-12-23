// Call audio: mixes the microphone and the sound tiles into a virtual cable (VB-CABLE), which Discord listens to.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace HoboDeck
{
    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        void Initialize(int shareMode, int flags, long duration, long period, ref WaveFormat format, IntPtr session);
        void GetBufferSize(out int frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out int frames);
        void IsFormatSupported();
        void GetMixFormat();
        void GetDevicePeriod(out long usual, out long least);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        void GetBuffer(int frames, out IntPtr data);
        void ReleaseBuffer(int frames, int flags);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out int frames, out int flags, out long position, out long time);
        void ReleaseBuffer(int frames);
        void GetNextPacketSize(out int frames);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct WaveFormat { public short Tag, Channels; public int Rate, BytesPerSecond; public short BlockAlign, Bits, Extra; }

    // One open microphone or output. Everything is 48 kHz stereo floats; Windows converts to what the device uses.
    class AudioStream : IDisposable
    {
        public const int Rate = 48000;
        public readonly string Id;
        readonly IAudioClient client;
        readonly IAudioCaptureClient capture;
        readonly IAudioRenderClient render;
        readonly int size;

        public AudioStream(string id, bool input, AutoResetEvent ready)
        {
            Id = id;
            IMMDevice device = AudioOutputs.Open(id);
            Guid iid = typeof(IAudioClient).GUID;
            object o;
            device.Activate(ref iid, 23, IntPtr.Zero, out o);
            client = (IAudioClient)o;
            var f = new WaveFormat { Tag = 3, Channels = 2, Rate = Rate, Bits = 32, BlockAlign = 8, BytesPerSecond = Rate * 8 };
            // Convert the format, with the better resampler, and say when there is room.
            int flags = unchecked((int)0x80000000) | 0x08000000 | (ready != null ? 0x00040000 : 0);
            client.Initialize(0, flags, input ? 2000000 : 1000000, 0, ref f, IntPtr.Zero);
            if (ready != null) client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            client.GetBufferSize(out size);
            iid = input ? typeof(IAudioCaptureClient).GUID : typeof(IAudioRenderClient).GUID;
            client.GetService(ref iid, out o);
            if (input) capture = (IAudioCaptureClient)o; else render = (IAudioRenderClient)o;
            client.Start();
        }

        // Moves everything captured since the last call into the ring. Returns the loudest sample.
        public float Read(Ring to)
        {
            float peak = 0;
            int next;
            for (capture.GetNextPacketSize(out next); next > 0; capture.GetNextPacketSize(out next))
            {
                IntPtr data;
                int frames, flags;
                long position, time;
                capture.GetBuffer(out data, out frames, out flags, out position, out time);
                var chunk = new float[frames * 2];
                if ((flags & 2) == 0) Marshal.Copy(data, chunk, 0, chunk.Length);   // 2: silence, whatever the buffer holds
                capture.ReleaseBuffer(frames);
                foreach (float v in chunk) peak = Math.Max(peak, Math.Abs(v));
                if (to != null) to.Write(chunk);
            }
            return peak;
        }

        // How many frames to write to have this many waiting.
        public int Room(int ahead)
        {
            int waiting;
            client.GetCurrentPadding(out waiting);
            return Math.Max(0, Math.Min(size, ahead) - waiting);
        }

        public void Write(float[] mix, int frames)
        {
            IntPtr data;
            render.GetBuffer(frames, out data);
            Marshal.Copy(mix, 0, data, frames * 2);
            render.ReleaseBuffer(frames, 0);
        }

        public void Dispose()
        {
            try { client.Stop(); } catch (Exception) { }   // already unplugged
            Marshal.ReleaseComObject(client);
        }
    }

    // Audio on its way from one device to another. Their clocks differ slightly, so it keeps a small reserve,
    // and skips ahead when that grows into a delay.
    class Ring
    {
        const int Reserve = 960, Most = 3840;   // 20 ms and 80 ms; less than this and voices crackle
        readonly float[] all = new float[AudioStream.Rate * 2];
        int start, count;   // in samples, two to a frame
        bool flowing;

        public void Write(float[] chunk)
        {
            int from = Math.Max(0, chunk.Length - all.Length);
            for (int i = from; i < chunk.Length; i++) all[(start + count + i - from) % all.Length] = chunk[i];
            count += chunk.Length - from;
            if (count > all.Length) { start = (start + count) % all.Length; count = all.Length; }
            if (count > Most * 2) Skip(count - Reserve * 2);
        }

        void Skip(int samples) { start = (start + samples) % all.Length; count -= samples; }

        // Adds this many frames to the mix, or what there is.
        public float AddTo(float[] mix, int frames, float gain)
        {
            if (!flowing && count < Reserve * 2) return 0;
            int n = Math.Min(count, frames * 2);
            flowing = n == frames * 2;
            float peak = 0;
            for (int i = 0; i < n; i++)
            {
                float v = all[(start + i) % all.Length] * gain;
                mix[i] += v;
                peak = Math.Max(peak, Math.Abs(v));
            }
            Skip(n);
            return peak;
        }

        public void Clear() { start = count = 0; flowing = false; }
    }

    static class CallMixer
    {
        // What to mix, set from the window and the deck. Levels are percentages.
        public static volatile string MicId = "";   // "" is Windows' default microphone
        public static volatile int MicLevel = 100, SoundLevel = 100;
        public static volatile bool MicMuted, SoundsMuted, Monitor;   // Monitor plays the mix back to you

        // What is going on, for the meters: 0 to 1.
        public static volatile float MicPeak, SoundPeak, OutPeak;
        public static volatile string Trouble, MicTrouble;
        public static bool Running { get { return running; } }
        public static bool Hearing { get { return running && hearing; } }

        class Voice
        {
            public byte[] Pcm;
            public int Rate, Channels;
            public double At;
            public bool Loop;
            public Func<bool> Stopped;
            public Action Ended;
        }

        static readonly object gate = new object();
        static readonly List<Voice> voices = new List<Voice>();
        static volatile bool running, hearing;
        static volatile string cableId, wantMic, wantEar;
        static ManualResetEvent stop;

        public static string CableId { get { return cableId; } }

        // The two ends of the cable: what HoboDeck plays into, and what Discord listens to.
        public static AudioOutputs.Device Cable(bool far)
        {
            return AudioOutputs.All(far ? 1 : 0).Find(d => IsCable(d.Name));
        }

        public static bool IsCable(string name)
        {
            return name.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CABLE Output", StringComparison.OrdinalIgnoreCase);
        }

        public static List<AudioOutputs.Device> Microphones()
        {
            return AudioOutputs.All(1).FindAll(d => !IsCable(d.Name));
        }

        public static void Start()
        {
            lock (gate)
            {
                if (stop != null) return;
                ManualResetEvent mine = stop = new ManualResetEvent(false);
                Trouble = "Starting";
                Watch();
                new Thread(() => Run(mine)) { IsBackground = true, Name = "call mixer", Priority = ThreadPriority.Highest }.Start();
                // Looking for devices takes a while, so it is kept away from the audio.
                new Thread(() => { while (!mine.WaitOne(2000)) Watch(); }) { IsBackground = true, Name = "call devices" }.Start();
            }
        }

        public static void Stop()
        {
            lock (gate)
            {
                if (stop == null) return;
                stop.Set();
                stop = null;
            }
        }

        // Decides which microphone and which ears to use. Never the cable: it would feed back into itself.
        static void Watch()
        {
            try
            {
                List<AudioOutputs.Device> mics = Microphones();
                string mic = null, want = MicId;
                if (want != "") mic = mics.Exists(m => m.Id == want) ? want : null;
                else
                {
                    foreach (int role in new[] { 2, 0 })
                    {
                        string id = AudioOutputs.DefaultId(1, role);
                        if (mic == null && mics.Exists(m => m.Id == id)) mic = id;
                    }
                    if (mic == null && mics.Count > 0) mic = mics[0].Id;
                }
                wantMic = mic;
                AudioOutputs.Device cable = Cable(false);
                cableId = cable == null ? null : cable.Id;
                string ear = SoundBoard.Main == "" ? AudioOutputs.CurrentId() : SoundBoard.Main;
                wantEar = ear == cableId ? null : ear;
            }
            catch (Exception e) { Log.Write("call devices: " + e.Message); }
        }

        // Adds a sound tile to the mix. Returns false when nothing is being mixed.
        public static bool Play(byte[] pcm, int rate, int channels, bool loop, Func<bool> stopped, Action ended)
        {
            lock (voices)
            {
                if (!running) return false;
                voices.Add(new Voice { Pcm = pcm, Rate = rate, Channels = channels, Loop = loop, Stopped = stopped, Ended = ended });
                return true;
            }
        }

        static void Run(ManualResetEvent mine)
        {
            string logged = null;
            do
            {
                string why = null;
                try { why = Mix(mine); }
                catch (Exception e) { why = Friendly(e); if (logged != why) Log.Write("call mixer: " + e.Message); }
                lock (voices)
                {
                    running = false;
                    foreach (Voice v in voices) End(v);
                    voices.Clear();
                }
                MicPeak = SoundPeak = OutPeak = 0;
                if (!mine.WaitOne(0)) Trouble = logged = why;
            }
            while (!mine.WaitOne(2000));
        }

        static string Friendly(Exception e)
        {
            int code = Marshal.GetHRForException(e);
            if (code == unchecked((int)0x80070005)) return "Windows is blocking microphone access";
            if (code == unchecked((int)0x8889000A)) return "Another app has taken the device for itself";
            return "The device could not be opened";
        }

        static void End(Voice v) { ThreadPool.QueueUserWorkItem(delegate { v.Ended(); }); }

        static string Mix(ManualResetEvent mine)
        {
            string cable = cableId;
            AudioOutputs.Device far = Cable(true);
            if (cable == null || far == null) return "VB-CABLE is not installed";
            AudioStream mic = null, back = null, ear = null;
            var micRing = new Ring();
            var earRing = new Ring();
            var mix = new float[AudioStream.Rate * 2];
            string micFailed = null, earFailed = null;   // not tried again until it is unplugged, or for a while
            DateTime retry = DateTime.MinValue;
            using (var ready = new AutoResetEvent(false))
            using (var to = new AudioStream(cable, false, ready))
            {
                try
                {
                    try { back = new AudioStream(far.Id, true, null); }
                    catch (Exception e) { Log.Write("call mixer: cannot meter the cable: " + e.Message); }
                    lock (voices) running = true;
                    Trouble = null;
                    Log.Write("call mixer on");
                    while (!mine.WaitOne(0))
                    {
                        ready.WaitOne(20);
                        if (cableId != cable) return "The cable was unplugged";
                        if (DateTime.UtcNow > retry) { micFailed = earFailed = null; retry = DateTime.UtcNow.AddSeconds(10); }

                        // Follow the chosen microphone as it comes and goes.
                        string want = wantMic;
                        if (mic != null && mic.Id != want) { mic.Dispose(); mic = null; micRing.Clear(); }
                        if (want == null) MicTrouble = "No microphone found";
                        else if (mic == null && micFailed != want)
                            try { mic = new AudioStream(want, true, null); MicTrouble = null; }
                            catch (Exception e) { micFailed = want; MicTrouble = Friendly(e); Log.Write("call microphone: " + e.Message); }
                        if (mic != null)
                            try { mic.Read(micRing); }
                            catch (Exception) { mic.Dispose(); mic = null; micRing.Clear(); MicTrouble = "The microphone was unplugged"; }

                        want = Monitor ? wantEar : null;
                        if (ear != null && ear.Id != want) { ear.Dispose(); ear = null; earRing.Clear(); }
                        if (want != null && ear == null && earFailed != want)
                            try { ear = new AudioStream(want, false, null); }
                            catch (Exception e) { earFailed = want; Log.Write("call monitor: " + e.Message); }
                        hearing = ear != null;

                        if (back != null) OutPeak = Fall(OutPeak, back.Read(ear == null ? null : earRing));

                        int frames = to.Room(1440);   // 30 ms ahead
                        if (frames > 0)
                        {
                            Array.Clear(mix, 0, frames * 2);
                            float loud = micRing.AddTo(mix, frames, MicMuted ? 0 : Gain(MicLevel));
                            MicPeak = Fall(MicPeak, loud);
                            SoundPeak = Fall(SoundPeak, AddSounds(mix, frames, SoundsMuted ? 0 : Gain(SoundLevel)));
                            Limit(mix, frames * 2);
                            to.Write(mix, frames);
                        }
                        if (ear != null)
                        {
                            frames = ear.Room(1920);
                            Array.Clear(mix, 0, frames * 2);
                            if (frames > 0)
                            {
                                earRing.AddTo(mix, frames, 1);
                                try { ear.Write(mix, frames); }
                                catch (COMException) { ear.Dispose(); ear = null; earRing.Clear(); }
                            }
                        }
                    }
                    Log.Write("call mixer off");
                    return null;
                }
                finally
                {
                    hearing = false;
                    foreach (AudioStream s in new[] { mic, back, ear }) if (s != null) s.Dispose();
                }
            }
        }

        // Squared, as ears notice changes less at the loud end. 200% is four times, for quiet microphones.
        public static float Gain(int percent) { return percent * percent / 10000f; }

        // Meters jump up and fall back slowly.
        static float Fall(float was, float now) { return Math.Max(now, was * 0.93f); }

        static float AddSounds(float[] mix, int frames, float gain)
        {
            float peak = 0;
            lock (voices)
                for (int n = voices.Count - 1; n >= 0; n--)
                {
                    Voice v = voices[n];
                    int total = v.Pcm.Length / (v.Channels * 2);
                    bool ended = v.Stopped();
                    double step = (double)v.Rate / AudioStream.Rate;
                    for (int i = 0; i < frames && !ended; i++)
                    {
                        int at = (int)v.At;
                        float part = (float)(v.At - at);
                        int next = at + 1 < total ? at + 1 : v.Loop ? 0 : at;
                        for (int c = 0; c < 2; c++)
                        {
                            int side = v.Channels == 1 ? 0 : c;
                            float s = (Sample(v, at, side) * (1 - part) + Sample(v, next, side) * part) * gain;
                            mix[i * 2 + c] += s;
                            peak = Math.Max(peak, Math.Abs(s));
                        }
                        v.At += step;
                        if (v.At >= total)
                        {
                            if (v.Loop) v.At -= total;
                            else ended = true;
                        }
                    }
                    if (ended) { voices.RemoveAt(n); End(v); }
                }
            return peak;
        }

        static float Sample(Voice v, int frame, int side)
        {
            int i = (frame * v.Channels + side) * 2;
            return (short)(v.Pcm[i] | v.Pcm[i + 1] << 8) / 32768f;
        }

        // Rounds off the top when a voice and a loud sound add up to too much, rather than crackling.
        static void Limit(float[] mix, int samples)
        {
            for (int i = 0; i < samples; i++)
            {
                float v = Math.Abs(mix[i]);
                if (v > 0.8f) mix[i] = Math.Sign(mix[i]) * (0.8f + 0.2f * (float)Math.Tanh((v - 0.8f) / 0.2f));
            }
        }
    }

    // What Discord had before the mixer took over its microphone, to put back.
    class VoiceBefore { public string Input; public bool Noise, Echo; }

    // Turns call audio on and off, and keeps Discord listening to the cable meanwhile.
    class CallAudio
    {
        readonly Config config;
        readonly Discord discord;   // null in the demo
        readonly object gate = new object();
        bool switched;   // done for this connection to Discord; after that, a change made in Discord is respected

        public CallAudio(Config config, Discord discord)
        {
            this.config = config;
            this.discord = discord;
            CallMixer.MicId = config.CallMic ?? "";
            CallMixer.MicLevel = config.CallMicLevel;
            CallMixer.SoundLevel = config.CallSoundLevel;
            CallMixer.MicMuted = config.CallMicMuted;
            CallMixer.SoundsMuted = config.CallSoundsMuted;
        }

        public void Set(bool on)
        {
            config.Change(c => c.CallOn = on);
            lock (gate) switched = false;
            if (!on) CallMixer.Monitor = false;
            // Discord goes back to the real microphone before the mix stops, so friends keep hearing you.
            if (on) CallMixer.Start();
            Follow();
            if (!on) CallMixer.Stop();
        }

        // Discord connected, or its settings changed.
        public void Follow()
        {
            VoiceSetup v = discord == null ? null : discord.Voice;
            lock (gate)
            {
                if (v == null) { switched = false; return; }
                if (config.CallOn) { if (!switched) switched = Switch(v, false); }
                else if (config.CallBefore != null)
                {
                    PutBack(v);
                    config.Change(c => c.CallBefore = null);
                }
            }
        }

        public void Fix()
        {
            VoiceSetup v = discord == null ? null : discord.Voice;
            if (v != null) lock (gate) switched = Switch(v, true);
        }

        // Leaving: Discord undoes an app's changes when it disconnects, but do not count on it.
        public void Leave()
        {
            VoiceSetup v = discord == null ? null : discord.Voice;
            if (v != null && config.CallOn && config.CallBefore != null) PutBack(v);
        }

        static AudioOutputs.Device CableIn(VoiceSetup v) { return v.Inputs.Find(d => CallMixer.IsCable(d.Name)); }

        static bool OnCable(VoiceSetup v)
        {
            AudioOutputs.Device cable = CableIn(v);
            return cable != null && v.InputId == cable.Id;
        }

        // again: the clean-up settings were already changed on this connection, so they are not the user's own.
        bool Switch(VoiceSetup v, bool again)
        {
            AudioOutputs.Device cable = CableIn(v);
            if (cable == null) return false;
            bool on = v.InputId == cable.Id;
            // Already on the cable, with nothing to go back to: turning this off must not leave Discord on a silent cable.
            if (on && config.CallBefore == null) config.Change(c => c.CallBefore = new VoiceBefore { Input = "default", Noise = v.Noise, Echo = v.Echo });
            if (on && !v.Noise && !v.Echo) return true;
            VoiceBefore old = again ? config.CallBefore : null;
            if (!on) config.Change(c => c.CallBefore = new VoiceBefore { Input = v.InputId, Noise = old != null ? old.Noise : v.Noise, Echo = old != null ? old.Echo : v.Echo });
            Log.Write("discord microphone: to the cable");
            // Both of these are meant to remove anything that is not a voice.
            return discord.SetInput(on ? null : cable.Id, false, false);
        }

        void PutBack(VoiceSetup v)
        {
            VoiceBefore b = config.CallBefore;
            Log.Write("discord microphone: put back");
            // Discord refuses the whole request if that microphone has been unplugged since, so then use its default.
            string input = v.Inputs.Exists(d => d.Id == b.Input) ? b.Input : "default";
            discord.SetInput(OnCable(v) ? input : null, b.Noise, b.Echo);
        }

        public enum Light { Off, Good, Warning }

        // One line on whether friends can hear the mix. fix: the Fix button would help.
        public string Status(out Light light, out bool fix)
        {
            fix = false;
            light = Light.Off;
            if (!config.CallOn) return "Off. Discord uses its own microphone.";
            light = Light.Warning;
            string trouble = CallMixer.Trouble;
            if (trouble != null) return trouble + ".";
            string mic = CallMixer.MicTrouble;
            if (discord == null || !config.DiscordReady)
            {
                light = Light.Good;
                return "Mixing. In your call app, choose CABLE Output as the microphone.";
            }
            VoiceSetup v = discord.Voice;
            if (v == null) return "Waiting for Discord.";
            if (CableIn(v) == null) return "Discord cannot see the cable yet. Restart Discord.";
            if (!OnCable(v)) { fix = true; return "Discord is using another microphone, so friends will not hear your sounds."; }
            if (discord.SelfMuted == true) return "You are muted in Discord, so friends hear nothing.";
            if (v.Noise) { fix = true; return "Discord's noise suppression is on, and may remove your sounds."; }
            if (mic != null) return mic + ". Sounds still go through.";
            if (v.PushToTalk) return "Push to talk is on: sounds are heard only while you hold the key.";
            light = Light.Good;
            return discord.ChannelName == null ? "Ready. Discord is listening to the mix." : "Live. Your call hears the mix.";
        }

        // The same for a tile.
        public string Short(out bool lit)
        {
            Light light;
            bool fix;
            Status(out light, out fix);
            lit = light == Light.Good;
            if (light != Light.Warning) return light == Light.Off ? "Off" : discord != null && discord.ChannelName != null ? "Live" : "Ready";
            if (fix) return "Tap: check Discord";
            return CallMixer.Trouble != null ? "Not working" : discord.Voice == null ? "No Discord" : discord.SelfMuted == true ? "Muted in Discord"
                 : CallMixer.MicTrouble != null ? "No microphone" : "Check the app";
        }

        public void SetLevels(string mic, int micLevel, bool micMuted, int soundLevel, bool soundsMuted)
        {
            CallMixer.MicId = mic;
            CallMixer.MicLevel = micLevel;
            CallMixer.MicMuted = micMuted;
            CallMixer.SoundLevel = soundLevel;
            CallMixer.SoundsMuted = soundsMuted;
            config.Change(c => { c.CallMic = mic; c.CallMicLevel = micLevel; c.CallMicMuted = micMuted; c.CallSoundLevel = soundLevel; c.CallSoundsMuted = soundsMuted; });
        }

        // A tap on one of the deck's level tiles: +, - or m.
        public void Tap(bool mic, char action)
        {
            if (action != '+' && action != '-' && action != 'm') return;
            int m = CallMixer.MicLevel, s = CallMixer.SoundLevel;
            bool mm = CallMixer.MicMuted, sm = CallMixer.SoundsMuted;
            if (mic) { mm = action == 'm' && !mm; m = Program.Step(m, action, 200); }
            else { sm = action == 'm' && !sm; s = Program.Step(s, action, 100); }
            SetLevels(CallMixer.MicId, m, mm, s, sm);
        }
    }

    // A level meter: green, then amber, then red close to the top.
    class Meter : Control
    {
        float level;

        public Meter() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true); }

        // 0 to 1. Drawn in decibels, from -54 to 0, as that is how loud it sounds.
        public void Show(float peak)
        {
            float at = peak <= 0.002f ? 0 : Math.Min(1, 1 + 20 * (float)Math.Log10(peak) / 54);
            if (Math.Abs(at - level) < 0.004f) return;
            level = at;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.FromArgb(226, 228, 235));
            int lit = (int)(Width * level);
            var parts = new[] { 0f, 0.72f, 0.92f, 1f };
            var colours = new[] { Color.FromArgb(45, 170, 90), Color.FromArgb(235, 160, 30), Color.FromArgb(220, 60, 60) };
            for (int i = 0; i < 3; i++)
            {
                int from = (int)(Width * parts[i]), to = Math.Min(lit, (int)(Width * parts[i + 1]));
                if (to > from) using (var b = new SolidBrush(colours[i])) e.Graphics.FillRectangle(b, from, 0, to - from, Height);
            }
        }
    }
}
