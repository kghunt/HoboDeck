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

namespace HoboDeck
{
    static class Updater
    {
        // Raise with each release, to match its tag (v1.10 here).
        public const string Version = "1.10";

        const string Latest = "https://api.github.com/repos/kghunt/HoboDeck/releases/latest";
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
        public static Release Check()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(Latest);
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

        // Downloads the release, checks it, and swaps it in for the exe at exePath, keeping the old one as .old.
        // Throws with a message for the user if anything is wrong; the running copy is left as it was.
        public static void Install(Release r, string exePath)
        {
            if (r.ZipUrl == null || !r.ZipUrl.StartsWith(Downloads + r.Tag + "/", StringComparison.Ordinal))
                throw new InvalidOperationException("The release has no HoboDeck.zip to download.");
            string work = Path.Combine(Path.GetTempPath(), "HoboDeck-update-" + r.Tag);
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

            string fresh = Path.Combine(work, "HoboDeck.exe");
            using (ZipArchive archive = ZipFile.OpenRead(zip))
            {
                ZipArchiveEntry entry = archive.GetEntry("HoboDeck.exe");
                if (entry == null) throw new InvalidOperationException("The download has no HoboDeck.exe in it.");
                entry.ExtractToFile(fresh, true);
            }
            AssemblyName name;
            try { name = AssemblyName.GetAssemblyName(fresh); }
            catch (BadImageFormatException) { throw new InvalidOperationException("The downloaded HoboDeck.exe is not a program HoboDeck recognises."); }
            if (name.Name != "HoboDeck") throw new InvalidOperationException("The downloaded program is not HoboDeck.");

            // A running exe cannot be overwritten, but it can be renamed out of the way.
            string old = exePath + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(exePath, old);
            try { File.Move(fresh, exePath); }
            catch { File.Move(old, exePath); throw; }
            Log.Write("updated to " + r.Tag);
            try { Directory.Delete(work, true); } catch (IOException) { }
        }

        // Removes the copy an update left behind, once the new one is running.
        public static void CleanUp(string exePath)
        {
            try { if (File.Exists(exePath + ".old")) File.Delete(exePath + ".old"); }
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
