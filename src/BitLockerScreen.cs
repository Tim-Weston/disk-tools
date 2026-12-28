using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace DiskTools
{
    /// <summary>
    /// The BitLocker screen of the main window: every drive BitLocker can work on, what state it is in, and the
    /// buttons that fit that state (unlock, recovery key, suspend, resume, lock, turn off, turn on).
    /// </summary>
    public partial class MainForm
    {
        string bitLockerSaid = "";
        bool bitLockerSaidOk = true;
        Timer bitLockerWatch;

        int BitLockerStep(int y)
        {
            heading.Text = "BitLocker";
            sub.Text = "Unlock a locked drive, read or save its recovery key, suspend, turn off or turn on.";
            int w = Width0;
            List<BitLockerVolume> volumes;
            Cursor = Cursors.WaitCursor;
            try { volumes = BitLocker.List(); } finally { Cursor = Cursors.Default; }

            if (bitLockerSaid != "")
            {
                Panel said = new Panel();
                said.BackColor = Color.White;
                int inner = AddWrapped(said, 14, 10, w - 28, bitLockerSaid, bitLockerSaidOk ? Theme.Good : Theme.Bad);
                said.SetBounds(0, y, w, inner + 6);
                Color edge = bitLockerSaidOk ? Theme.Good : Theme.Bad;
                said.Paint += delegate(object s, PaintEventArgs e) { using (SolidBrush b = new SolidBrush(edge)) { e.Graphics.FillRectangle(b, 0, 0, Theme.S(4), said.Height); } };
                body.Controls.Add(said);
                y += said.Height + 10;
            }

            y = AddCaption(0, y, w, "DRIVES");
            if (volumes.Count == 0)
            {
                y = AddWrapped(0, y, w, "Windows reports no drive that BitLocker can work on. Either this Windows has no BitLocker, or no drive with a letter is plugged in.", Theme.Muted);
            }
            bool converting = false;
            foreach (BitLockerVolume v in volumes)
            {
                if (v.State == "encrypting" || v.State == "decrypting") { converting = true; }
                y = BitLockerRow(v, y, w);
            }
            y = AddWrapped(0, y + 4, w, "A locked drive cannot be cloned, imaged or repaired until it is unlocked here. A copy made from an unlocked BitLocker drive is not encrypted: "
                + "save the recovery key before the job and turn BitLocker on for the new disk afterwards if the customer wants it. Windows Home can unlock, suspend and turn off, but cannot turn BitLocker on.", Theme.Muted);

            // While a drive is encrypting or decrypting the percentage moves: read again every few seconds.
            if (bitLockerWatch == null)
            {
                bitLockerWatch = new Timer();
                bitLockerWatch.Interval = 8000;
                bitLockerWatch.Tick += delegate
                {
                    if (job == Job.BitLocker && step == 1 && !busy && Form.ActiveForm == this) { Show(1); } else if (job != Job.BitLocker) { bitLockerWatch.Stop(); }
                };
            }
            if (converting) { bitLockerWatch.Start(); } else { bitLockerWatch.Stop(); }
            return y;
        }

        int BitLockerRow(BitLockerVolume v, int y, int w)
        {
            Panel row = new Panel();
            row.BackColor = Color.White;
            Label name = new Label();
            name.UseMnemonic = false;
            name.Font = Theme.F("Segoe UI Semibold", 10.5f, FontStyle.Regular);
            name.ForeColor = Theme.Ink;
            name.Text = v.Letter + ":" + (v.Label != "" ? "  " + v.Label : "");
            name.SetBounds(14, 10, Math.Max(100, w / 2 - 20), 22);
            Label state = new Label();
            state.UseMnemonic = false;
            state.Font = Theme.F("Segoe UI Semibold", 9.5f, FontStyle.Regular);
            state.TextAlign = ContentAlignment.MiddleRight;
            state.ForeColor = v.State == "on" ? Theme.Good : v.State == "locked" ? Theme.Bad : v.State == "off" ? Theme.Muted : Theme.Amber;
            state.Text = v.Words();
            state.SetBounds(w / 2, 10, w / 2 - 14, 22);
            Label about = new Label();
            about.UseMnemonic = false;
            about.ForeColor = Theme.Muted;
            about.Text = (v.Disk >= 0 ? "Disk " + v.Disk + "  ·  " : "") + (v.Size > 0 ? DiskTools.Text.Bytes(v.Size) + "  ·  " : "")
                + (v.Protectors.Count > 0 ? "Opens with: " + string.Join(", ", v.Protectors.ToArray()) : v.State == "off" ? "Not encrypted" : "Keys cannot be read while it is locked");
            about.SetBounds(14, 34, w - 28, 18);
            row.Controls.Add(name); row.Controls.Add(state); row.Controls.Add(about);

            int x = 14, by = 58;
            string l = v.Letter;
            bool readable = !v.Locked && v.State != "off";
            if (v.Locked) { x = BitLockerButton(row, x, ref by, w, "Unlock...", true, delegate { BitLockerUnlock(l); }); }
            if (readable && v.HasRecoveryKey) { x = BitLockerButton(row, x, ref by, w, "Recovery key...", false, delegate { BitLockerShowKey(l, BitLocker.Keys(l), "Recovery key for " + l + ":"); }); }
            if (v.State == "on") { x = BitLockerButton(row, x, ref by, w, "Suspend", false, delegate { BitLockerAsk(l, "Suspend BitLocker protection on drive " + l + ": now?\n\nThe files stay encrypted, but anyone can open the drive until you press Resume. It does not come back by itself.", delegate { return BitLocker.Suspend(l); }); }); }
            if (v.State == "suspended") { x = BitLockerButton(row, x, ref by, w, "Resume", true, delegate { BitLockerDo(delegate { return BitLocker.Resume(l); }); }); }
            if (v.State == "on" || v.State == "suspended")
            {
                x = BitLockerButton(row, x, ref by, w, "Lock", false, delegate { BitLockerAsk(l, "Lock drive " + l + ": now?\n\nIts files cannot be reached until it is unlocked with its password or recovery key. Make sure you have one of them first.", delegate { return BitLocker.Lock(l); }); });
            }
            if (v.State == "on" || v.State == "suspended" || v.State == "paused")
            {
                x = BitLockerButton(row, x, ref by, w, "Turn off...", false, delegate { BitLockerAsk(l, "Turn BitLocker OFF on drive " + l + ": now?\n\nThe files stay, but the drive is decrypted and no longer protected. Decrypting runs in the background, can take hours on a big drive, and carries on after a restart.", delegate { return BitLocker.TurnOff(l); }); });
            }
            if (v.State == "off") { x = BitLockerButton(row, x, ref by, w, "Turn on...", false, delegate { BitLockerTurnOn(l); }); }
            if (v.State == "encrypting" || v.State == "decrypting")
            {
                Label wait = new Label();
                wait.ForeColor = Theme.Muted;
                wait.Text = "Running in the background. This screen reads it again every few seconds.";
                wait.SetBounds(x + 4, by + 5, Math.Max(60, w - x - 20), 18);
                row.Controls.Add(wait);
            }
            row.SetBounds(0, y, w, by + 38);
            row.Paint += delegate(object s, PaintEventArgs e) { using (Pen p = new Pen(Theme.Line)) { e.Graphics.DrawRectangle(p, 0, 0, row.Width - 1, row.Height - 1); } };
            body.Controls.Add(row);
            return y + row.Height + 8;
        }

        int BitLockerButton(Panel row, int x, ref int y, int w, string text, bool main, EventHandler click)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.System;
            int width = Math.Max(84, Theme.D(TextRenderer.MeasureText(text, Font).Width) + 28);
            if (x + width > w - 14 && x > 14) { x = 14; y += 32; }
            b.SetBounds(x, y, width, 28);
            if (main) { b.Font = new Font(Font, FontStyle.Bold); }
            b.Click += click;
            row.Controls.Add(b);
            return x + width + 8;
        }

        delegate BitLockerResult BitLockerAct();

        void BitLockerDo(BitLockerAct act)
        {
            BitLockerResult r;
            Cursor = Cursors.WaitCursor;
            try { r = act(); } catch (Exception e) { r = new BitLockerResult(); r.Text = e.Message; } finally { Cursor = Cursors.Default; }
            bitLockerSaid = r.Text;
            bitLockerSaidOk = r.Ok;
            LoadDisks();
            Show(1);
        }

        void BitLockerAsk(string letter, string question, BitLockerAct act)
        {
            if (MessageBox.Show(this, question, "BitLocker", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) { return; }
            BitLockerDo(act);
        }

        void BitLockerUnlock(string letter)
        {
            using (SecretForm ask = new SecretForm("Unlock " + letter + ":", "Type the 48-digit recovery key for " + letter + ": (dashes and spaces do not matter), or the drive's password if it has one."))
            {
                if (ask.ShowDialog(this) != DialogResult.OK) { return; }
                string secret = ask.Secret;
                BitLockerDo(delegate { return BitLocker.Unlock(letter, secret); });
            }
        }

        void BitLockerTurnOn(string letter)
        {
            if (MessageBox.Show(this, "Turn BitLocker ON for drive " + letter + ": now?\n\nThe drive is encrypted (the space in use) and gets a new recovery key. Without that key the files are lost if the drive ever locks, "
                + "so the next box shows it: save it somewhere other than this drive and give it to the customer.\n\nEncrypting runs in the background and carries on after a restart.",
                "BitLocker", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) { return; }
            BitLockerResult r;
            Cursor = Cursors.WaitCursor;
            try { r = BitLocker.TurnOn(letter); } finally { Cursor = Cursors.Default; }
            bitLockerSaid = r.Text;
            bitLockerSaidOk = r.Ok;
            if (r.Keys.Count > 0) { BitLockerShowKey(letter, r, (r.Ok ? "BitLocker is turning on for " : "A recovery key was added to ") + letter + ":. Save this key now."); }
            LoadDisks();
            Show(1);
        }

        void BitLockerShowKey(string letter, BitLockerResult keys, string title)
        {
            if (keys.Keys.Count == 0)
            {
                bitLockerSaid = keys.Text;
                bitLockerSaidOk = false;
                Show(1);
                return;
            }
            using (KeyForm show = new KeyForm(title, letter, keys.Keys)) { show.ShowDialog(this); }
        }
    }

    /// <summary>Asks for a recovery key or password. Hidden as it is typed unless the person ticks Show.</summary>
    class SecretForm : Form
    {
        readonly TextBox box = new TextBox();
        public string Secret { get { return box.Text; } }

        public SecretForm(string title, string message)
        {
            Text = title;
            Font = Theme.F("Segoe UI", 9f, FontStyle.Regular);
            BackColor = Color.White;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
            int w = Math.Min(560, Theme.D(Screen.PrimaryScreen.WorkingArea.Width) - 40);
            Label say = new Label();
            say.UseMnemonic = false;
            say.Font = Font;
            say.Text = message;
            say.ForeColor = Theme.Ink;
            int height = Theme.TextHeight(say, w - 36);
            say.SetBounds(18, 16, w - 36, height);
            int y = 16 + height + 12;
            box.Font = Theme.F("Consolas", 10f, FontStyle.Regular);
            box.UseSystemPasswordChar = true;
            box.MaxLength = 256;
            box.SetBounds(18, y, w - 36, 26);
            y += 34;
            CheckBox show = new CheckBox();
            show.Text = "Show what I type";
            show.SetBounds(18, y, 200, 22);
            show.CheckedChanged += delegate { box.UseSystemPasswordChar = !show.Checked; };
            Button ok = new Button();
            ok.Text = "Unlock";
            ok.Enabled = false;
            ok.FlatStyle = FlatStyle.System;
            ok.SetBounds(w - 18 - 90 - 8 - 90, y, 90, 30);
            ok.DialogResult = DialogResult.OK;
            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.FlatStyle = FlatStyle.System;
            cancel.SetBounds(w - 18 - 90, y, 90, 30);
            cancel.DialogResult = DialogResult.Cancel;
            box.TextChanged += delegate { ok.Enabled = box.Text.Trim() != ""; };
            AcceptButton = ok;
            CancelButton = cancel;
            Controls.Add(say); Controls.Add(box); Controls.Add(show); Controls.Add(ok); Controls.Add(cancel);
            ClientSize = new Size(w, y + 46);
            Theme.Up(this);
        }
    }

    /// <summary>Shows a drive's recovery keys so they can be read out, copied or saved to a file that is not on that drive.</summary>
    class KeyForm : Form
    {
        public KeyForm(string title, string letter, List<RecoveryKey> keys)
        {
            Text = "BitLocker recovery key";
            Font = Theme.F("Segoe UI", 9f, FontStyle.Regular);
            BackColor = Color.White;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
            int w = Math.Min(600, Theme.D(Screen.PrimaryScreen.WorkingArea.Width) - 40);
            string text = BitLocker.KeyFileText(letter, keys);
            Label head = new Label();
            head.UseMnemonic = false;
            head.Font = Theme.F("Segoe UI Semibold", 10.5f, FontStyle.Regular);
            head.ForeColor = Theme.Ink;
            head.Text = title;
            int headHeight = Theme.TextHeight(head, w - 36);
            head.SetBounds(18, 14, w - 36, headHeight);
            TextBox box = new TextBox();
            box.Multiline = true;
            box.ReadOnly = true;
            box.BackColor = Theme.Page;
            box.Font = Theme.F("Consolas", 10f, FontStyle.Regular);
            box.ScrollBars = keys.Count > 2 ? ScrollBars.Vertical : ScrollBars.None;
            box.Text = text;
            box.TabStop = false;
            box.Select(0, 0);
            int boxHeight = Math.Min(300, 96 + keys.Count * 52);
            box.SetBounds(18, 22 + headHeight, w - 36, boxHeight);
            int y = 22 + headHeight + boxHeight + 8;
            Label note = new Label();
            note.ForeColor = Theme.Muted;
            note.Font = Font;
            note.UseMnemonic = false;
            note.Text = "Keep it off this drive: a key saved on the drive it opens is no use. Never leave a customer's key on a shop PC.";
            int noteHeight = Theme.TextHeight(note, w - 36);
            note.SetBounds(18, y, w - 36, noteHeight);
            y += noteHeight + 10;
            Label said = new Label();
            said.ForeColor = Theme.Good;
            said.SetBounds(18, y + 6, w - 36 - 300, 20);
            Button copy = new Button();
            copy.Text = "Copy";
            copy.FlatStyle = FlatStyle.System;
            copy.SetBounds(w - 18 - 90 - 8 - 110 - 8 - 80, y, 80, 30);
            copy.Click += delegate { try { Clipboard.SetText(text); said.ForeColor = Theme.Good; said.Text = "Copied."; } catch (Exception) { said.ForeColor = Theme.Bad; said.Text = "Could not copy."; } };
            Button save = new Button();
            save.Text = "Save to a file...";
            save.FlatStyle = FlatStyle.System;
            save.SetBounds(w - 18 - 90 - 8 - 110, y, 110, 30);
            save.Click += delegate
            {
                using (SaveFileDialog pick = new SaveFileDialog())
                {
                    pick.Title = "Save the recovery key (not on " + letter + ":)";
                    pick.Filter = "Text file (*.txt)|*.txt";
                    pick.FileName = "BitLocker recovery key " + Environment.MachineName + " " + letter + " " + DateTime.Now.ToString("yyyy-MM-dd") + ".txt";
                    if (pick.ShowDialog(this) != DialogResult.OK) { return; }
                    if (Path.GetPathRoot(Path.GetFullPath(pick.FileName)).StartsWith(letter + ":", StringComparison.OrdinalIgnoreCase))
                    {
                        said.ForeColor = Theme.Bad; said.Text = "Not on " + letter + ": itself. Pick another drive.";
                        return;
                    }
                    try { File.WriteAllText(pick.FileName, text); said.ForeColor = Theme.Good; said.Text = "Saved."; }
                    catch (Exception e) { said.ForeColor = Theme.Bad; said.Text = e.Message; }
                }
            };
            Button close = new Button();
            close.Text = "Close";
            close.FlatStyle = FlatStyle.System;
            close.SetBounds(w - 18 - 90, y, 90, 30);
            close.DialogResult = DialogResult.Cancel;
            CancelButton = close;
            Shown += delegate { close.Focus(); box.Select(0, 0); };
            Controls.Add(head); Controls.Add(box); Controls.Add(note); Controls.Add(said); Controls.Add(copy); Controls.Add(save); Controls.Add(close);
            ClientSize = new Size(w, y + 44);
            Theme.Up(this);
        }
    }
}
