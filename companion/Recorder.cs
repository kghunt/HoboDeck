// Records key presses as macro steps. The keys are only listened to while the recording window is open, and only the steps
// shown in it are kept.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace HoboDeck
{
    // Turns keys going down and up into steps such as "keys Ctrl+C", "type hello", "hold W 1200" and "wait 500".
    class KeyRecorder
    {
        class Step
        {
            public string Keys;                 // a shortcut or a single key
            public StringBuilder Text;          // or what was typed
            public long Start, End, Held;
        }

        const int LongPress = 400, ShortWait = 100, TypingGap = 1500;
        readonly List<Step> steps = new List<Step>();
        readonly Dictionary<Keys, long> down = new Dictionary<Keys, long>();
        readonly Dictionary<Keys, Step> made = new Dictionary<Keys, Step>();
        readonly HashSet<Keys> held = new HashSet<Keys>();   // Ctrl, Shift, Alt and Win, by the key itself
        Keys alone;                                          // one of those pressed with nothing else since

        public bool Pauses = true;
        public int Count { get { return steps.Count; } }

        public void Clear() { steps.Clear(); down.Clear(); made.Clear(); held.Clear(); alone = Keys.None; }

        public bool Shift { get { return held.Contains(Keys.LShiftKey) || held.Contains(Keys.RShiftKey) || held.Contains(Keys.ShiftKey); } }
        public bool AltGr { get { return held.Contains(Keys.RMenu); } }
        bool Control { get { return held.Contains(Keys.LControlKey) || held.Contains(Keys.RControlKey) || held.Contains(Keys.ControlKey); } }
        bool Alt { get { return held.Contains(Keys.LMenu) || held.Contains(Keys.RMenu) || held.Contains(Keys.Menu); } }
        bool Win { get { return held.Contains(Keys.LWin) || held.Contains(Keys.RWin); } }
        public bool Shortcut { get { return Control || Alt || Win; } }

        static string Modifier(Keys k)
        {
            switch (k)
            {
                case Keys.LControlKey: case Keys.RControlKey: case Keys.ControlKey: return "Ctrl";
                case Keys.LShiftKey: case Keys.RShiftKey: case Keys.ShiftKey: return "Shift";
                case Keys.LMenu: case Keys.RMenu: case Keys.Menu: return "Alt";
                case Keys.LWin: case Keys.RWin: return "Win";
                default: return null;
            }
        }
        public static bool IsModifier(Keys k) { return Modifier(k) != null; }

        // text is what the key types with the ones held now, or null when it types nothing.
        public void Key(Keys k, bool isDown, long now, string text)
        {
            if (Modifier(k) != null) { HoldModifier(k, isDown, now); return; }
            if (!isDown) { Up(k, now); return; }
            alone = Keys.None;
            if (down.ContainsKey(k)) return;   // Windows repeating it
            down[k] = now;
            bool types = text != null && text.Length > 0 && !char.IsControl(text[0]) && (!Shortcut || AltGr);
            Step last = steps.Count == 0 ? null : steps[steps.Count - 1];
            bool typing = last != null && last.Text != null && last.Held == 0 && (!Pauses || now - last.End < TypingGap);
            if (k == Keys.Back && typing && !Shortcut)
            {
                // A slip put right while typing leaves no trace.
                last.Text.Length--;
                last.Keys = null;
                last.End = now;
                if (last.Text.Length == 0) steps.Remove(last);
                return;
            }
            string name = Keyboard.Describe(k, (Control ? Keys.Control : 0) | (Shift ? Keys.Shift : 0) | (Alt ? Keys.Alt : 0), Win);
            if (Keyboard.Parse(name) == null) name = null;
            if (types && typing)
            {
                last.Text.Append(text);
                last.Keys = null;
                last.End = now;
                made[k] = last;
                return;
            }
            if (!types && name == null) return;
            var step = new Step { Start = now, End = now, Keys = types && AltGr ? null : name, Text = types ? new StringBuilder(text) : null };
            steps.Add(step);
            made[k] = step;
        }

        void Up(Keys k, long now)
        {
            long since;
            Step step;
            if (!down.TryGetValue(k, out since)) return;   // it was down before the recording began
            down.Remove(k);
            if (!made.TryGetValue(k, out step)) return;
            made.Remove(k);
            step.End = Math.Max(step.End, now);
            // A key held down, such as one to walk with. A letter among others was only typed slowly.
            if (now - since >= LongPress && step.Keys != null && step.Keys.IndexOf('+') < 0) step.Held = now - since;
        }

        void HoldModifier(Keys k, bool isDown, long now)
        {
            if (isDown)
            {
                if (held.Add(k)) { alone = held.Count == 1 ? k : Keys.None; down[k] = now; }
                return;
            }
            long since;
            held.Remove(k);
            if (!down.TryGetValue(k, out since)) return;
            down.Remove(k);
            if (alone != k) return;
            alone = Keys.None;
            steps.Add(new Step { Start = since, End = now, Keys = Modifier(k), Held = now - since >= LongPress ? now - since : 0 });
        }

        public string Steps
        {
            get
            {
                var lines = new List<string>();
                for (int i = 0; i < steps.Count; i++)
                {
                    Step s = steps[i];
                    if (Pauses && i > 0)
                    {
                        long gap = s.Start - steps[i - 1].End;
                        if (gap >= ShortWait) lines.Add("wait " + Round(gap));
                    }
                    if (s.Held > 0) lines.Add("hold " + s.Keys + " " + Round(s.Held));
                    else if (s.Keys != null) lines.Add("keys " + s.Keys);
                    else
                    {
                        // Spaces at the ends of a line would be lost, so they are pressed instead.
                        string all = s.Text.ToString(), words = all.Trim(' ');
                        int before = words == "" ? all.Length : all.Length - all.TrimStart(' ').Length;
                        for (int n = 0; n < before; n++) lines.Add("keys Space");
                        if (words == "") continue;
                        lines.Add("type " + words);
                        for (int n = all.Length - before - words.Length; n > 0; n--) lines.Add("keys Space");
                    }
                }
                return string.Join("\n", lines);
            }
        }

        static long Round(long ms) { return Math.Min(60000, Math.Max(50, (ms + 25) / 50 * 50)); }
    }

    // Shown while recording. It stays on top, and lets the keys through to whichever window is in front.
    class RecordForm : Form
    {
        readonly KeyRecorder keys = new KeyRecorder();
        readonly TextBox list = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = false, TabStop = false, BackColor = Color.White };
        readonly CheckBox pauses = new Switch { Text = "Keep the pauses between keys", Checked = true, TabStop = false };
        readonly Button done = new Button { Text = "Stop and add", TabStop = false }, again = new Button { Text = "Start again", TabStop = false }, cancel = new Button { Text = "Cancel", TabStop = false };
        readonly HookProc hook;   // kept, as Windows calls it
        IntPtr hooked;

        public string Steps { get { return keys.Steps; } }

        public RecordForm(string about)
        {
            Text = "HoboDeck";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(380, 330);
            Controls.Add(new Label { Text = about, AutoSize = false, Bounds = new Rectangle(14, 12, 352, 70) });
            list.SetBounds(14, 88, 352, 154);
            Controls.Add(list);
            pauses.SetBounds(14, 250, 352, 26);
            pauses.CheckedChanged += delegate { keys.Pauses = pauses.Checked; ShowSteps(); };
            Controls.Add(pauses);
            done.SetBounds(14, 288, 124, 30);
            done.Click += delegate { DialogResult = DialogResult.OK; };
            again.SetBounds(146, 288, 106, 30);
            again.Click += delegate { keys.Clear(); ShowSteps(); };
            cancel.SetBounds(260, 288, 106, 30);
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; };
            Controls.AddRange(new Control[] { done, again, cancel });
            Theme.Apply(this, "Recording your keys", null);
            Theme.Button(done, true);
            ShowSteps();
            hook = OnKey;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            hooked = SetWindowsHookEx(13, hook, GetModuleHandle(null), 0);
            if (hooked == IntPtr.Zero) { Log.Write("recorder: " + Marshal.GetLastWin32Error()); list.Text = "Windows would not let HoboDeck listen to the keyboard."; }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (hooked != IntPtr.Zero) UnhookWindowsHookEx(hooked);
            hooked = IntPtr.Zero;
            base.OnFormClosed(e);
        }

        void ShowSteps()
        {
            string s = keys.Steps;
            list.Text = s == "" ? "Waiting for the first key..." : s.Replace("\n", "\r\n");
            list.SelectionStart = list.TextLength;
            list.ScrollToCaret();
            done.Enabled = s != "";
        }

        IntPtr OnKey(int code, IntPtr message, ref KBDLL k)
        {
            if (code >= 0 && k.Vk != 0xE7)   // that one is text another program is typing
            {
                bool isDown = (int)message == 0x100 || (int)message == 0x104;
                var key = (Keys)k.Vk;
                string text = isDown && !KeyRecorder.IsModifier(key) ? Types(k) : null;
                keys.Key(key, isDown, k.Time, text);
                BeginInvoke((Action)ShowSteps);
                // With this window in front, a plain key would press its buttons, and Alt+F4 would close it.
                if (GetForegroundWindow() == Handle && !KeyRecorder.IsModifier(key) && (!keys.Shortcut || key == Keys.F4)) return (IntPtr)1;
            }
            return CallNextHookEx(hooked, code, message, ref k);
        }

        // What the key types in the window in front, with its keyboard layout.
        string Types(KBDLL k)
        {
            var state = new byte[256];
            if (keys.Shift) state[0x10] = 0x80;
            if (keys.AltGr) state[0x11] = state[0x12] = 0x80;
            if ((GetKeyState(0x14) & 1) != 0) state[0x14] = 1;
            state[0x90] = (byte)(GetKeyState(0x90) & 1);
            uint pid;
            var made = new StringBuilder(8);
            // 4: leaves accents waiting for their letter alone.
            int n = ToUnicodeEx(k.Vk, k.Scan, state, made, made.Capacity, 4, GetKeyboardLayout(GetWindowThreadProcessId(GetForegroundWindow(), out pid)));
            return n > 0 ? made.ToString(0, n) : null;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KBDLL { public uint Vk, Scan, Flags, Time; public IntPtr Extra; }
        delegate IntPtr HookProc(int code, IntPtr message, ref KBDLL k);
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int kind, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, ref KBDLL k);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
        [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
        [DllImport("user32.dll")] static extern short GetKeyState(int key);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, [Out] StringBuilder text, int size, uint flags, IntPtr layout);
    }
}
