// A deck on Wi-Fi: finding it on the network, the encrypted link to it, and the window that sets it up over USB.
// WifiLink.h, in the deck's firmware, is the other end and explains the protocol.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace HoboDeck
{
    // A deck that has been set up for Wi-Fi with this PC.
    class PairedDeck { public string Id, Address; public byte[] Key; }

    // The other end has somebody without the key, or a deck that was since paired with another PC.
    class WrongKeyException : IOException { public WrongKeyException() : base("the deck did not accept this PC's key") { } }

    // What goes over the link is a stream of bytes, as over USB, so firmware can be sent through it too.
    class WifiStream : Stream
    {
        public const int Port = 47800, Most = 2048;   // Most: bytes of text in one frame, which is all the deck has room for

        readonly Socket socket;
        readonly byte[] outMac, inMac;
        readonly Aes outAes, inAes;
        long outCount, inCount;
        readonly byte[] frame = new byte[2 + 16 + Most + 16 + 16];
        int got;
        byte[] text = new byte[0];
        int textAt;

        public WifiStream(string address, byte[] key, int timeoutMs)
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendTimeout = 5000, ReceiveTimeout = 3000 };
            try
            {
                IAsyncResult wait = socket.BeginConnect(IPAddress.Parse(address), Port, null, null);
                if (!wait.AsyncWaitHandle.WaitOne(timeoutMs)) throw new IOException("no answer from " + address);
                socket.EndConnect(wait);

                byte[] hello = Exactly(20);
                if (Encoding.ASCII.GetString(hello, 0, 4) != "HDW1") throw new IOException("something else answered at " + address);
                byte[] both = new byte[32], mine = new byte[16];
                using (var random = RandomNumberGenerator.Create()) random.GetBytes(mine);
                Array.Copy(hello, 4, both, 0, 16);
                mine.CopyTo(both, 16);
                socket.Send(mine);
                socket.Send(Derive(key, "pc proof", both));
                byte[] proof;
                try { proof = Exactly(32); }
                catch (IOException) { throw new WrongKeyException(); }   // it hangs up
                if (!Same(proof, 0, Derive(key, "deck proof", both), 32)) throw new WrongKeyException();
                outAes = Cipher(Derive(key, "pc text", both));
                inAes = Cipher(Derive(key, "deck text", both));
                outMac = Derive(key, "pc seal", both);
                inMac = Derive(key, "deck seal", both);
            }
            catch (SocketException e) { socket.Close(); throw new IOException(e.Message); }
            catch { socket.Close(); throw; }
        }

        static byte[] Derive(byte[] key, string what, byte[] both)
        {
            using (var h = new HMACSHA256(key))
            {
                byte[] name = Encoding.ASCII.GetBytes("HoboDeck 1 " + what), all = new byte[name.Length + both.Length];
                name.CopyTo(all, 0);
                both.CopyTo(all, name.Length);
                return h.ComputeHash(all);
            }
        }

        static Aes Cipher(byte[] key)
        {
            Aes a = Aes.Create();
            a.Mode = CipherMode.CBC;
            a.Padding = PaddingMode.PKCS7;
            a.Key = key;
            return a;
        }

        // Takes the same time wherever they differ.
        static bool Same(byte[] a, int at, byte[] b, int count)
        {
            int d = 0;
            for (int i = 0; i < count; i++) d |= a[at + i] ^ b[i];
            return d == 0;
        }

        static byte[] Seal(byte[] key, long number, byte[] data, int count)
        {
            using (var h = new HMACSHA256(key))
            {
                h.TransformBlock(BitConverter.GetBytes(number), 0, 8, null, 0);
                h.TransformFinalBlock(data, 0, count);
                return h.Hash;
            }
        }

        byte[] Exactly(int count)
        {
            var b = new byte[count];
            for (int at = 0; at < count;)
            {
                int n;
                try { n = socket.Receive(b, at, count - at, SocketFlags.None); }
                catch (SocketException e) { throw new IOException(e.Message); }
                if (n == 0) throw new IOException("the deck hung up");
                at += n;
            }
            return b;
        }

        // Fills text with the next frame's, if a whole one has come within the time given.
        bool Next(int waitMs)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(waitMs);
            while (true)
            {
                int len = got < 2 ? 0 : frame[0] | frame[1] << 8, need = got < 2 ? 2 : 18 + len + 16;
                if (got >= 2 && (len < 16 || len > Most + 16 || len % 16 != 0)) throw new IOException("the deck sent something damaged");
                if (got < need)
                {
                    int left = Math.Max(0, (int)(end - DateTime.UtcNow).TotalMilliseconds), n;
                    try
                    {
                        if (!socket.Poll(left * 1000, SelectMode.SelectRead)) return false;
                        n = socket.Receive(frame, got, need - got, SocketFlags.None);
                    }
                    catch (SocketException e) { throw new IOException(e.Message); }
                    if (n == 0) throw new IOException("the deck hung up");
                    got += n;
                    continue;
                }
                if (!Same(frame, 18 + len, Seal(inMac, inCount++, frame, 18 + len), 16)) throw new IOException("the deck sent something damaged");
                var iv = new byte[16];
                Array.Copy(frame, 2, iv, 0, 16);
                using (ICryptoTransform t = inAes.CreateDecryptor(inAes.Key, iv)) text = t.TransformFinalBlock(frame, 18, len);
                textAt = got = 0;
                if (text.Length > 0) return true;
            }
        }

        // Everything that has come so far, without waiting.
        public string ReadExisting()
        {
            var s = new StringBuilder();
            while (textAt < text.Length || Next(0))
            {
                s.Append(Encoding.ASCII.GetString(text, textAt, text.Length - textAt));
                textAt = text.Length;
            }
            return s.ToString();
        }

        public override int ReadTimeout { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (textAt == text.Length && !Next(ReadTimeout)) throw new TimeoutException();
            int n = Math.Min(count, text.Length - textAt);
            Array.Copy(text, textAt, buffer, offset, n);
            textAt += n;
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int n = Math.Min(count, Most);
                var iv = new byte[16];
                using (var random = RandomNumberGenerator.Create()) random.GetBytes(iv);
                byte[] locked;
                using (ICryptoTransform t = outAes.CreateEncryptor(outAes.Key, iv)) locked = t.TransformFinalBlock(buffer, offset, n);
                var f = new byte[18 + locked.Length + 16];
                f[0] = (byte)locked.Length;
                f[1] = (byte)(locked.Length >> 8);
                iv.CopyTo(f, 2);
                locked.CopyTo(f, 18);
                Array.Copy(Seal(outMac, outCount++, f, 18 + locked.Length), 0, f, 18 + locked.Length, 16);
                try { socket.Send(f); }
                catch (SocketException e) { throw new IOException(e.Message); }
                offset += n;
                count -= n;
            }
        }

        protected override void Dispose(bool all)
        {
            socket.Close();
            if (outAes != null) outAes.Clear();
            if (inAes != null) inAes.Clear();
            base.Dispose(all);
        }

        public override bool CanRead { get { return true; } }
        public override bool CanWrite { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanTimeout { get { return true; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
    }

    static class Wifi
    {
        public const int Since = 19;             // the first firmware with Wi-Fi
        public const string Prefix = "wifi:";    // stands where a port's name would, with the deck's id after it

        // Tries where the deck was last, then asks the whole network. moved: it was found somewhere else.
        public static WifiStream Open(PairedDeck deck, Action<string> moved)
        {
            if (!string.IsNullOrEmpty(deck.Address))
            {
                try { return new WifiStream(deck.Address, deck.Key, 1500); }
                catch (IOException) { }   // another device may have that address now, so even a wrong key is no answer
            }
            string now = Find(deck.Id, 1500);
            if (now == null) throw new IOException("not found on the network");
            var s = new WifiStream(now, deck.Key, 3000);
            if (now != deck.Address) moved(now);
            return s;
        }

        // The address of a deck, or null. It is asked for on every network that this PC is on.
        public static string Find(string id, int waitMs)
        {
            byte[] ask = Encoding.ASCII.GetBytes("HOBODECK?");
            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            {
                udp.EnableBroadcast = true;
                // Without this, one "port unreachable" from anything on the network makes the next Receive fail.
                udp.Client.IOControl(unchecked((int)0x9800000C), new byte[4], null);
                foreach (IPAddress a in Broadcasts())
                    try { udp.Send(ask, ask.Length, new IPEndPoint(a, WifiStream.Port)); }
                    catch (SocketException) { }   // a network that is not up
                DateTime end = DateTime.UtcNow.AddMilliseconds(waitMs);
                while (true)
                {
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0 || !udp.Client.Poll(left * 1000, SelectMode.SelectRead)) return null;
                    IPEndPoint from = null;
                    byte[] b;
                    try { b = udp.Receive(ref from); } catch (SocketException) { continue; }
                    string[] f = Encoding.ASCII.GetString(b).Trim().Split('\t');
                    if (f.Length >= 2 && f[0] == "HOBODECK" && f[1] == id) return from.Address.ToString();
                }
            }
        }

        static List<IPAddress> Broadcasts()
        {
            var list = new List<IPAddress> { IPAddress.Broadcast };
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.IPv4Mask == null) continue;
                    byte[] a = u.Address.GetAddressBytes(), m = u.IPv4Mask.GetAddressBytes();
                    if (m[0] == 0 || m[3] == 255) continue;
                    for (int i = 0; i < 4; i++) a[i] |= (byte)~m[i];
                    list.Add(new IPAddress(a));
                }
            }
            return list;
        }

        static string Base64(string s) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(s)); }

        // The command that puts a deck on a network, for the cable only.
        public static string SetLine(string network, string password, byte[] key)
        {
            return "WIFI\tSET\t" + Base64(network) + "\t" + Base64(password) + "\t" + Convert.ToBase64String(key);
        }

        // Why these cannot be right, or null.
        public static string Problem(string network, string password)
        {
            if (network == "") return "Choose your network, or type its name.";
            if (Encoding.UTF8.GetByteCount(network) > 32) return "A network's name has at most 32 letters.";
            int n = Encoding.UTF8.GetByteCount(password);
            if (n > 0 && n < 8) return "Wi-Fi passwords have at least 8 letters.";
            if (n > 63) return "Wi-Fi passwords have at most 63 letters.";
            return null;
        }

        public static string Says(string state, string network)
        {
            switch (state)
            {
                case "on": return "On Wi-Fi. You can unplug the deck and use any USB charger.";
                case "missing": return "The deck cannot see " + network + ". It can only use 2.4 GHz networks. Still trying...";
                case "password": return "The network turned the deck away. Check the password. Still trying...";
                case "failed": return "The deck could not join. Still trying...";
                case "joining": return "Joining " + network + "...";
                default: return "";
            }
        }
    }

    class WifiSetup : SetupForm
    {
        // deck: the one to set up as it is now, or null while it is not on USB. saved: keeps the key, or null when it is turned off.
        public WifiSetup(string name, Func<Deck> deck, Func<bool> paired, Action<byte[]> saved) : base("Wi-Fi", 300)
        {
            Say("Your deck can use Wi-Fi in place of the cable, plugged into any USB charger. This PC must be on the same home network, by Wi-Fi or cable.", 14, 36);
            Controls.Add(new Label { Text = "Network", AutoSize = true, Location = new Point(16, 65) });
            var network = new ComboBox { Location = new Point(120, 62), Width = 262, MaxLength = 32 };
            var look = new Button { Text = "Look again", Location = new Point(390, 60), Size = new Size(90, 27) };
            Controls.AddRange(new Control[] { network, look });
            TextBox password = Ask("Password", 96, "", true);
            var show = new CheckBox { Text = "Show it", AutoSize = true, Location = new Point(120, 124) };
            show.CheckedChanged += delegate { password.UseSystemPasswordChar = !show.Checked; };
            Controls.Add(show);
            Label note = Say("", 152, 36);
            Say("The password goes to the deck down the cable, and is kept in the deck, unencrypted. HoboDeck does not keep it. The link over Wi-Fi is encrypted.", 192, 36, true);
            var off = new Button { Text = "Turn off", Location = new Point(164, 254), Size = new Size(100, 30), Enabled = paired() };
            Controls.Add(off);
            State.Width = 140;

            string sent = null, told = null;
            List<string> listed = null;
            Action scan = () => {
                Deck d = deck();
                if (d == null) return;
                d.Networks = null;
                listed = null;
                look.Enabled = false;
                look.Text = "Looking...";
                d.Send("WIFI\tSCAN");
            };
            look.Click += delegate { scan(); };
            Shown += delegate { scan(); };
            Status = () => {
                Deck d = deck();
                Go.Enabled = d != null;
                off.Enabled = d != null && paired();
                if (d == null) return sent != null && told == "on" ? "unplugged" : "plug it into USB";
                List<string> found = d.Networks;
                if (found != null && found != listed)
                {
                    listed = found;
                    string had = network.Text;
                    network.Items.Clear();
                    foreach (string n in found) network.Items.Add(n);
                    network.Text = had != "" || found.Count == 0 ? had : found[0];
                    look.Enabled = true;
                    look.Text = "Look again";
                }
                if (sent != null && d.WifiState != told) { told = d.WifiState; note.Text = Wifi.Says(told, sent); }
                return d.WifiState == "on" ? "on Wi-Fi" : d.WifiState == "off" || d.WifiState == null ? "off" : "not joined";
            };
            Go.Click += delegate {
                Deck d = deck();
                string problem = Wifi.Problem(network.Text, password.Text);
                if (problem != null || d == null) { note.Text = problem ?? "Plug the deck into this PC first."; return; }
                var key = new byte[32];
                using (var random = RandomNumberGenerator.Create()) random.GetBytes(key);
                sent = network.Text;
                told = null;
                d.WifiState = "joining";
                saved(key);
                d.Send(Wifi.SetLine(sent, password.Text, key));
            };
            off.Click += delegate {
                Deck d = deck();
                if (d == null) return;
                sent = null;
                saved(null);
                d.Send("WIFI\tOFF");
                note.Text = "Turned off. The deck has forgotten the network and its password.";
            };
            Theme.Apply(this, "Wi-Fi setup", name);
        }
    }
}
