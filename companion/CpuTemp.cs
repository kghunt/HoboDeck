// CPU temperature through LibreHardwareMonitor, whose DLLs are packed inside HoboDeck.exe (see lib\).
// It reads the processor through the PawnIO driver, which needs installing once and needs HoboDeck run as administrator.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace HoboDeck
{
    // The way in to CpuTemp for everything else: .NET cannot even look at that class until the DLLs beside the exe are there.
    static class Sensors
    {
        static bool here;

        static bool Ready { get { return here || (here = !Libraries.Missing(Copies.Folder)); } }

        public static double Cpu(out string why)
        {
            if (Ready) return CpuTemp.Shared.Read(out why);
            why = "Files missing";
            return -1;
        }

        public static double FanRpm(string id, out double duty, out string why)
        {
            if (Ready) return CpuTemp.Shared.FanRpm(id, out duty, out why);
            duty = -1;
            why = "Files missing";
            return -1;
        }

        public static System.Collections.Generic.List<Fan> Fans(out string why)
        {
            if (Ready) return CpuTemp.Shared.Fans(out why);
            why = "Files missing";
            return new System.Collections.Generic.List<Fan>();
        }
    }

    class Fan { public string Id, Name; public double Rpm; }

    class CpuTemp
    {
        public static bool IsAdmin
        {
            get { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
        }

        // PawnIO's own site, which links its signed installer.
        public const string DriverPage = "https://pawnio.eu/";

        public static void OpenDriverPage()
        {
            try { Process.Start(new ProcessStartInfo(DriverPage) { UseShellExecute = true }); }
            catch (Exception e) { Log.Write("open pawnio page: " + e.Message); }
        }

        public static bool DriverInstalled
        {
            get
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO")) return k != null;
            }
        }

        // One reader for everything, shared by the tiles and the tile editor.
        public static readonly CpuTemp Shared = new CpuTemp();

        Computer computer;
        DateTime retryAt = DateTime.MinValue;
        readonly System.Collections.Generic.Dictionary<IHardware, DateTime> updated = new System.Collections.Generic.Dictionary<IHardware, DateTime>();

        // Opens the sensors once: processor, motherboard (fans) and graphics cards.
        bool Ready(out string why)
        {
            why = null;
            if (!DriverInstalled) { why = "No driver"; return false; }
            if (!IsAdmin) { why = "Needs admin"; return false; }
            if (computer != null) return true;
            if (DateTime.UtcNow < retryAt) { why = "No reading"; return false; }
            retryAt = DateTime.UtcNow.AddSeconds(30);
            try
            {
                var c = new Computer { IsCpuEnabled = true, IsMotherboardEnabled = true, IsGpuEnabled = true };
                c.Open();
                computer = c;
                var names = new System.Collections.Generic.List<string>();
                foreach (IHardware h in c.Hardware) names.Add(h.Name);
                Log.Write("sensors: " + string.Join(", ", names));
                return true;
            }
            catch (Exception e) { Log.Write("sensors: " + e.Message); why = "No reading"; return false; }
        }

        // Each chip is read at most twice a second, however many tiles ask.
        void Update(IHardware h)
        {
            DateTime at;
            if (updated.TryGetValue(h, out at) && DateTime.UtcNow - at < TimeSpan.FromMilliseconds(500)) return;
            h.Update();
            updated[h] = DateTime.UtcNow;
            foreach (IHardware sub in h.SubHardware) Update(sub);
        }

        static System.Collections.Generic.IEnumerable<IHardware> All(System.Collections.Generic.IEnumerable<IHardware> list)
        {
            foreach (IHardware h in list)
            {
                yield return h;
                foreach (IHardware sub in All(h.SubHardware)) yield return sub;
            }
        }

        // Celsius, or -1 with the reason in why.
        public double Read(out string why)
        {
            lock (this)
            {
                if (!Ready(out why)) return -1;
                double best = -1;
                foreach (IHardware cpu in computer.Hardware)
                {
                    if (cpu.HardwareType != HardwareType.Cpu) continue;
                    Update(cpu);
                    // AMD calls it Tctl/Tdie, Intel calls it Package; otherwise the hottest core.
                    foreach (ISensor s in cpu.Sensors)
                    {
                        if (s.SensorType != SensorType.Temperature || !s.Value.HasValue || s.Value.Value <= 0) continue;
                        if (s.Name.Contains("Tctl") || s.Name.Contains("Package")) return s.Value.Value;
                        if (s.Name.StartsWith("Core")) best = Math.Max(best, s.Value.Value);
                    }
                }
                if (best < 0) why = "No reading";
                return best;
            }
        }

        // Every fan the motherboard and graphics cards report, for the tile editor.
        public System.Collections.Generic.List<Fan> Fans(out string why)
        {
            var list = new System.Collections.Generic.List<Fan>();
            lock (this)
            {
                if (!Ready(out why)) return list;
                foreach (IHardware h in All(computer.Hardware))
                {
                    Update(h);
                    foreach (ISensor s in h.Sensors)
                        if (s.SensorType == SensorType.Fan)
                            list.Add(new Fan {
                                Id = s.Identifier.ToString(), Rpm = s.Value ?? 0,
                                Name = h.HardwareType == HardwareType.GpuAmd || h.HardwareType == HardwareType.GpuNvidia || h.HardwareType == HardwareType.GpuIntel
                                    ? (s.Name.StartsWith("GPU") ? s.Name : "GPU " + s.Name) : s.Name
                            });
                }
            }
            if (list.Count == 0 && why == null) why = "No fans found";
            return list;
        }

        // A fan's speed in rpm, and how hard it is being driven (0-100, or -1 if not known); -1 rpm with why if not.
        public double FanRpm(string id, out double duty, out string why)
        {
            duty = -1;
            lock (this)
            {
                if (!Ready(out why)) return -1;
                // The duty is the matching control: /lpc/nct6687d/0/fan/2 goes with .../control/2.
                string control = id.Replace("/fan/", "/control/");
                foreach (IHardware h in All(computer.Hardware))
                    foreach (ISensor s in h.Sensors)
                    {
                        string sid = s.Identifier.ToString();
                        if (sid != id && sid != control) continue;
                        Update(h);
                        if (sid == control && s.Value.HasValue) duty = s.Value.Value;
                    }
                foreach (IHardware h in All(computer.Hardware))
                    foreach (ISensor s in h.Sensors)
                        if (s.Identifier.ToString() == id) return s.Value ?? 0;
                why = "Not found";
                return -1;
            }
        }
    }

    // Starting HoboDeck as administrator, through a scheduled task, since a Startup shortcut cannot.
    static class AdminStart
    {
        const string Task = "HoboDeck";

        public static bool Enabled
        {
            get
            {
                try
                {
                    var p = Process.Start(new ProcessStartInfo("schtasks.exe", "/Query /TN " + Task) {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                    });
                    p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    return p.ExitCode == 0;
                }
                catch { return false; }
            }
        }

        // The exe the task starts, or null if there is no task.
        public static string Program
        {
            get
            {
                try
                {
                    var p = Process.Start(new ProcessStartInfo("schtasks.exe", "/Query /XML /TN " + Task) {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                    });
                    string xml = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    var m = System.Text.RegularExpressions.Regex.Match(xml, "<Command>(.*?)</Command>");
                    return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim('"') : null;
                }
                catch (Exception e) { Log.Write("task: " + e.Message); return null; }
            }
        }

        // Asks Windows for admin permission once, then sets up (or removes) the task. Returns false if declined.
        public static bool Set(bool on, bool startNow)
        {
            string cmd;
            if (on)
            {
                string xml = Path.Combine(Path.GetTempPath(), "hobodeck-task.xml");
                File.WriteAllText(xml, TaskXml(), System.Text.Encoding.Unicode);
                cmd = "/c schtasks /Create /TN " + Task + " /XML \"" + xml + "\" /F" + (startNow ? " && schtasks /Run /TN " + Task : "");
            }
            else cmd = "/c schtasks /Delete /TN " + Task + " /F";
            try
            {
                var p = Process.Start(new ProcessStartInfo("cmd.exe", cmd) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
                p.WaitForExit(15000);
                Log.Write("admin start " + (on ? "on" : "off") + ", exit " + p.ExitCode);
                return p.ExitCode == 0;
            }
            catch (System.ComponentModel.Win32Exception) { return false; }   // the permission prompt was declined
        }

        // At sign-in, with full rights, never stopped for running long or on battery.
        static string TaskXml()
        {
            string user = WindowsIdentity.GetCurrent().Name;
            string exe = System.Windows.Forms.Application.ExecutablePath;
            Func<string, string> x = System.Security.SecurityElement.Escape;
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
"<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n" +
"  <RegistrationInfo><Description>Starts HoboDeck as administrator, so it can read the CPU temperature.</Description></RegistrationInfo>\n" +
"  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + x(user) + "</UserId></LogonTrigger></Triggers>\n" +
"  <Principals><Principal id=\"Author\"><UserId>" + x(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\n" +
"  <Settings>\n" +
"    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\n" +
"    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\n" +
"    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\n" +
"    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\n" +
"    <Priority>6</Priority>\n" +
"  </Settings>\n" +
"  <Actions Context=\"Author\"><Exec><Command>" + x(exe) + "</Command><Arguments>--elevated</Arguments>" +
"<WorkingDirectory>" + x(Path.GetDirectoryName(exe)) + "</WorkingDirectory></Exec></Actions>\n" +
"</Task>\n";
        }
    }
}
