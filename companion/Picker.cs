// The list of what a tile can do, which has grown long: it opens with a box that filters it as you type.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace HoboDeck
{
    class KindBox : ComboBox
    {
        public Func<int, string> Words = i => "";   // other words an item can be found by
        readonly ToolStripDropDown drop = new ToolStripDropDown { AutoSize = false, Padding = Padding.Empty, BackColor = Color.White };
        readonly Panel panel = new Panel { BackColor = Color.White };
        readonly TextBox filter = new TextBox { AccessibleName = "Filter the list", BorderStyle = BorderStyle.FixedSingle };
        readonly ListBox list = new ListBox { BorderStyle = BorderStyle.None, IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 24, AccessibleName = "What the tile does" };
        readonly Label none = new Label { Text = "Nothing matches", ForeColor = Theme.Muted, TextAlign = ContentAlignment.MiddleCenter };
        readonly List<int> shown = new List<int>();   // the items listed now, by their place in the whole list
        int over = -1;

        public KindBox()
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            panel.Controls.AddRange(new Control[] { none, filter, list });
            drop.Items.Add(new ToolStripControlHost(panel) { AutoSize = false, Margin = Padding.Empty, Padding = Padding.Empty });
            filter.TextChanged += delegate { Fill(-1); };
            filter.KeyDown += (s, e) => {
                int by = e.KeyCode == Keys.Down ? 1 : e.KeyCode == Keys.Up ? -1 : e.KeyCode == Keys.PageDown ? 10 : e.KeyCode == Keys.PageUp ? -10 : 0;
                if (by != 0 && shown.Count > 0) list.SelectedIndex = Math.Max(0, Math.Min(shown.Count - 1, list.SelectedIndex + by));
                if (e.KeyCode == Keys.Enter) Pick(list.SelectedIndex);
                if (e.KeyCode == Keys.Escape) drop.Close();
                if (by != 0 || e.KeyCode == Keys.Enter || e.KeyCode == Keys.Escape) e.Handled = e.SuppressKeyPress = true;
            };
            list.MouseMove += (s, e) => {
                int at = list.IndexFromPoint(e.Location);
                if (at == over) return;   // the list scrolling under a still mouse must not undo the arrow keys
                over = at;
                if (at >= 0) list.SelectedIndex = at;
            };
            list.MouseClick += (s, e) => Pick(list.IndexFromPoint(e.Location));
            list.MouseUp += delegate { if (drop.Visible) filter.Focus(); };
            list.DrawItem += (s, e) => {
                if (e.Index < 0) return;
                bool on = (e.State & DrawItemState.Selected) != 0;
                if (on) Theme.ListRow(e, Color.FromArgb(228, 231, 255)); else e.Graphics.FillRectangle(Brushes.White, e.Bounds);
                TextRenderer.DrawText(e.Graphics, list.Items[e.Index].ToString(), Font, new Rectangle(e.Bounds.X + 8, e.Bounds.Y, e.Bounds.Width - 10, e.Bounds.Height), Theme.Ink,
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            };
        }

        protected override void Dispose(bool disposing) { if (disposing) drop.Dispose(); base.Dispose(disposing); }

        public bool Open { get { return drop.Visible; } }

        public void OpenList(string typed)
        {
            if (drop.Visible || Items.Count == 0) return;
            Rectangle at = RectangleToScreen(ClientRectangle), screen = Screen.FromControl(this).WorkingArea;
            int below = screen.Bottom - at.Bottom, above = at.Top - screen.Top;
            int high = Math.Min(36 + Items.Count * list.ItemHeight + 6, Math.Min(460, Math.Max(below, above) - 8));
            var size = new Size(Math.Max(Width, 290), high);
            drop.Size = size;
            drop.Items[0].Size = panel.Size = new Size(size.Width - 2, size.Height - 2);
            filter.SetBounds(6, 6, panel.Width - 12, 24);
            list.SetBounds(2, 36, panel.Width - 4, panel.Height - 38);
            none.SetBounds(2, 44, panel.Width - 4, 24);
            filter.Text = typed ?? "";
            Fill(string.IsNullOrEmpty(typed) ? SelectedIndex : -1);
            drop.Show(new Point(Math.Min(at.Right, screen.Right) - size.Width, below >= high || below >= above ? at.Bottom : at.Top - high));
            filter.Focus();
            filter.SelectionStart = filter.TextLength;
        }

        // Every word typed must be in the name or in the item's other words.
        public static bool Matches(string name, string words, string typed)
        {
            foreach (string w in (typed ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                if ((name + " " + words).IndexOf(w, StringComparison.CurrentCultureIgnoreCase) < 0) return false;
            return true;
        }

        public List<int> Find(string typed)
        {
            var found = new List<int>();
            for (int i = 0; i < Items.Count; i++) if (Matches(Items[i].ToString(), Words(i), typed)) found.Add(i);
            // A name with the word in it comes before one that is only about it.
            if (!string.IsNullOrWhiteSpace(typed)) { List<int> named = found.FindAll(i => Matches(Items[i].ToString(), "", typed)); found.RemoveAll(named.Contains); found.InsertRange(0, named); }
            return found;
        }

        void Fill(int select)
        {
            shown.Clear();
            shown.AddRange(Find(filter.Text));
            list.BeginUpdate();
            list.Items.Clear();
            foreach (int i in shown) list.Items.Add(Items[i]);
            list.EndUpdate();
            list.Visible = shown.Count > 0;
            none.Visible = !list.Visible;
            if (shown.Count > 0) list.SelectedIndex = Math.Max(0, shown.IndexOf(select));
        }

        void Pick(int at)
        {
            if (at < 0 || at >= shown.Count) return;
            int item = shown[at];
            drop.Close();
            Focus();
            SelectedIndex = item;
        }

        protected override void WndProc(ref Message m)
        {
            // A click, a double click, or something such as a screen reader asking for the list.
            if (m.Msg == 0x201 || m.Msg == 0x203) { Focus(); OpenList(null); return; }
            if (m.Msg == 0x14F) { if (m.WParam != IntPtr.Zero && IsHandleCreated) BeginInvoke((Action)delegate { OpenList(null); }); return; }
            base.WndProc(ref m);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.F4 && !e.Alt || (e.Alt && (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up)) || e.KeyCode == Keys.Space) { e.Handled = e.SuppressKeyPress = true; OpenList(null); return; }
            base.OnKeyDown(e);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            if (char.IsLetterOrDigit(e.KeyChar)) { e.Handled = true; OpenList(e.KeyChar.ToString()); return; }
            base.OnKeyPress(e);
        }
    }
}
