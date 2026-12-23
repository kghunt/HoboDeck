// The Call audio tab: sends the microphone and sound tiles into calls, and shows what Discord is getting.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace HoboDeck
{
    class CallPage : Panel
    {
        readonly CallAudio call;
        readonly Config config;
        readonly CheckBox on = new CheckBox { Text = "Send my microphone and sound tiles to calls", AutoSize = true, AutoCheck = false };
        readonly CheckBox micMute = new CheckBox { Text = "Mute", AutoSize = true }, soundMute = new CheckBox { Text = "Mute", AutoSize = true };
        readonly CheckBox monitor = new CheckBox { Text = "Hear what friends hear (use headphones)", AutoSize = true };
        readonly ComboBox mic = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly TrackBar micLevel = Slider(20, "Microphone level"), soundLevel = Slider(10, "Sound tiles level");
        readonly Label micText = new Label { AutoSize = true }, soundText = new Label { AutoSize = true }, state = new Label(), cable = new Label();
        readonly Meter micMeter = new Meter(), soundMeter = new Meter(), outMeter = new Meter();
        readonly Button fix = new Button { Text = "Fix" }, get = new Button { Text = "Get VB-CABLE (free)..." };
        readonly List<string> micIds = new List<string>();
        readonly Action changed;
        bool loading;
        int ticks;

        static TrackBar Slider(int max, string name) { return new TrackBar { Maximum = max, TickFrequency = max / 2, AutoSize = false, AccessibleName = name }; }

        public CallPage(Config config, CallAudio call, Action changed)
        {
            this.config = config;
            this.call = call;
            this.changed = changed;
            DoubleBuffered = true;
            const int left = 14, right = 494, wide = 452;

            Heading("Call audio", left, 12);
            on.Location = new Point(left, 42);
            on.Click += delegate { call.Set(!config.CallOn); ShowState(); changed(); };
            Controls.Add(on);
            Note("HoboDeck mixes the two and Discord listens to the mix, through a virtual cable. It sets Discord's microphone for you, turns off its noise suppression and echo cancellation, and puts them back when you turn this off or exit.",
                 left, 68, wide, 64);

            Heading("Microphone", left, 164);
            Place(mic, left, 194, wide, 24);
            mic.SelectedIndexChanged += delegate { Save(); };
            Row(micText, micLevel, micMute, micMeter, 226);

            Heading("Sound tiles", left, 320);
            Row(soundText, soundLevel, soundMute, soundMeter, 350);
            Note("How loud friends hear them. Each tile also has a volume of its own, and you hear it as before.", left, 418, wide, 34);

            Heading("Going to Discord", right, 12);
            Place(outMeter, right, 44, wide, 16);
            Place(state, right, 70, wide, 36);
            Place(fix, right, 108, 90, 28);
            fix.Click += delegate { call.Fix(); };
            monitor.Location = new Point(right, 144);
            monitor.CheckedChanged += delegate { if (!loading) CallMixer.Monitor = monitor.Checked; };
            Controls.Add(monitor);

            Heading("Virtual cable", right, 208);
            Place(cable, right, 238, wide, 36);
            Place(get, right, 274, 190, 28);
            get.Click += delegate { System.Diagnostics.Process.Start("https://vb-audio.com/Cable/"); };

            Heading("If friends cannot hear your sounds", right, 342);
            Note("In Discord's Voice settings, turn off Krisp noise suppression. If sounds cut in and out, turn off automatic input sensitivity and move the slider to the left.\r\n\r\n" +
                 "If they hear your voice twice, turn off Listen to this device for your microphone in Windows.", right, 372, wide, 116);

            Reload();
            var timer = new Timer { Interval = 40, Enabled = true };
            timer.Tick += delegate {
                if (!Visible) return;
                micMeter.Show(CallMixer.MicPeak);
                soundMeter.Show(CallMixer.SoundPeak);
                outMeter.Show(CallMixer.OutPeak);
                if (++ticks % 10 == 0) ShowState();
            };
            // Only listen in while the tab is there to turn it off again.
            Disposed += delegate { timer.Dispose(); CallMixer.Monitor = false; };
            VisibleChanged += delegate { if (Visible) Reload(); else CallMixer.Monitor = false; };
        }

        void Place(Control c, int x, int y, int w, int h) { c.SetBounds(x, y, w, h); Controls.Add(c); }
        void Heading(string text, int x, int y) { Controls.Add(new Label { Text = text, AutoSize = true, Location = new Point(x, y), Font = new Font("Segoe UI Semibold", 11f) }); }
        void Note(string text, int x, int y, int w, int h) { Place(new Label { Text = text, ForeColor = SystemColors.GrayText }, x, y, w, h); }

        void Row(Label text, TrackBar level, CheckBox mute, Meter meter, int y)
        {
            text.Location = new Point(14, y + 6);
            Controls.Add(text);
            Place(level, 90, y, 310, 34);
            level.ValueChanged += delegate { Save(); };
            mute.Location = new Point(410, y + 5);
            mute.CheckedChanged += delegate { Save(); };
            Controls.Add(mute);
            Place(meter, 14, y + 38, 452, 10);
        }

        void Reload()
        {
            loading = true;
            mic.Items.Clear();
            micIds.Clear();
            mic.Items.Add("Windows' default microphone");
            micIds.Add("");
            try { foreach (AudioOutputs.Device d in CallMixer.Microphones()) { mic.Items.Add(d.Name); micIds.Add(d.Id); } }
            catch (Exception e) { Log.Write("microphones: " + e.Message); }
            if (!micIds.Contains(CallMixer.MicId)) { mic.Items.Add("The one chosen before (unplugged)"); micIds.Add(CallMixer.MicId); }
            mic.SelectedIndex = micIds.IndexOf(CallMixer.MicId);
            bool there = false;
            try { there = CallMixer.Cable(false) != null && CallMixer.Cable(true) != null; }
            catch (Exception e) { Log.Write("cable: " + e.Message); }
            cable.Text = there ? "VB-CABLE is installed." : "Needs VB-CABLE, a free virtual cable from VB-Audio. Install it, restart the PC, then turn this on.";
            get.Visible = !there;
            loading = false;
            ShowState();
        }

        void ShowState()
        {
            loading = true;
            on.Checked = config.CallOn;
            // The deck can change these too. A slider being dragged already agrees.
            micLevel.Value = Math.Min(20, CallMixer.MicLevel / 10);
            soundLevel.Value = Math.Min(10, CallMixer.SoundLevel / 10);
            micMute.Checked = CallMixer.MicMuted;
            soundMute.Checked = CallMixer.SoundsMuted;
            monitor.Checked = CallMixer.Monitor;
            monitor.Enabled = config.CallOn;
            Say(micText, "Level " + CallMixer.MicLevel + "%");
            Say(soundText, "Level " + CallMixer.SoundLevel + "%");
            CallAudio.Light light;
            bool canFix;
            Say(state, call.Status(out light, out canFix));
            state.ForeColor = light == CallAudio.Light.Good ? Color.FromArgb(25, 130, 65) : light == CallAudio.Light.Warning ? Color.FromArgb(180, 85, 0) : Theme.Muted;
            fix.Visible = canFix;
            loading = false;
        }

        static void Say(Label l, string text) { if (l.Text != text) l.Text = text; }

        void Save()
        {
            if (loading) return;
            call.SetLevels(micIds[mic.SelectedIndex], micLevel.Value * 10, micMute.Checked, soundLevel.Value * 10, soundMute.Checked);
            ShowState();
            changed();
        }
    }
}
