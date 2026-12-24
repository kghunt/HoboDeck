// Installs the built-in firmware by talking to the ESP32's ROM bootloader directly.
// Protocol: https://docs.espressif.com/projects/esptool/en/latest/esp32/advanced-topics/serial-protocol.html
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Ports;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace HoboDeck
{
    static class Firmware
    {
        public const int Version = 20;   // raise together with FIRMWARE_VERSION in the sketch

        // The whole flash image from address 0.
        public static byte[] Image()
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("firmware.bin"))
            using (var m = new MemoryStream())
            {
                s.CopyTo(m);
                return m.ToArray();
            }
        }
    }

    // Sends new firmware to a running deck, which checks it and restarts into it. See receiveUpdate in the sketch.
    static class UsbUpdate
    {
        public const int Since = 13;     // the first firmware that can do this
        const int BlockSize = 2048, Baud = 460800, AppStart = 0x10000;

        // Returns false if the deck did not take up the offer, in which case nothing has changed.
        public static bool Run(Stream s, Action<int> setBaud, byte[] image, Action<string> status, Action<int> progress)
        {
            var app = new byte[image.Length - AppStart];
            Array.Copy(image, AppStart, app, 0, app.Length);
            string md5;
            using (MD5 m = MD5.Create()) md5 = BitConverter.ToString(m.ComputeHash(app)).Replace("-", "").ToLowerInvariant();
            byte[] ask = Encoding.ASCII.GetBytes("\nUPDATE\t" + app.Length + "\t" + md5 + "\n");
            s.Write(ask, 0, ask.Length);
            string answer = Answer(s);
            if (answer != "READY") { Log.Write("flash: no update over USB (" + (answer ?? "no answer") + ")"); return false; }

            status("Installing. Do not unplug the deck.");
            setBaud(Baud);
            Thread.Sleep(100);
            int blocks = (app.Length + BlockSize - 1) / BlockSize, resent = 0;
            for (int i = 0; i < blocks; i++)
            {
                byte[] b = Block(app, i);
                for (int attempt = 1; ; attempt++)
                {
                    s.Write(b, 0, b.Length);
                    char r = Reply(s, 3000);
                    if (r == 'K' && i < blocks - 1) break;
                    if (r == 'D' && i == blocks - 1) break;
                    if (r == 'E' || attempt == 6) throw new IOException("The update did not finish, so the deck still has its old firmware.");
                    resent++;
                }
                progress(100 * (i + 1) / blocks);
            }
            Log.Write("flash: verified, " + app.Length + " bytes, " + resent + " blocks resent");
            status("Restarting the deck");
            return true;
        }

        static byte[] Block(byte[] app, int i)
        {
            var b = new byte[4 + BlockSize + 4];
            BitConverter.GetBytes(i).CopyTo(b, 0);
            for (int j = 0; j < BlockSize; j++)
            {
                int at = i * BlockSize + j;
                b[4 + j] = at < app.Length ? app[at] : (byte)0xFF;
            }
            BitConverter.GetBytes(Crc32(b, 4 + BlockSize)).CopyTo(b, 4 + BlockSize);
            return b;
        }

        public static uint Crc32(byte[] data, int length)
        {
            uint c = 0xFFFFFFFF;
            for (int i = 0; i < length; i++)
            {
                c ^= data[i];
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? c >> 1 ^ 0xEDB88320 : c >> 1;
            }
            return ~c;
        }

        // Waits for the deck's UPDATE line, skipping anything else it was already sending.
        static string Answer(Stream s)
        {
            var line = new StringBuilder();
            DateTime end = DateTime.UtcNow.AddSeconds(3);
            while (true)
            {
                int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0) return null;
                s.ReadTimeout = left;
                int b;
                try { b = s.ReadByte(); } catch (TimeoutException) { return null; }
                if (b < 0) return null;
                if (b != '\n') { line.Append((char)b); continue; }
                string text = line.ToString().Trim();
                line.Clear();
                if (text.StartsWith("UPDATE\t")) return text.Substring(7);
            }
        }

        // K, N, D or E; N if nothing came, as the block has to be sent again either way.
        static char Reply(Stream s, int timeoutMs)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0) return 'N';
                s.ReadTimeout = left;
                int b;
                try { b = s.ReadByte(); } catch (TimeoutException) { return 'N'; }
                if (b == 'K' || b == 'N' || b == 'D' || b == 'E') return (char)b;
            }
        }
    }

    class Flasher
    {
        const int BlockSize = 0x400, FastBaud = 460800;
        // Bootloader and partition table, then OTA data and app. The gap holds saved settings.
        static readonly int[][] Regions = { new[] { 0x1000, 0x9000 }, new[] { 0xE000, int.MaxValue } };

        public Action<string> Status = delegate { };
        public Action<int> Progress = delegate { };
        public volatile bool Cancelled;
        public Func<string, WifiStream> OpenWifi;

        SerialPort port;

        // overUsb: the deck's own firmware can take the update, so no buttons are needed.
        public void Run(string portName, bool overUsb)
        {
            byte[] image = Firmware.Image();
            if (portName.StartsWith(Wifi.Prefix))
            {
                Status("Asking the deck to update...");
                using (WifiStream s = OpenWifi(portName))
                    if (!UsbUpdate.Run(s, b => { }, image, Status, Progress)) throw new IOException("The deck did not take the update. Plug it into this PC and try again.");
                return;
            }
            using (port = new SerialPort(portName, 115200))
            {
                port.DtrEnable = port.RtsEnable = false;
                port.WriteTimeout = 3000;
                port.ReadBufferSize = 16384;
                port.Open();
                if (overUsb)
                {
                    Status("Asking the deck to update...");
                    if (UsbUpdate.Run(port.BaseStream, b => port.BaudRate = b, image, Status, Progress)) return;
                }
                Connect();

                uint magic = BitConverter.ToUInt32(Command(0x0A, Words(0x40001000), 0, 1000), 0);
                if (magic != 0x00F01D83) throw new IOException("This is not an ESP32 board, so nothing was written.");

                Status("Installing. Do not unplug the deck.");
                Command(0x0F, Words(FastBaud, 0), 0, 1000);
                port.BaudRate = FastBaud;
                Thread.Sleep(50);
                port.DiscardInBuffer();
                Command(0x0D, Words(0, 0), 0, 3000);                                        // attach flash
                Command(0x0B, Words(0, 4 << 20, 0x10000, 0x1000, 0x100, 0xFFFF), 0, 3000);  // 4 MB geometry

                int total = 0, done = 0;
                foreach (int[] r in Regions) total += Math.Min(r[1], image.Length) - r[0];
                foreach (int[] r in Regions)
                {
                    var data = new byte[Math.Min(r[1], image.Length) - r[0]];
                    Array.Copy(image, r[0], data, 0, data.Length);
                    WriteRegion(r[0], data, n => Progress((int)(100L * (done + n) / total)));
                    done += data.Length;
                }

                Status("Restarting the deck");
                port.RtsEnable = true;
                Thread.Sleep(100);
                port.RtsEnable = false;
            }
        }

        void WriteRegion(int address, byte[] data, Action<int> written)
        {
            int blocks = (data.Length + BlockSize - 1) / BlockSize;
            Command(0x02, Words((uint)data.Length, (uint)blocks, BlockSize, (uint)address), 0, 30000);  // erases
            for (int i = 0; i < blocks; i++)
            {
                var packet = new byte[16 + BlockSize];
                Words(BlockSize, (uint)i, 0, 0).CopyTo(packet, 0);
                uint check = 0xEF;
                for (int j = 0; j < BlockSize; j++)
                {
                    int at = i * BlockSize + j;
                    byte b = at < data.Length ? data[at] : (byte)0xFF;
                    packet[16 + j] = b;
                    check ^= b;
                }
                Command(0x03, packet, check, 5000);
                written(Math.Min((i + 1) * BlockSize, data.Length));
            }

            byte[] reply = Command(0x13, Words((uint)address, (uint)data.Length, 0, 0), 0, 10000);
            string actual = Encoding.ASCII.GetString(reply, 4, 32), expected;
            using (MD5 md5 = MD5.Create())
                expected = BitConverter.ToString(md5.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
            if (actual.ToLowerInvariant() != expected) throw new IOException("The firmware did not verify. Please try again.");
            Log.Write("flash 0x" + address.ToString("x") + " verified, " + data.Length + " bytes");
        }

        void Connect()
        {
            Status("Looking for the deck's bootloader...");
            // Works on boards whose auto-reset circuit is reliable.
            for (int i = 0; i < 2; i++)
            {
                port.DtrEnable = false;
                port.RtsEnable = true;
                Thread.Sleep(100);
                port.DtrEnable = true;
                port.RtsEnable = false;
                Thread.Sleep(i == 0 ? 50 : 400);
                port.DtrEnable = false;
                if (Sync()) return;
            }

            // From here on leave the reset lines alone, so the buttons are in charge.
            Status("On the deck: hold BOOT, tap RST, then let go of BOOT.");
            DateTime end = DateTime.UtcNow.AddMinutes(5);
            while (DateTime.UtcNow < end)
            {
                if (Cancelled) throw new OperationCanceledException();
                if (Sync()) return;
                Thread.Sleep(150);
            }
            throw new IOException("The deck did not enter install mode.");
        }

        bool Sync()
        {
            var data = new byte[36];
            new byte[] { 7, 7, 0x12, 0x20 }.CopyTo(data, 0);
            for (int i = 4; i < 36; i++) data[i] = 0x55;
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    port.DiscardInBuffer();
                    Command(0x08, data, 0, 150);
                    Thread.Sleep(100);          // it answers a sync several times over
                    port.DiscardInBuffer();
                    return true;
                }
                catch (TimeoutException) { }
            }
            return false;
        }

        static byte[] Words(params uint[] words)
        {
            var b = new byte[words.Length * 4];
            for (int i = 0; i < words.Length; i++) BitConverter.GetBytes(words[i]).CopyTo(b, i * 4);
            return b;
        }

        // Sends one command; returns the reply's value word followed by its payload.
        byte[] Command(byte op, byte[] data, uint check, int timeoutMs)
        {
            var body = new List<byte> { 0, op, (byte)data.Length, (byte)(data.Length >> 8) };
            body.AddRange(BitConverter.GetBytes(check));
            body.AddRange(data);
            byte[] frame = Encode(body);
            port.Write(frame, 0, frame.Length);

            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                byte[] r = ReadFrame(end);
                if (r.Length < 12 || r[0] != 1 || r[1] != op) continue;
                int size = r[2] | r[3] << 8;
                if (r.Length < 8 + size || size < 4) continue;
                // The ESP32 ROM ends every reply with four status bytes.
                if (r[8 + size - 4] != 0)
                    throw new IOException("The deck refused a command (0x" + op.ToString("x2") + ", error " + r[8 + size - 3] + ").");
                var result = new byte[size];
                Array.Copy(r, 4, result, 0, size);
                return result;
            }
        }

        public static byte[] Encode(List<byte> body)
        {
            var o = new List<byte> { 0xC0 };
            foreach (byte b in body)
            {
                if (b == 0xC0) { o.Add(0xDB); o.Add(0xDC); }
                else if (b == 0xDB) { o.Add(0xDB); o.Add(0xDD); }
                else o.Add(b);
            }
            o.Add(0xC0);
            return o.ToArray();
        }

        byte[] ReadFrame(DateTime end)
        {
            var o = new List<byte>();
            bool inside = false, escaped = false;
            while (true)
            {
                int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0) throw new TimeoutException("The deck stopped answering.");
                port.ReadTimeout = left;
                byte b = (byte)port.ReadByte();
                if (b == 0xC0)
                {
                    if (inside && o.Count > 0) return o.ToArray();
                    inside = true;
                }
                else if (!inside) continue;
                else if (escaped) { o.Add(b == 0xDC ? (byte)0xC0 : (byte)0xDB); escaped = false; }
                else if (b == 0xDB) escaped = true;
                else o.Add(b);
            }
        }
    }

    class FlashForm : Form
    {
        readonly Decks decks;
        readonly ComboBox ports = new ComboBox { Location = new Point(70, 15), Width = 110, DropDownStyle = ComboBoxStyle.DropDownList };
        readonly Label status = new Label { Location = new Point(16, 52), Size = new Size(390, 40) };
        readonly ProgressBar bar = new ProgressBar { Location = new Point(16, 98), Size = new Size(388, 20) };
        readonly Button go = new Button { Location = new Point(304, 132), Size = new Size(100, 30), Text = "Install" };
        Flasher flasher;
        bool useButtons;   // an update over USB failed, so go through the bootloader next time

        bool OverUsb(string port) { Deck d = decks.On(port); return !useButtons && d != null && d.Version >= UsbUpdate.Since; }

        void Describe()
        {
            string port = (string)ports.SelectedItem;
            status.Text = port != null && OverUsb(port) ? "Puts firmware " + Firmware.Version + " on your deck. There are no buttons to press."
                                                        : "This replaces everything on the board at the chosen port.";
        }

        public FlashForm(Decks decks, bool startNow, string port)
        {
            this.decks = decks;
            Text = "HoboDeck - Install firmware";
            ClientSize = new Size(420, 176);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);
            foreach (string p in Decks.Candidates()) ports.Items.Add(p);
            foreach (Deck d in decks.Now) if (d.OnWifi) ports.Items.Add(d.Name);
            ports.FormattingEnabled = true;
            ports.Format += delegate(object s, ListControlConvertEventArgs e) { if (((string)e.ListItem).StartsWith(Wifi.Prefix)) e.Value = "Wi-Fi"; };
            if (port != null) ports.SelectedItem = port;
            else if (ports.Items.Count == 1) ports.SelectedIndex = 0;
            go.Enabled = ports.SelectedIndex >= 0;
            ports.SelectedIndexChanged += delegate { go.Enabled = true; Describe(); };
            if (ports.Items.Count == 0) status.Text = "No deck found. Plug it in and open this window again.";
            else Describe();
            go.Click += delegate { Begin(); };
            FormClosing += delegate(object s, FormClosingEventArgs e) {
                if (flasher == null) return;
                if (bar.Value > 0) e.Cancel = true;   // never abandon a half-written board
                else flasher.Cancelled = true;
            };
            Controls.AddRange(new Control[] { new Label { Location = new Point(16, 18), AutoSize = true, Text = "Port" }, ports, status, bar, go });
            if (startNow) Shown += delegate { if (go.Enabled) Begin(); };
            Theme.Apply(this, "Install firmware", "Puts the HoboDeck software on the deck over USB");
        }

        void Ui(Action a)
        {
            try { BeginInvoke(a); }
            catch (InvalidOperationException) { }   // window already closed
        }

        void Begin()
        {
            string port = (string)ports.SelectedItem;
            go.Enabled = ports.Enabled = false;
            bool overUsb = OverUsb(port);   // before the link is paused
            flasher = new Flasher { OpenWifi = decks.OpenWifi };
            flasher.Status = s => { Log.Write("flash: " + s); Ui(() => status.Text = s); };
            int shown = -1;
            flasher.Progress = n => { if (n != shown) { shown = n; Ui(() => bar.Value = n); } };
            new Thread(() => {
                string result;
                try
                {
                    decks.WithPort(port, () => flasher.Run(port, overUsb));
                    result = "Done. The deck is ready to use.";
                }
                catch (Exception e)
                {
                    result = e.Message;
                    if (overUsb && !port.StartsWith(Wifi.Prefix)) { useButtons = true; result += " Click Install to try again using the buttons."; }
                }
                Log.Write("flash: " + result);
                Ui(() => {
                    flasher = null;
                    bar.Value = 0;
                    status.Text = result;
                    go.Enabled = ports.Enabled = true;
                });
            }) { IsBackground = true, Name = "flash" }.Start();
        }
    }
}
