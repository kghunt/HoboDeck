// Ready-made pages for well-known apps. They are in the pages folder of HoboDeck's repository, so new ones need no new version.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace HoboDeck
{
    class ReadyPage
    {
        public string Name = "", File = "", About = "", Pack;    // Pack: the link of the tile pack its tiles are from
        public List<string> On;      // windows, linux, or not given for both. "windows 2" is one that versions before 1.38 cannot use, and they leave it out.

        class Index { public List<ReadyPage> Pages = null; }

        public static string Where = "https://raw.githubusercontent.com/kghunt/HoboDeck/main/pages/";   // or a folder, to try pages out

        public static List<ReadyPage> Read(string json)
        {
            Index all = new JavaScriptSerializer().Deserialize<Index>(json);
            if (all == null || all.Pages == null) throw new InvalidDataException();
            return all.Pages.FindAll(p => p != null && !string.IsNullOrWhiteSpace(p.Name) && Regex.IsMatch(p.File ?? "", @"^[a-z0-9-]{1,60}\.hobodeck\z") && (p.On == null || p.On.Contains("windows") || p.On.Contains("windows 2"))
                                          && (p.Pack == null || Regex.IsMatch(p.Pack, @"^https://github\.com/kghunt/HoboDeck/tree/main/packs/[a-z0-9-]{1,60}\z")));
        }

        public static List<ReadyPage> List() { return Read(Packs.Fetch(Where + "index.json")); }

        public List<TilePage> Get()
        {
            List<TilePage> pages = PageFile.Read(Packs.Fetch(Where + File));
            foreach (TileDef t in PageFile.SelfActing(pages)) t.Auto = false;   // nothing acts by itself unless you say so
            return pages;
        }

        // Everything the tiles do, a line for each.
        public static string Describe(List<TilePage> pages)
        {
            var lines = new List<string>();
            foreach (TilePage p in pages)
            {
                if (pages.Count > 1) lines.Add(p.Name.ToUpperInvariant());
                foreach (TileDef t in p.Tiles) Describe(t, "", lines);
                if (p.Live != "") lines.Add("Empty squares: filled by " + (p.Live == Live.Claude ? "your Claude Code sessions" : p.Live == Live.Script ? "your scripts" : "the tile pack's list"));
            }
            return string.Join("\r\n", lines);
        }

        static void Describe(TileDef t, string before, List<string> lines)
        {
            if (t == null || t.Kind == "") return;
            string does = t.Kind == "keys" ? t.Arg : t.Kind == "submenu" ? "opens these" : t.Kind == "pack" ? "from the tile pack" : TileKinds.Names[Array.IndexOf(TileKinds.All, t.Kind)];
            if (t.Kind == "open" || t.Kind == "macro" || t.Kind == "toggle" || t.Kind == "webhook" || t.Kind == "web" || t.Kind == "monitor") does += ": " + t.Arg.Replace("\r", "").Replace("\n", "; ");
            lines.Add(before + TileKinds.Label(t) + ": " + does);
            if (t.Hold != null) Describe(t.Hold, before + "    held, ", lines);
            if (t.Double != null) Describe(t.Double, before + "    tapped twice, ", lines);
            if (t.Sub != null) foreach (TileDef s in t.Sub) Describe(s, before + "    ", lines);
        }

        // One of your pages that already comes up with an app of this one, as only the first does.
        public static TilePage Before(List<TilePage> yours, TilePage p)
        {
            foreach (string g in (p.Games ?? "").Split(',')) if (g.Trim() != "") { TilePage had = yours.Find(x => x != p && x.Plays(g.Trim())); if (had != null) return had; }
            return null;
        }
    }

    class ReadyPages : SetupForm
    {
        readonly ListBox list = new ListBox { Bounds = new Rectangle(16, 62, 176, 262), IntegralHeight = false, AccessibleName = "Apps" };
        readonly Label about;
        readonly TextBox tiles = new TextBox { Bounds = new Rectangle(204, 148, 276, 176), Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, AccessibleName = "What its tiles do" };
        readonly Dictionary<string, List<TilePage>> got = new Dictionary<string, List<TilePage>>();
        List<ReadyPage> all = new List<ReadyPage>();
        string state = "getting the list";
        bool gone;

        public List<TilePage> Chosen;   // what to add
        public string Pack;             // and the tile pack it needs, or null

        public ReadyPages() : base("Ready-made pages", 404)
        {
            Text = "HoboDeck - Ready-made pages";
            Status = () => state;
            Go.Text = "Add";
            Go.Enabled = false;
            Say("Pages for well-known apps. Each comes up on the deck by itself while its app is in front, and is yours to change once added.", 14, 40);
            about = Say("", 62, 82, true);
            about.SetBounds(204, 62, 276, 82);
            Controls.AddRange(new Control[] { list, tiles });
            Link("Made a good one? See how to share it", 332, "https://github.com/kghunt/HoboDeck/tree/main/pages#adding-yours");
            list.SelectedIndexChanged += delegate { Follow(); };
            list.DoubleClick += delegate { if (Go.Enabled) Go.PerformClick(); };
            Go.Click += delegate { Pack = all[list.SelectedIndex].Pack; Chosen = got[all[list.SelectedIndex].File].ConvertAll(p => p.Copy()); DialogResult = DialogResult.OK; };
            FormClosed += delegate { gone = true; };
            Theme.Apply(this, "Ready-made pages", "Add a page for an app you use");
            Shown += delegate {
                Work(() => ReadyPage.List(), found => {
                    all = found;
                    foreach (ReadyPage p in all) list.Items.Add(p.Name);
                    state = "ready";
                    if (all.Count > 0) list.SelectedIndex = 0;
                });
            };
        }

        void Follow()
        {
            int i = list.SelectedIndex;
            ReadyPage p = i < 0 ? null : all[i];
            List<TilePage> pages = null;
            about.Text = p == null ? "" : p.About;
            Go.Enabled = p != null && got.TryGetValue(p.File, out pages);
            tiles.Text = pages == null ? "" : ReadyPage.Describe(pages);
            if (p == null || pages != null) return;
            tiles.Text = "Getting it...";
            Work(() => p.Get(), found => { got[p.File] = found; if (list.SelectedIndex == i) Follow(); });
        }

        void Work<T>(Func<T> get, Action<T> then)
        {
            ThreadPool.QueueUserWorkItem(delegate {
                T found = default(T);
                string why = null;
                try { found = get(); }
                catch (Exception e) { Log.Write("ready-made pages: " + e.Message); why = e is InvalidDataException || e is ArgumentException || e is InvalidOperationException ? "it could not be read" : "no answer from GitHub"; }
                try { if (!gone) BeginInvoke((Action)delegate { if (gone) return; if (why == null) { state = "ready"; then(found); } else { state = why; tiles.Text = ""; } }); }
                catch (InvalidOperationException) { }
            });
        }
    }
}
