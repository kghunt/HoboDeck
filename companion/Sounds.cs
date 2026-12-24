// The soundboard: decodes sound files with Windows' own decoders and plays them on one or two outputs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace HoboDeck
{
    // A sound tile's setting: the file, the volume, what a second tap does and, if it is cut, the start and end in seconds, one per line.
    class SoundTile
    {
        public string File = "", Again = "";   // Again: "" stops it, "restart" starts it over, "loop" repeats until tapped
        public int Volume = 100;               // percent
        public double From, To;                // seconds into the file; To is 0 for the end of it

        public static readonly string[] AgainArgs = { "", "restart", "loop" };
        public static readonly string[] AgainNames = { "Tap again to stop", "Tap again to restart", "Loop until tapped" };

        public static SoundTile Parse(string arg)
        {
            string[] l = (arg ?? "").Replace("\r", "").Split('\n');
            var s = new SoundTile { File = l[0].Trim().Trim('"') };
            int v;
            if (l.Length > 1 && int.TryParse(l[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) s.Volume = Math.Max(0, Math.Min(100, v));
            if (l.Length > 2 && Array.IndexOf(AgainArgs, l[2].Trim()) >= 0) s.Again = l[2].Trim();
            if (l.Length > 3) s.From = Seconds(l[3]);
            if (l.Length > 4) s.To = Seconds(l[4]);
            if (s.To > 0 && s.To <= s.From) s.From = s.To = 0;
            return s;
        }

        static double Seconds(string text)
        {
            double v;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v > 0 && v <= 600 ? v : 0;
        }

        public override string ToString()
        {
            return File + "\n" + Volume + "\n" + Again + (From > 0 || To > 0 ? "\n" + From.ToString("0.##", CultureInfo.InvariantCulture) + "\n" + To.ToString("0.##", CultureInfo.InvariantCulture) : "");
        }
    }

    static class SoundBoard
    {
        public const string Filter = "Sounds|*.wav;*.mp3;*.m4a;*.aac;*.wma;*.flac;*.ogg;*.opus|All files|*.*";

        // Output device ids: "" for Main is Windows' default output, "" for Also is none.
        public static volatile string Main = "", Also = "";
        public static Action Changed = delegate { };   // a sound started or ended

        class Clip { public byte[] Pcm; public int Rate, Channels; public DateTime Stamp; }
        class Playing { public volatile bool Stop; public int Left; }

        static readonly object gate = new object();
        static readonly Dictionary<string, List<Playing>> playing = new Dictionary<string, List<Playing>>();
        static readonly Dictionary<string, Clip> cache = new Dictionary<string, Clip>(StringComparer.OrdinalIgnoreCase);

        public static bool IsPlaying(string id) { lock (gate) return playing.ContainsKey(id); }

        // Plays or stops a tile's sound. Returns a short note for the tile if it cannot, or null.
        public static string Tap(string id, string arg)
        {
            SoundTile s = SoundTile.Parse(arg);
            bool was = IsPlaying(id);
            if (was) Stop(id);
            if (was && s.Again != "restart") return null;
            if (s.File == "") return "No file";
            if (!File.Exists(s.File)) return "No such file";
            Clip clip;
            try { clip = Load(s.File); }
            catch (Exception e) { Log.Write("sound: " + e.Message); return "Can't play"; }
            if (clip.Pcm.Length == 0) return "Empty file";

            byte[] whole = Cut(clip.Pcm, clip.Rate, clip.Channels, s.From, s.To);
            if (whole.Length == 0) return "Nothing left";   // the file is shorter than it was
            byte[] pcm = Scale(whole, s.Volume);
            // While call audio is on the mixer sends the sound to the call, so nothing else may play into its cable.
            // It also plays the whole mix back while you listen in, and hearing the sound twice would be no use.
            string cable = CallMixer.Running ? CallMixer.CableId : null;
            var devices = new List<int>();
            int main = Main == "" ? -1 : DeviceNumber(Main);   // -1 is the default output, also used if the chosen one is unplugged
            if (cable == null || !CallMixer.Hearing && (main >= 0 ? Main : AudioOutputs.CurrentId()) != cable) devices.Add(main);
            if (Also != "" && Also != cable)
            {
                int also = DeviceNumber(Also);
                bool same = also == main || main == -1 && Also == AudioOutputs.CurrentId();
                if (also >= 0 && !same) devices.Add(also);
            }
            var p = new Playing { Left = devices.Count + 1 };   // one more for the call
            lock (gate)
            {
                List<Playing> list;
                if (!playing.TryGetValue(id, out list)) playing[id] = list = new List<Playing>();
                list.Add(p);
            }
            if (!CallMixer.Play(pcm, clip.Rate, clip.Channels, s.Again == "loop", () => p.Stop, () => Ended(id, p))) Ended(id, p);
            foreach (int d in devices)
            {
                int device = d;
                new Thread(() => {
                    try { PlayOn(device, pcm, clip, s.Again == "loop", p); }
                    catch (Exception e) { Log.Write("sound: " + e.Message); }
                    Ended(id, p);
                }) { IsBackground = true, Name = "sound" }.Start();
            }
            return null;
        }

        // One of the places a sound was playing has finished; when they all have, its tile goes out.
        static void Ended(string id, Playing p)
        {
            bool all = false;
            lock (gate)
            {
                List<Playing> list;
                if (--p.Left == 0 && playing.TryGetValue(id, out list))
                {
                    list.Remove(p);
                    if (list.Count == 0) { playing.Remove(id); all = true; }
                }
            }
            if (all) Changed();
        }

        public static void Stop(string id)
        {
            lock (gate)
            {
                List<Playing> list;
                if (!playing.TryGetValue(id, out list)) return;
                foreach (Playing p in list) p.Stop = true;
                playing.Remove(id);
            }
        }

        public static void StopAll()
        {
            lock (gate)
            {
                foreach (List<Playing> list in playing.Values) foreach (Playing p in list) p.Stop = true;
                playing.Clear();
            }
        }

        // The part between two times. A cut in the middle of a sound would click, so it fades over a few milliseconds.
        public static byte[] Cut(byte[] pcm, int rate, int channels, double from, double to)
        {
            if (from <= 0 && to <= 0) return pcm;
            int frame = channels * 2, frames = pcm.Length / frame;
            int start = (int)Math.Min(frames, Math.Round(from * rate)), end = to > 0 ? (int)Math.Min(frames, Math.Round(to * rate)) : frames;
            if (end <= start) return new byte[0];
            var part = new byte[(end - start) * frame];
            Buffer.BlockCopy(pcm, start * frame, part, 0, part.Length);
            int fade = Math.Min(rate / 200, (end - start) / 2);
            for (int i = 0; i < fade; i++)
                for (int c = 0; c < channels; c++)
                {
                    if (start > 0) Quieter(part, (i * channels + c) * 2, i, fade);
                    if (end < frames) Quieter(part, ((end - start - 1 - i) * channels + c) * 2, i, fade);
                }
            return part;
        }

        static void Quieter(byte[] pcm, int at, int part, int of)
        {
            int v = (short)(pcm[at] | pcm[at + 1] << 8) * part / of;
            pcm[at] = (byte)v;
            pcm[at + 1] = (byte)(v >> 8);
        }

        // How loud a file is along its length, from 0 to 1, for drawing. Null when there is nothing in it.
        public static float[] Shape(string path, int points, out double seconds)
        {
            Clip c = Load(path);
            int frame = c.Channels * 2, frames = c.Pcm.Length / frame;
            seconds = (double)frames / c.Rate;
            if (frames == 0) return null;
            var shape = new float[points];
            float most = 0;
            for (int p = 0; p < points; p++)
            {
                long a = (long)frames * p / points, b = Math.Max(a + 1, (long)frames * (p + 1) / points), step = Math.Max(1, (b - a) / 400);
                int top = 0;
                for (long i = a; i < b && i < frames; i += step) top = Math.Max(top, Math.Abs((int)(short)(c.Pcm[i * frame] | c.Pcm[i * frame + 1] << 8)));
                shape[p] = top / 32768f;
                most = Math.Max(most, shape[p]);
            }
            // A quiet file would otherwise be a flat line.
            if (most > 0) for (int p = 0; p < points; p++) shape[p] /= most;
            return shape;
        }

        static byte[] Scale(byte[] pcm, int percent)
        {
            if (percent >= 100) return pcm;
            // Squared, as ears notice changes less at the loud end.
            int gain = percent * percent * 65536 / 10000;
            var result = new byte[pcm.Length];
            for (int i = 0; i + 1 < pcm.Length; i += 2)
            {
                int v = (short)(pcm[i] | pcm[i + 1] << 8);
                v = (int)((long)v * gain >> 16);
                result[i] = (byte)v;
                result[i + 1] = (byte)(v >> 8);
            }
            return result;
        }

        // Short clips are kept decoded, so they start at once.
        static Clip Load(string path)
        {
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            Clip c;
            lock (cache) if (cache.TryGetValue(path, out c) && c.Stamp == stamp) return c;
            c = Decode(path);
            c.Stamp = stamp;
            if (c.Pcm.Length < 8 << 20)
                lock (cache)
                {
                    if (cache.Count >= 24) cache.Clear();
                    cache[path] = c;
                }
            return c;
        }

        // ---- Playing, through waveOut ----

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct WAVEFORMATEX { public short Tag, Channels; public int Rate, BytesPerSecond; public short BlockAlign, Bits, Extra; }

        [StructLayout(LayoutKind.Sequential)]
        struct WAVEHDR { public IntPtr Data; public int Length, Recorded; public IntPtr User; public int Flags, Loops; public IntPtr Next, Reserved; }

        [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr handle, IntPtr device, ref WAVEFORMATEX format, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr handle);
        [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr handle);
        [DllImport("winmm.dll")] static extern int waveOutGetNumDevs();
        [DllImport("winmm.dll")] static extern int waveOutMessage(IntPtr device, int message, out int value, IntPtr unused);
        [DllImport("winmm.dll")] static extern int waveOutMessage(IntPtr device, int message, IntPtr buffer, IntPtr size);

        static void PlayOn(int device, byte[] pcm, Clip clip, bool loop, Playing p)
        {
            var format = new WAVEFORMATEX {
                Tag = 1, Channels = (short)clip.Channels, Rate = clip.Rate, Bits = 16,
                BlockAlign = (short)(clip.Channels * 2), BytesPerSecond = clip.Rate * clip.Channels * 2
            };
            IntPtr handle;
            int error = waveOutOpen(out handle, new IntPtr(device), ref format, IntPtr.Zero, IntPtr.Zero, 0);
            if (error != 0) throw new InvalidOperationException("the output could not be opened (" + error + ")");
            int size = Marshal.SizeOf(typeof(WAVEHDR));
            IntPtr data = Marshal.AllocHGlobal(pcm.Length), header = Marshal.AllocHGlobal(size);
            bool free = false;
            try
            {
                Marshal.Copy(pcm, 0, data, pcm.Length);
                Marshal.StructureToPtr(new WAVEHDR { Data = data, Length = pcm.Length }, header, false);
                error = waveOutPrepareHeader(handle, header, size);
                if (error == 0 && loop)
                {
                    var h = (WAVEHDR)Marshal.PtrToStructure(header, typeof(WAVEHDR));
                    h.Flags |= 4 | 8;   // the loop begins and ends in this block
                    h.Loops = -1;
                    Marshal.StructureToPtr(h, header, false);
                }
                if (error == 0) error = waveOutWrite(handle, header, size);
                if (error != 0) throw new InvalidOperationException("the output refused the sound (" + error + ")");
                int flags = (int)Marshal.OffsetOf(typeof(WAVEHDR), "Flags");
                while (!p.Stop && (Marshal.ReadInt32(header, flags) & 1) == 0) Thread.Sleep(20);
            }
            finally
            {
                waveOutReset(handle);
                waveOutUnprepareHeader(handle, header, size);
                free = waveOutClose(handle) == 0;
                // If the driver still holds the memory, leaking it is safer than freeing it.
                if (free) { Marshal.FreeHGlobal(data); Marshal.FreeHGlobal(header); }
            }
        }

        // waveOut numbers its devices; this finds the one with a given Core Audio id, or -1.
        public static int DeviceNumber(string id)
        {
            int count = waveOutGetNumDevs();
            for (int i = 0; i < count; i++)
            {
                int bytes;
                if (waveOutMessage(new IntPtr(i), 0x812, out bytes, IntPtr.Zero) != 0 || bytes <= 0) continue;
                IntPtr buffer = Marshal.AllocHGlobal(bytes);
                try
                {
                    if (waveOutMessage(new IntPtr(i), 0x811, buffer, new IntPtr(bytes)) == 0 &&
                        string.Equals(Marshal.PtrToStringUni(buffer), id, StringComparison.OrdinalIgnoreCase)) return i;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return -1;
        }

        // ---- Decoding, through Media Foundation ----

        [DllImport("mfplat.dll")] static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll", PreserveSig = false)] static extern void MFCreateMediaType(out IMFMediaType type);
        [DllImport("mfreadwrite.dll", PreserveSig = false)]
        static extern void MFCreateSourceReaderFromURL([MarshalAs(UnmanagedType.LPWStr)] string url, IntPtr attributes, out IMFSourceReader reader);

        static readonly Guid MajorType = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), SubType = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        static readonly Guid AudioType = new Guid("73647561-0000-0010-8000-00AA00389B71"), Pcm = new Guid("00000001-0000-0010-8000-00AA00389B71");
        static readonly Guid SampleRate = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba"), ChannelCount = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        static readonly Guid SampleBits = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
        const int AllStreams = unchecked((int)0xFFFFFFFE), FirstAudio = unchecked((int)0xFFFFFFFD);
        static bool started;

        static Clip Decode(string path)
        {
            lock (cache) if (!started) { Marshal.ThrowExceptionForHR(MFStartup(0x20070, 0)); started = true; }
            IMFSourceReader reader;
            MFCreateSourceReaderFromURL(path, IntPtr.Zero, out reader);
            try
            {
                reader.SetStreamSelection(AllStreams, false);
                reader.SetStreamSelection(FirstAudio, true);
                IMFMediaType want, got;
                MFCreateMediaType(out want);
                Guid key = MajorType, value = AudioType;
                want.SetGUID(ref key, ref value);
                key = SubType; value = Pcm;
                want.SetGUID(ref key, ref value);
                key = SampleBits;
                want.SetUINT32(ref key, 16);
                reader.SetCurrentMediaType(FirstAudio, IntPtr.Zero, want);
                reader.GetCurrentMediaType(FirstAudio, out got);
                int rate, channels, bits;
                key = SampleRate; got.GetUINT32(ref key, out rate);
                key = ChannelCount; got.GetUINT32(ref key, out channels);
                key = SampleBits; got.GetUINT32(ref key, out bits);
                if (bits != 16) throw new InvalidOperationException("unsupported sound format");

                var pcm = new MemoryStream();
                long limit = 600L * rate * channels * 2;   // ten minutes is plenty for a tile
                while (pcm.Length < limit)
                {
                    int stream, flags;
                    long time;
                    IMFSample sample;
                    reader.ReadSample(FirstAudio, 0, out stream, out flags, out time, out sample);
                    if (sample != null)
                    {
                        IMFMediaBuffer buffer;
                        sample.ConvertToContiguousBuffer(out buffer);
                        IntPtr p;
                        int max, length;
                        buffer.Lock(out p, out max, out length);
                        var chunk = new byte[length];
                        Marshal.Copy(p, chunk, 0, length);
                        buffer.Unlock();
                        pcm.Write(chunk, 0, length);
                        Marshal.ReleaseComObject(buffer);
                        Marshal.ReleaseComObject(sample);
                    }
                    if ((flags & 2) != 0) break;   // end of the file
                }
                byte[] data = pcm.ToArray();
                if (channels > 2) { data = FirstTwo(data, channels); channels = 2; }
                return new Clip { Pcm = data, Rate = rate, Channels = channels };
            }
            finally { Marshal.ReleaseComObject(reader); }
        }

        // Front left and right of a surround file.
        static byte[] FirstTwo(byte[] pcm, int channels)
        {
            int frame = channels * 2, frames = pcm.Length / frame;
            var result = new byte[frames * 4];
            for (int i = 0; i < frames; i++) Buffer.BlockCopy(pcm, i * frame, result, i * 4, 4);
            return result;
        }

        // Only the methods used are spelled out; the rest keep the COM tables in order.
        [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFMediaType
        {
            void GetItem(); void GetItemType(); void CompareItem(); void Compare();
            void GetUINT32(ref Guid key, out int value);
            void GetUINT64(); void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString();
            void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
            void SetUINT32(ref Guid key, int value);
            void SetUINT64(); void SetDouble();
            void SetGUID(ref Guid key, ref Guid value);
        }

        [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFSourceReader
        {
            void GetStreamSelection();
            void SetStreamSelection(int stream, [MarshalAs(UnmanagedType.Bool)] bool on);
            void GetNativeMediaType();
            void GetCurrentMediaType(int stream, out IMFMediaType type);
            void SetCurrentMediaType(int stream, IntPtr reserved, IMFMediaType type);
            void SetCurrentPosition();
            void ReadSample(int stream, int control, out int actual, out int flags, out long time, out IMFSample sample);
        }

        [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFSample
        {
            // The 30 methods of IMFAttributes come first.
            void A01(); void A02(); void A03(); void A04(); void A05(); void A06(); void A07(); void A08(); void A09(); void A10();
            void A11(); void A12(); void A13(); void A14(); void A15(); void A16(); void A17(); void A18(); void A19(); void A20();
            void A21(); void A22(); void A23(); void A24(); void A25(); void A26(); void A27(); void A28(); void A29(); void A30();
            void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime(); void SetSampleTime();
            void GetSampleDuration(); void SetSampleDuration(); void GetBufferCount(); void GetBufferByIndex();
            void ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
        }

        [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFMediaBuffer
        {
            void Lock(out IntPtr data, out int max, out int length);
            void Unlock();
        }
    }
}
