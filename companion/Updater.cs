// Checks GitHub for a newer HoboDeck release and, when asked, installs it in place of the running exe.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace HoboDeck
{
    static class Updater
    {
        // Raise with each release, to match its tag (v1.12 here).
        public const string Version = "1.27";

        const string Releases = "https://api.github.com/repos/kghunt/HoboDeck/releases/";
        const string Downloads = "https://github.com/kghunt/HoboDeck/releases/download/";

        public class Release
        {
            public string Tag, Notes, Page, ZipUrl, Sha256;
            public Version Number;
        }

        static Version Parse(string tag)
        {
            Version v;
            return System.Version.TryParse((tag ?? "").TrimStart('v', 'V'), out v) ? v : null;
        }

        public static Version Current { get { return Parse(Version); } }

        // The newest published release, or null if GitHub cannot be reached or has none.
        public static Release Check() { return Find("latest"); }

        static Release Find(string which)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(Releases + which);
            request.UserAgent = "HoboDeck/" + Version;
            request.Accept = "application/vnd.github+json";
            request.Timeout = request.ReadWriteTimeout = 15000;
            string json;
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream())) json = reader.ReadToEnd();
            var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            var r = new Release {
                Tag = data["tag_name"] as string,
                Notes = data.ContainsKey("body") ? data["body"] as string : "",
                Page = data["html_url"] as string
            };
            r.Number = Parse(r.Tag);
            object assets;
            // Lists come back as ArrayList when read into a dictionary.
            if (data.TryGetValue("assets", out assets) && assets is System.Collections.IEnumerable)
                foreach (object o in (System.Collections.IEnumerable)assets)
                {
                    var a = o as Dictionary<string, object>;
                    if (a == null || (a["name"] as string) != "HoboDeck.zip") continue;
                    r.ZipUrl = a["browser_download_url"] as string;
                    object digest;
                    if (a.TryGetValue("digest", out digest) && digest is string && ((string)digest).StartsWith("sha256:"))
                        r.Sha256 = ((string)digest).Substring(7).ToLowerInvariant();
                }
            return r.Number == null ? null : r;
        }

        public static bool IsNewer(Release r) { return r != null && r.Number > Current; }

        // Downloads a release's zip and checks it. Throws with a message for the user if anything is wrong.
        static string Download(Release r, out string work)
        {
            if (r.ZipUrl == null || !r.ZipUrl.StartsWith(Downloads + r.Tag + "/", StringComparison.Ordinal))
                throw new InvalidOperationException("The release has no HoboDeck.zip to download.");
            work = Path.Combine(Path.GetTempPath(), "HoboDeck-update-" + r.Tag);
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            string zip = Path.Combine(work, "HoboDeck.zip");

            var request = (HttpWebRequest)WebRequest.Create(r.ZipUrl);
            request.UserAgent = "HoboDeck/" + Version;
            request.Timeout = request.ReadWriteTimeout = 60000;
            using (var response = request.GetResponse())
            using (Stream from = response.GetResponseStream())
            using (var to = File.Create(zip))
            {
                var buffer = new byte[81920];
                long total = 0;
                int n;
                while ((n = from.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += n;
                    if (total > 100L << 20) throw new InvalidOperationException("The download is far larger than expected.");
                    to.Write(buffer, 0, n);
                }
            }

            // GitHub records each file's checksum when it is uploaded; a mismatch means a broken or altered download.
            if (r.Sha256 != null)
            {
                string got;
                using (var sha = SHA256.Create())
                using (var s = File.OpenRead(zip)) got = BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
                if (got != r.Sha256) throw new InvalidOperationException("The download did not match GitHub's checksum, so it was not installed.");
            }

            return zip;
        }

        // Swaps the release in for the exe at exePath and the DLLs beside it, keeping the old ones as .old until the next start.
        // If anything is wrong, the running copy is left as it was.
        public static void Install(Release r, string exePath)
        {
            string work, zip = Download(r, out work);
            Swap(zip, work, exePath);
            Log.Write("updated to " + r.Tag);
            NoteVersion(r.Number, Path.GetDirectoryName(exePath));
            try { Directory.Delete(work, true); } catch (IOException) { }
        }

        internal static void Swap(string zip, string work, string exePath)
        {
            string folder = Path.GetDirectoryName(exePath), fresh = Path.Combine(work, "HoboDeck.exe");
            var files = new List<KeyValuePair<string, string>>();   // from, to
            using (ZipArchive archive = ZipFile.OpenRead(zip))
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    bool exe = entry.FullName == "HoboDeck.exe";
                    // Only plain names at the top of the zip, so nothing can land in another folder.
                    if (!exe && (entry.FullName != entry.Name || !entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entry.Name != Path.GetFileName(entry.Name))) continue;
                    entry.ExtractToFile(Path.Combine(work, entry.Name), true);
                    files.Add(new KeyValuePair<string, string>(Path.Combine(work, entry.Name), exe ? exePath : Path.Combine(folder, entry.Name)));
                }
            if (!File.Exists(fresh)) throw new InvalidOperationException("The download has no HoboDeck.exe in it.");
            AssemblyName name;
            try { name = AssemblyName.GetAssemblyName(fresh); }
            catch (BadImageFormatException) { throw new InvalidOperationException("The downloaded HoboDeck.exe is not a program HoboDeck recognises."); }
            if (name.Name != "HoboDeck") throw new InvalidOperationException("The downloaded program is not HoboDeck.");

            // Files in use cannot be overwritten, but they can be renamed out of the way.
            var done = new List<string>();
            try
            {
                foreach (KeyValuePair<string, string> f in files)
                {
                    string old = f.Value + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    if (File.Exists(f.Value)) File.Move(f.Value, old);
                    done.Add(f.Value);
                    File.Move(f.Key, f.Value);
                }
            }
            catch
            {
                foreach (string to in done)
                {
                    if (File.Exists(to)) File.Delete(to);
                    if (File.Exists(to + ".old")) File.Move(to + ".old", to);
                }
                throw;
            }
        }

        // Gets the DLLs of this very version. False if it has not been published.
        public static bool FetchLibraries(string folder)
        {
            Release r = Find("tags/v" + Version);
            if (r == null || r.ZipUrl == null) return false;
            string work, zip = Download(r, out work);
            AddLibraries(zip, folder);
            try { Directory.Delete(work, true); } catch (IOException) { }
            return !Libraries.Missing(folder);
        }

        internal static void AddLibraries(string zip, string folder)
        {
            using (ZipArchive archive = ZipFile.OpenRead(zip))
                foreach (string n in Libraries.Names)
                {
                    ZipArchiveEntry entry = archive.GetEntry(n);
                    if (entry != null && !File.Exists(Path.Combine(folder, n))) entry.ExtractToFile(Path.Combine(folder, n));
                }
        }

        // Windows' list of installed apps goes on showing the version the installer put in, unless told. It keeps that where only
        // an administrator can write, so without those rights the list shows the older number until the next installer.
        static void NoteVersion(Version v, string folder)
        {
            if (!CpuTemp.IsAdmin) return;
            try
            {
                using (RegistryKey all = Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"))
                    foreach (string id in all.GetSubKeyNames())
                    {
                        using (RegistryKey k = all.OpenSubKey(id))
                            if (k == null || (k.GetValue("DisplayName") as string) != "HoboDeck" ||
                                !string.Equals(((k.GetValue("InstallLocation") as string) ?? "").TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
                        using (RegistryKey k = all.OpenSubKey(id, true)) k.SetValue("DisplayVersion", v.ToString());
                    }
            }
            catch (Exception e) { Log.Write("installed version: " + e.Message); }
        }

        // Removes the copies an update left behind, once the new one is running.
        public static void CleanUp(string exePath)
        {
            Forget(exePath);
            foreach (string n in Libraries.Names) Forget(Path.Combine(Path.GetDirectoryName(exePath), n));
        }

        public static void Forget(string path)
        {
            try { if (File.Exists(path + ".old")) File.Delete(path + ".old"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Shows what is new, with Update now, Later and Skip this version.
    class UpdateForm : Form
    {
        public bool Skip;

        // GitHub release notes are Markdown: show them without the ** and ` marks, and links as their text.
        static string Plain(string notes)
        {
            string s = (notes ?? "").Replace("\r", "").Replace("**", "").Replace("`", "");
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\[([^\]]+)\]\([^)]+\)", "$1");
            return s.Replace("\n", "\r\n");
        }

        public UpdateForm(Updater.Release r)
        {
            Text = "HoboDeck " + r.Tag;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = SystemFonts.MessageBoxFont;
            ClientSize = new Size(560, 420);
            Controls.Add(new Label {
                Text = "HoboDeck " + r.Tag + " is available. You have v" + Updater.Version + ".",
                Location = new Point(14, 14), AutoSize = true
            });
            var notes = new TextBox {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window,
                Text = Plain(r.Notes), Location = new Point(14, 40), Size = new Size(532, 300)
            };
            Controls.Add(notes);
            Controls.Add(new Label {
                Text = "HoboDeck downloads it from GitHub, checks it, then restarts. If the deck needs new firmware, it offers that next.",
                Location = new Point(14, 348), Size = new Size(532, 34), ForeColor = SystemColors.GrayText
            });
            var update = new Button { Text = "Update now", DialogResult = DialogResult.OK, Location = new Point(300, 384), Size = new Size(90, 28) };
            var later = new Button { Text = "Later", DialogResult = DialogResult.Cancel, Location = new Point(396, 384), Size = new Size(70, 28) };
            var skip = new Button { Text = "Skip this", DialogResult = DialogResult.Cancel, Location = new Point(472, 384), Size = new Size(74, 28) };
            skip.Click += delegate { Skip = true; };
            var page = new LinkLabel { Text = "Open on GitHub", AutoSize = true, Location = new Point(14, 390) };
            page.LinkClicked += delegate { try { Process.Start(new ProcessStartInfo(r.Page) { UseShellExecute = true }); } catch (Exception) { } };
            Controls.AddRange(new Control[] { update, later, skip, page });
            AcceptButton = update;
            CancelButton = later;
            notes.SelectionStart = 0;
            Theme.Apply(this, "Update available", "What is new in HoboDeck " + r.Tag);
        }
    }
}
