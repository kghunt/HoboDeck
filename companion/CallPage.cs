// The Call audio tab: sends the microphone and sound tiles into calls, and shows what Discord is getting.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace HoboDeck
{
    class CallPage : CardPage
    {
        readonly CallAudio call;
        readonly Config config;
        readonly CheckBox on = Flip("Send my microphone and sound tiles to calls", false), monitor = Flip("Hear what friends hear");
        readonly Switch micMute = new Switch { Text = "Mute", Size = new Size(84, 24) }, soundMute = new Switch { Text = "Mute", Size = new Size(84, 24) };
        readonly ComboBox mic = List(290);
        readonly TrackBar micLevel = Slide(0, 20, 170, "Microphone level"), soundLevel = Slide(0, 10, 170, "Sound tiles level");
        readonly Label micText = Value(42), soundText = Value(42);
        readonly Meter micMeter = new Meter { Height = 10 }, soundMeter = new Meter { Height = 10 }, outMeter = new Meter { Height = 12 };
        readonly List<string> micIds = new List<string>();
        readonly Action changed;
        readonly Card micCard, soundCard, outCard, helpCard;
        readonly Row cable, state, fix;
        bool loading, there;
        int ticks;

        public CallPage(Config config, CallAudio call, Action changed)
        {
            this.config = config;
            this.call = call;
            this.changed = changed;

            Card c = Group(First, "Call audio");
            c.Fill(on, "Friends hear your sound tiles as well as you. HoboDeck mixes the two, and Discord listens to the mix. It sets Discord's microphone for you, turns off its noise suppression and echo cancellation, and puts them back when you turn this off or exit.");
            on.Click += delegate { call.Set(!config.CallOn); ShowState(); changed(); };
            cable = c.Add("Needs VB-CABLE", "A free virtual cable from VB-Audio. Install it, restart the PC, then turn this on.", Press("Get VB-CABLE...", 130, delegate { SetupForm.OpenPage("https://vb-audio.com/Cable/"); }));

            // The rest is only of use while it is on.
            c = micCard = Group(First, "Microphone");
            c.Add("Use", null, mic);
            mic.SelectedIndexChanged += delegate { Save(); };
            c.Add("Level", null, micLevel, micText, micMute);
            c.Fill(micMeter);
            c = soundCard = Group(First, "Sound tiles");
            c.Add("Level", "For friends", soundLevel, soundText, soundMute);
            c.Fill(soundMeter);
            foreach (TrackBar b in new[] { micLevel, soundLevel }) b.ValueChanged += delegate { Save(); };
            foreach (Switch s in new[] { micMute, soundMute }) s.CheckedChanged += delegate { Save(); };

            c = outCard = Group(Second, "Going to Discord");
            state = c.Fill(outMeter, "");
            fix = c.Add("HoboDeck can put this right", null, Press("Fix", 90, delegate { call.Fix(); }));
            c.Fill(monitor, "Use headphones, or your microphone picks it up again.");
            monitor.CheckedChanged += delegate { if (!loading) CallMixer.Monitor = monitor.Checked; };

            c = helpCard = Group(Second, "If friends cannot hear you well");
            c.Add("They cannot hear your sounds", "In Discord's Voice settings, turn off Krisp noise suppression.");
            c.Add("Sounds cut in and out", "In the same place, turn off automatic input sensitivity and move the slider to the left.");
            c.Add("They hear your voice twice", "Turn off Listen to this device for your microphone in Windows.");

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
            there = false;
            try { there = CallMixer.Cable(false) != null && CallMixer.Cable(true) != null; }
            catch (Exception e) { Log.Write("cable: " + e.Message); }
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
            SayIn(micText, CallMixer.MicLevel + "%");
            SayIn(soundText, CallMixer.SoundLevel + "%");
            CallAudio.Light light;
            bool canFix;
            Say(state, call.Status(out light, out canFix));
            state.Under.ForeColor = light == CallAudio.Light.Good ? Color.FromArgb(25, 130, 65) : light == CallAudio.Light.Warning ? Color.FromArgb(180, 85, 0) : Theme.Muted;
            Show(canFix, fix);
            Show(!there, cable);
            Show(config.CallOn, micCard, soundCard, outCard, helpCard);
            Arrange();
            loading = false;
        }

        static void SayIn(Label l, string text) { if (l.Text != text) l.Text = text; }

        void Save()
        {
            if (loading) return;
            call.SetLevels(micIds[mic.SelectedIndex], micLevel.Value * 10, micMute.Checked, soundLevel.Value * 10, soundMute.Checked);
            ShowState();
            changed();
        }
    }
}
