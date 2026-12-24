// One copy at a time, the DLLs beside the exe, and what the installer needs: closing, moving settings in, and tidying up.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("HoboDeck")]
[assembly: AssemblyProduct("HoboDeck")]
[assembly: AssemblyDescription("HoboDeck")]
[assembly: AssemblyCompany("Karl Hunt")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Karl Hunt. MIT License.")]
[assembly: AssemblyVersion(HoboDeck.Updater.Version + ".0.0")]
[assembly: AssemblyFileVersion(HoboDeck.Updater.Version + ".0.0")]

namespace HoboDeck
{
    // LibreHardwareMonitor and the DLLs it needs, which sit beside the exe.
    static class Libraries
    {
        public static readonly string[] Names = {
            "BlackSharp.Core.dll", "DiskInfoToolkit.dll", "HidSharp.dll", "LibreHardwareMonitorLib.dll", "RAMSPDToolkit-NDD.dll",
            "System.Buffers.dll", "System.Memory.dll", "System.Numerics.Vectors.dll", "System.Runtime.CompilerServices.Unsafe.dll"
        };

        public static bool Missing(string folder) { return Array.Exists(Names, n => !File.Exists(Path.Combine(folder, n))); }

        // They ask for slightly different versions of each other, which .NET will not match up by itself.
        public static void Hook()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, e) => {
                string name = new AssemblyName(e.Name).Name + ".dll";
                if (Array.IndexOf(Names, name) < 0) return null;
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name);
                if (!File.Exists(path)) return null;
                try { return Assembly.LoadFrom(path); }
                catch (FileLoadException) { return Assembly.Load(File.ReadAllBytes(path)); }   // still marked as downloaded, after unzipping
            };
        }
    }

    // Messages between copies of HoboDeck. The running one may be an administrator's and the other not, so the user is let in by name.
    static class Copies
    {
        public static string Folder { get { return AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'); } }

        static SecurityIdentifier User { get { return WindowsIdentity.GetCurrent().User; } }

        // The lock that only one copy holds. Null, with first false, if a running copy keeps this one from even looking.
        public static Mutex Only(out bool first)
        {
            var who = new MutexSecurity();
            who.AddAccessRule(new MutexAccessRule(User, MutexRights.FullControl, AccessControlType.Allow));
            try { return new Mutex(true, "HoboDeck", out first, who); }
            catch (UnauthorizedAccessException) { first = false; return null; }   // v1.24 or older, as administrator
        }

        // Each folder has its own, so removing one copy does not close another.
        static string QuitName(string folder)
        {
            using (var sha = SHA256.Create())
                return "HoboDeck-quit-" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(folder.TrimEnd('\\').ToLowerInvariant())), 0, 8);
        }

        const string ShowName = "HoboDeck-show";

        // The running copy listens for these; act is called on another thread.
        public static void Listen(Action quit, Action show)
        {
            On(QuitName(Folder), quit);
            On(ShowName, show);
        }

        static void On(string name, Action act)
        {
            var who = new EventWaitHandleSecurity();
            who.AddAccessRule(new EventWaitHandleAccessRule(User, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            try
            {
                bool made;
                var e = new EventWaitHandle(false, EventResetMode.AutoReset, name, out made, who);
                new Thread(() => { while (true) { e.WaitOne(); act(); } }) { IsBackground = true, Name = name }.Start();
            }
            catch (UnauthorizedAccessException x) { Log.Write("listen: " + x.Message); }
        }

        static bool Signal(string name)
        {
            try { using (EventWaitHandle e = EventWaitHandle.OpenExisting(name)) return e.Set(); }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static bool Show() { return Signal(ShowName); }

        // Closes the copy running from this folder, if there is one, and waits for it.
        public static void Quit()
        {
            if (!Signal(QuitName(Folder))) return;
            bool first;
            using (Mutex only = Only(out first))
                if (only != null && !first) try { only.WaitOne(10000); } catch (AbandonedMutexException) { }
            Thread.Sleep(500);   // it lets go of the lock just before its exe
        }
    }

    static class Setup
    {
        static bool Same(string a, string b) { return string.Equals((a ?? "").TrimEnd('\\'), (b ?? "").TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }

        static string FolderOf(string exe) { try { return string.IsNullOrEmpty(exe) ? null : Path.GetDirectoryName(exe); } catch (ArgumentException) { return null; } }

        // A copy that starts with Windows from another folder, whose settings this one can take over. Null if there is none.
        public static string OtherCopy(string shortcut, string task)
        {
            foreach (string exe in new[] { task, shortcut })
            {
                string folder = FolderOf(exe);
                if (folder != null && !Same(folder, Copies.Folder) && File.Exists(Path.Combine(folder, "hobodeck.json"))) return folder;
            }
            return null;
        }

        // The first run of a newly installed copy: offers to take over from one unzipped earlier. Returns false if this copy
        // should close, because Windows is starting it again as administrator.
        public static bool MoveIn()
        {
            string settings = Path.Combine(Copies.Folder, "hobodeck.json");
            if (File.Exists(settings)) return true;
            string shortcut = Tray.StartupTarget, task = AdminStart.Program, from = OtherCopy(shortcut, task);
            if (from == null) return true;
            bool admin = Same(FolderOf(task), from);
            if (MessageBox.Show("You already have a HoboDeck in this folder:\n\n" + from + "\n\nBring its tiles, settings and connections over to the newly installed one, and start this one with Windows instead?" +
                                (admin ? " Windows will ask for permission, because yours starts as administrator." : "") +
                                "\n\nThe old folder is left as it is. You can delete it once you are happy with this one.",
                                "HoboDeck", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return true;
            File.Copy(Path.Combine(from, "hobodeck.json"), settings);
            Log.Write("settings copied from an earlier copy");
            if (Same(FolderOf(shortcut), from)) Tray.SetStartup(true);
            return !(admin && AdminStart.Set(true, !CpuTemp.IsAdmin) && !CpuTemp.IsAdmin);
        }

        // Before the installer removes the files. Settings are left, in case HoboDeck comes back.
        public static void Remove()
        {
            Copies.Quit();
            if (Same(FolderOf(Tray.StartupTarget), Copies.Folder)) Tray.SetStartup(false);
            if (Same(FolderOf(AdminStart.Program), Copies.Folder)) AdminStart.Set(false, false);
            foreach (string name in Libraries.Names) Updater.Forget(Path.Combine(Copies.Folder, name));
            Updater.Forget(Application.ExecutablePath);
        }

        // Shown while an older copy, which cannot be asked to close, is running from somewhere else.
        public static bool WaitForOther(Mutex only)
        {
            while (true)
            {
                if (only != null) try { if (only.WaitOne(1000)) return true; } catch (AbandonedMutexException) { return true; }
                if (MessageBox.Show("Another copy of HoboDeck is running. Right-click its icon by the clock and choose Exit, then click Retry to start the one you just installed.",
                                    "HoboDeck", MessageBoxButtons.RetryCancel, MessageBoxIcon.Information) != DialogResult.Retry) return false;
                if (only == null) { Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--installed") { UseShellExecute = false }); return false; }
            }
        }
    }
}
