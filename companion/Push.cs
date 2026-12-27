// Lets other programs on this PC put an alert on the deck: HoboDeck.exe --alert "Title" "Text" [options]
// or fill in a tile, see Scripts.cs: HoboDeck.exe --tile "Name" "Value" "Detail" [options]
// That copy hands it over a named pipe to the one that is running, and with --wait says which button was tapped.
// Only programs run by the same person can reach the pipe. A button never runs anything by itself: HoboDeck may be running as administrator.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace HoboDeck
{
    class PushedAlert
    {
        public string Title = "", Text = "";
        public int Colour = 3, Seconds = 300;
        public bool Sound, Flash = true, Wait;
        public List<string> Buttons = new List<string>();   // a label, or label=https://... to call that address
    }

    static class Push
    {
        public const string Usage = "HoboDeck --alert \"Title\" [\"Text\"] [--colour blue|orange|green|red|purple|teal] [--button \"Label\"]... [--button \"Label=https://...\"]... [--seconds 300] [--sound] [--no-flash] [--wait]";
        const int Longest = 16384, Busiest = 16;

        static string Name { get { return "HoboDeck-alert-" + WindowsIdentity.GetCurrent().User.Value; } }

        // What the words after --alert ask for, or null with the reason.
        public static PushedAlert Parse(string[] args, out string problem)
        {
            var p = new PushedAlert();
            var words = new List<string>();
            problem = null;
            for (int i = Array.IndexOf(args, "--alert") + 1; i < args.Length; i++)
            {
                string a = args[i], value = i + 1 < args.Length ? args[i + 1] : null;
                if (!a.StartsWith("--")) { words.Add(a); continue; }
                if (a == "--sound") { p.Sound = true; continue; }
                if (a == "--no-flash") { p.Flash = false; continue; }
                if (a == "--wait") { p.Wait = true; continue; }
                if (a != "--colour" && a != "--color" && a != "--button" && a != "--seconds") { problem = "There is no option " + a; return null; }
                if (value == null) { problem = a + " needs a value after it"; return null; }
                i++;
                if (a == "--button") p.Buttons.Add(value);
                else if (a == "--seconds") { if (!int.TryParse(value, out p.Seconds)) { problem = "--seconds needs a whole number"; return null; } }
                else
                {
                    p.Colour = Array.FindIndex(TileKinds.ColourNames, n => n.Equals(value, StringComparison.OrdinalIgnoreCase));
                    if (p.Colour < 0) { problem = "The colours are " + string.Join(", ", TileKinds.ColourNames).ToLowerInvariant(); return null; }
                }
            }
            if (words.Count > 2) problem = "Put quotes round the title and round the text";
            else if (words.Count == 0 || words[0].Trim() == "") problem = "It needs a title";
            else if (p.Buttons.Count > Alerts.MostButtons) problem = "There is room for " + Alerts.MostButtons + " buttons";
            if (problem != null) return null;
            p.Title = words[0];
            if (words.Count > 1) p.Text = words[1];
            return p;
        }

        // What was sent, as a rule the alerts can show. Nothing in it is trusted.
        public static AlertRule Rule(PushedAlert p)
        {
            var r = new AlertRule { Kind = "program", Id = "program " + p.Title, Colour = p.Colour < 0 || p.Colour > 5 ? 3 : p.Colour, Sound = p.Sound, Flash = p.Flash };
            foreach (string b in (p.Buttons ?? new List<string>()).Where(b => !string.IsNullOrWhiteSpace(b)).Take(Alerts.MostButtons))
            {
                int at = b.IndexOf("=http", StringComparison.OrdinalIgnoreCase);
                string url = at < 1 ? "" : b.Substring(at + 1);
                Uri address;
                bool calls = Uri.TryCreate(url, UriKind.Absolute, out address) && (address.Scheme == "http" || address.Scheme == "https") && url.IndexOfAny(new[] { '\r', '\n' }) < 0;
                r.Buttons.Add(new TileDef { Kind = calls ? "webhook" : "answer", Label = (calls ? b.Substring(0, at) : b).Trim(), Arg = calls ? url : "" });
            }
            return r;
        }

        // ---- The copy that is running ----

        // show puts one on the deck, or returns null with the reason.
        public delegate ActiveAlert Shower(PushedAlert p, out string problem);

        // set fills in a tile, or returns the reason it cannot.
        public static void Listen(Shower show, Func<ScriptTile, string> set) { Listen(show, Name, set); }

        public static void Listen(Shower show, string name, Func<ScriptTile, string> set = null)
        {
            var who = new PipeSecurity();
            who.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            who.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            new Thread(() => {
                while (true)
                {
                    try
                    {
                        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, Busiest, PipeTransmissionMode.Byte, PipeOptions.None, 4096, 4096, who);
                        try { pipe.WaitForConnection(); }
                        catch { pipe.Dispose(); throw; }
                        new Thread(() => { using (pipe) try { Serve(pipe, show, set); } catch (Exception e) { Log.Write("alert from a program: " + e.Message); } }) { IsBackground = true, Name = "pushed alert" }.Start();
                    }
                    catch (IOException) { Thread.Sleep(500); }   // all are in use, or one left at once
                    catch (UnauthorizedAccessException e) { Log.Write("alerts from programs: " + e.Message); return; }
                }
            }) { IsBackground = true, Name = "pushed alerts" }.Start();
        }

        static void Serve(NamedPipeServerStream pipe, Shower show, Func<ScriptTile, string> set)
        {
            string line = ReadLine(pipe), problem = null;
            if (set != null && line.StartsWith("tile\t"))
            {
                ScriptTile t = null;
                try { t = new JavaScriptSerializer().Deserialize<ScriptTile>(line.Substring(5)); }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                problem = t == null ? "That was not understood" : set(t);
                Say(pipe, problem == null ? "ok" : "no\t" + problem);
                return;
            }
            PushedAlert p = null;
            try { p = new JavaScriptSerializer().Deserialize<PushedAlert>(line); }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            if (p == null || string.IsNullOrWhiteSpace(p.Title)) { Say(pipe, "no\tIt needs a title"); return; }
            p.Text = p.Text ?? "";
            p.Seconds = Math.Max(3, Math.Min(86400, p.Seconds));
            ActiveAlert a = show(p, out problem);
            if (a == null) { Say(pipe, "no\t" + problem); return; }
            Say(pipe, "ok");
            if (!p.Wait) return;
            a.Ended.WaitOne(TimeSpan.FromSeconds(p.Seconds + 5));
            Say(pipe, "end\t" + (a.Answer ?? ""));
        }

        // ---- The copy a program starts ----

        // What to exit with: 0 shown, 1 not shown, 2 asked for wrongly.
        public static int Run(string[] args) { return Run(args, Name, Print); }

        public static int Run(string[] args, string name, Action<string, bool> print)
        {
            string problem;
            PushedAlert p = Parse(args, out problem);
            if (p == null) { print(problem + ".\n" + Usage, true); return 2; }
            return Send(new JavaScriptSerializer().Serialize(p), p.Wait, name, print);
        }

        public static int RunTile(string[] args) { return RunTile(args, Name, Print); }

        public static int RunTile(string[] args, string name, Action<string, bool> print)
        {
            string problem;
            ScriptTile t = Scripts.Parse(args, out problem);
            if (t == null) { print(problem + ".\n" + Scripts.Usage, true); return 2; }
            return Send("tile\t" + new JavaScriptSerializer().Serialize(t), false, name, print);
        }

        static int Send(string line, bool wait, string name, Action<string, bool> print)
        {
            try
            {
                using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut))
                {
                    pipe.Connect(2000);
                    Say(pipe, line);
                    string said = ReadLine(pipe);
                    if (said != "ok") { print((said.StartsWith("no\t") ? said.Substring(3) : "HoboDeck did not answer") + ".", true); return 1; }
                    if (!wait) return 0;
                    said = ReadLine(pipe);
                    if (!said.StartsWith("end\t")) { print("HoboDeck closed.", true); return 1; }
                    if (said.Length > 4) print(said.Substring(4), false);
                    return 0;
                }
            }
            catch (TimeoutException) { print("HoboDeck is not running.", true); }
            catch (IOException) { print("HoboDeck did not answer.", true); }
            catch (UnauthorizedAccessException) { print("HoboDeck is running as somebody else.", true); }
            return 1;
        }

        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
        [DllImport("kernel32.dll")] static extern bool AttachConsole(int process);

        static void Print(string text, bool wrong)
        {
            // A program with a window has no console of its own, so it borrows the one it was typed in.
            IntPtr to = GetStdHandle(wrong ? -12 : -11);
            if (to == IntPtr.Zero || to == new IntPtr(-1)) AttachConsole(-1);
            (wrong ? Console.Error : Console.Out).WriteLine(text);
        }

        static void Say(Stream pipe, string line)
        {
            byte[] b = Encoding.UTF8.GetBytes(line.Replace('\r', ' ').Replace('\n', ' ') + "\n");
            pipe.Write(b, 0, b.Length);
            pipe.Flush();
        }

        static string ReadLine(Stream pipe)
        {
            var got = new MemoryStream();
            int b;
            while ((b = pipe.ReadByte()) >= 0 && b != '\n' && got.Length < Longest) got.WriteByte((byte)b);
            return Encoding.UTF8.GetString(got.ToArray());
        }
    }
}
