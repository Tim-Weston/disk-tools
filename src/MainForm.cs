using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace DiskTools
{
    /// <summary>
    /// The standalone window. Jobs down the left, the disks in this PC drawn as cards with their partitions, picked
    /// as source and destination side by side, the rules' verdict underneath and the start button always in view.
    /// Opens at up to 1120x720; on a small screen (800x600 is the least) it goes compact: narrower job list,
    /// shorter cards, source above destination, and the middle scrolls.
    /// </summary>
    public partial class MainForm : Form
    {
        enum Job { Clone, SaveImage, RestoreImage, Rescue, FixBoot, NewPc, Convert, BitLocker }

        readonly Label heading = new Label();
        readonly Label sub = new Label();
        readonly Panel body = new Panel();
        readonly Panel side = new Panel();
        readonly Panel bottom = new Panel();
        readonly Button back = new Button();
        readonly Button next = new Button();
        readonly Button refresh = new Button();
        readonly Button loadDriver = new Button();
        readonly Button network = new Button();
        readonly Button winRescue = new Button();
        bool wantNetwork, wantWinRescue;
        const string WinRescuePath = @"X:\WinRescue\WinRescue.cmd";
        readonly Label confirmLabel = new Label();
        readonly Label countLabel = new Label();
        readonly Dictionary<Job, NavButton> nav = new Dictionary<Job, NavButton>();
        readonly List<DiskCard> cards = new List<DiskCard>();

        int step = 1;
        Job job = Job.Clone;
        List<DiskInfo> disks = new List<DiskInfo>();
        int sourceNumber = -1;
        int targetNumber = -1;
        TextBox folderBox;
        VerdictPanel verdict;
        string folder = "";
        bool allowed;
        readonly Timer judgeSoon = new Timer();
        readonly Timer layoutSoon = new Timer();
        Size laidOutFor;

        Status running;
        volatile Clone rescuing;
        string layout = "auto";
        string compression = "fast";
        bool thisPcDrivers = true;
        CheckedListBox driverList;
        List<DriverInfo> driversFound = new List<DriverInfo>();
        List<ControllerInfo> controllersHere;
        readonly List<string> driversPicked = new List<string>();
        string driversScanned = null;
        bool fillingDrivers;
        bool Repairing { get { return job == Job.FixBoot || job == Job.NewPc || job == Job.Convert; } }
        bool NeedsTarget { get { return job == Job.Clone || job == Job.RestoreImage; } }
        bool busy;
        ProgressBar bar;
        Label phaseLabel, paceLabel;
        TextBox logBox;
        int logShown;
        readonly Timer ticker = new Timer();

        /// <summary>A small screen: narrower job list, shorter cards, one column.</summary>
        bool Compact { get { return Theme.D(ClientSize.Width) < 960 || Theme.D(ClientSize.Height) < 620; } }

        public MainForm()
        {
            Text = "Disk Tools " + Program.Version + (Brand.Owner == "" ? "" : " · " + Brand.Owner);
            Font = Theme.F("Segoe UI", 9f, FontStyle.Regular);
            Rectangle screen = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(Math.Min(1120, Theme.D(screen.Width) - 16), Math.Min(720, Theme.D(screen.Height) - 40));
            MinimumSize = new Size(640, 420);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Page;

            Panel top = new Panel();
            top.Dock = DockStyle.Top;
            top.Height = 58;
            top.BackColor = Theme.Navy;
            top.Padding = new Padding(16, 8, 16, 6);
            heading.Dock = DockStyle.Top;
            heading.Height = 25;
            heading.Font = Theme.F("Segoe UI Semibold", 12.5f, FontStyle.Regular);
            heading.ForeColor = Color.White;
            heading.UseMnemonic = false;
            sub.Dock = DockStyle.Fill;
            sub.ForeColor = Color.FromArgb(178, 190, 208);
            sub.UseMnemonic = false;
            top.Controls.Add(sub);
            top.Controls.Add(heading);

            side.Dock = DockStyle.Left;
            side.BackColor = Theme.Side;
            int ny = 8;
            ny = NavCaption("COPY", ny);
            ny = Nav(Job.Clone, "Clone to a new disk", ny);
            ny = Nav(Job.SaveImage, "Save an image", ny);
            ny = Nav(Job.RestoreImage, "Restore an image", ny);
            ny = NavCaption("RECOVER", ny + 6);
            ny = Nav(Job.Rescue, "Rescue a failing disk", ny);
            ny = NavCaption("REPAIR", ny + 6);
            ny = Nav(Job.FixBoot, "Fix Windows start-up", ny);
            ny = Nav(Job.NewPc, "Move to a different PC", ny);
            ny = Nav(Job.Convert, "Convert MBR to GPT", ny);
            ny = NavCaption("PROTECT", ny + 6);
            ny = Nav(Job.BitLocker, "BitLocker", ny);
            loadDriver.Text = "Load a driver...";
            loadDriver.FlatStyle = FlatStyle.System;
            loadDriver.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            loadDriver.Click += delegate { LoadDriver(); };
            network.Text = "Network...";
            network.FlatStyle = FlatStyle.System;
            network.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            network.Click += delegate { using (NetworkForm f = new NetworkForm()) { f.ShowDialog(this); } };
            wantNetwork = Disks.InWinPe;      // inside Windows the taskbar does this
            network.Visible = wantNetwork;
            side.Controls.Add(network);
            winRescue.Text = "Reset a password...";
            winRescue.FlatStyle = FlatStyle.System;
            winRescue.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            winRescue.Click += delegate
            {
                // WinRescue (a separate password tool, when the boot disk carries one) opens beside this window; both stay usable.
                try
                {
                    System.Diagnostics.ProcessStartInfo start = new System.Diagnostics.ProcessStartInfo(Environment.SystemDirectory + @"\cmd.exe", "/c \"" + WinRescuePath + "\"");
                    start.WindowStyle = System.Diagnostics.ProcessWindowStyle.Minimized;
                    System.Diagnostics.Process.Start(start);
                }
                catch (Exception e) { MessageBox.Show(this, "WinRescue would not start: " + e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            wantWinRescue = Disks.InWinPe && System.IO.File.Exists(WinRescuePath);
            winRescue.Visible = wantWinRescue;
            side.Controls.Add(winRescue);
            refresh.Text = "Read the disks again";
            refresh.FlatStyle = FlatStyle.System;
            refresh.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            refresh.Click += delegate { LoadDisks(); Show(step); };
            countLabel.ForeColor = Theme.Muted;
            countLabel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            countLabel.UseMnemonic = false;
            side.Controls.Add(loadDriver);
            side.Controls.Add(refresh);
            side.Controls.Add(countLabel);
            side.Resize += delegate { PlaceSide(); };

            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 54;
            bottom.BackColor = Color.White;
            bottom.Paint += delegate(object s, PaintEventArgs e) { using (Pen pen = new Pen(Theme.Line)) { e.Graphics.DrawLine(pen, 0, 0, bottom.Width, 0); } };
            back.Text = "Back";
            back.FlatStyle = FlatStyle.System;
            back.SetBounds(0, 11, 110, 32);
            next.SetBounds(0, 11, 190, 32);
            next.FlatStyle = FlatStyle.Flat;
            next.FlatAppearance.BorderSize = 0;
            next.Font = Theme.F("Segoe UI Semibold", 9.5f, FontStyle.Regular);
            next.ForeColor = Color.White;
            next.EnabledChanged += delegate { PaintNext(); };
            confirmLabel.TextAlign = ContentAlignment.MiddleRight;
            confirmLabel.ForeColor = Theme.Wipe;
            confirmLabel.UseMnemonic = false;
            back.Click += delegate
            {
                if (step == 2)
                {
                    Clone engine = rescuing;
                    if (engine != null && MessageBox.Show(this, "Stop the rescue here?\n\nWhat has been copied is kept. Start Rescue again with the same folder and it carries on.", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                    {
                        engine.StopRequested = true;
                        back.Enabled = false;
                        back.Text = "Stopping";
                    }
                    return;
                }
                Show(1);
            };
            next.Click += delegate { Forward(); };
            bottom.Controls.Add(confirmLabel);
            bottom.Controls.Add(back);
            bottom.Controls.Add(next);
            bottom.Resize += delegate { PlaceBottom(); };

            body.Dock = DockStyle.Fill;
            body.AutoScroll = true;
            body.BackColor = Theme.Page;
            body.Padding = new Padding(16, 10, 16, 8);

            Controls.Add(body);
            Controls.Add(side);
            Controls.Add(bottom);
            Controls.Add(top);

            judgeSoon.Interval = 600;
            judgeSoon.Tick += delegate { judgeSoon.Stop(); Judge(); };
            ticker.Interval = 500;
            ticker.Tick += delegate { Follow(); };
            // The picking screen is laid out for the window's size: lay it out again shortly after a resize.
            layoutSoon.Interval = 180;
            layoutSoon.Tick += delegate { layoutSoon.Stop(); if (step == 1 && laidOutFor != ClientSize) { Show(1); } };
            // Everything above is in design pixels: bring the window and its fixed parts up to this screen's size, once,
            // before any screenful is built.
            Theme.Up(this);
            Resize += delegate { if (step == 1 && WindowState != FormWindowState.Minimized) { layoutSoon.Stop(); layoutSoon.Start(); } };
        }

        int NavCaption(string text, int y)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = Theme.F("Segoe UI", 7.5f, FontStyle.Bold);
            l.ForeColor = Theme.Muted;
            l.SetBounds(14, y, 160, 16);
            side.Controls.Add(l);
            return y + 18;
        }

        int Nav(Job which, string text, int y)
        {
            NavButton b = new NavButton(text);
            b.SetBounds(0, y, 200, 32);
            b.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            b.Click += delegate
            {
                if (busy || step == 2) { return; }
                job = which;
                bitLockerSaid = "";
                Show(1);
            };
            nav[which] = b;
            side.Controls.Add(b);
            return y + 33;
        }

        void PlaceSide()
        {
            int w = side.ClientSize.Width, h = side.ClientSize.Height;
            int m = Theme.S(10), bh = Theme.S(28);
            int navBottom = 0;
            foreach (KeyValuePair<Job, NavButton> n in nav) { navBottom = Math.Max(navBottom, n.Value.Bottom); }
            bool pe = wantNetwork || wantWinRescue;
            // On a short window the four buttons would run into the job list: two rows of two, with short names.
            bool tight = pe && h - Theme.S(170) < navBottom;
            loadDriver.Text = tight ? "Driver..." : "Load a driver...";
            refresh.Text = tight ? "Read again" : "Read the disks again";
            network.Text = "Network...";
            winRescue.Text = tight ? "Password..." : "Reset a password...";
            network.Visible = wantNetwork;
            winRescue.Visible = wantWinRescue;
            if (tight)
            {
                int half = (w - 2 * m - Theme.S(6)) / 2, x2 = m + half + Theme.S(6);
                winRescue.SetBounds(m, h - Theme.S(76), half, bh);
                network.SetBounds(x2, h - Theme.S(76), half, bh);
                loadDriver.SetBounds(m, h - Theme.S(42), half, bh);
                refresh.SetBounds(x2, h - Theme.S(42), half, bh);
                countLabel.SetBounds(Theme.S(12), h - Theme.S(98), w - 2 * m, Theme.S(18));
            }
            else
            {
                loadDriver.SetBounds(m, h - Theme.S(76), w - 2 * m, bh);
                network.SetBounds(m, h - Theme.S(110), w - 2 * m, bh);
                winRescue.SetBounds(m, h - Theme.S(144), w - 2 * m, bh);
                refresh.SetBounds(m, h - Theme.S(42), w - 2 * m, bh);
                countLabel.SetBounds(Theme.S(12), h - Theme.S(wantWinRescue ? 166 : wantNetwork ? 132 : 98), w - 2 * m, Theme.S(18));
            }
            countLabel.Visible = countLabel.Top > navBottom + Theme.S(4);
        }

        void PlaceBottom()
        {
            int w = bottom.ClientSize.Width;
            next.Left = w - next.Width - Theme.S(16);
            back.Left = next.Left - back.Width - Theme.S(8);
            int right = (back.Visible ? back.Left : next.Left) - Theme.S(12);
            confirmLabel.SetBounds(Theme.S(8), Theme.S(11), Math.Max(40, right - Theme.S(16)), Theme.S(32));
        }

        void PaintNext()
        {
            next.BackColor = !next.Enabled ? Color.FromArgb(190, 197, 207) : NeedsTarget && step == 1 ? Theme.Wipe : Theme.Blue;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy)
            {
                e.Cancel = true;
                MessageBox.Show(this, "The job is still running. Closing now would leave it half done. Wait for it to finish.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            base.OnFormClosing(e);
        }


        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Rectangle area = Screen.FromControl(this).WorkingArea;
            if (Width > area.Width || Height > area.Height)
            {
                Bounds = new Rectangle(area.Left, area.Top, Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            }
            LoadDisks();
            Show(1);
            // Come to the front even when started by something that does not own the foreground (a task, the page).
            TopMost = true;
            BeginInvoke((MethodInvoker)delegate { TopMost = false; Activate(); });
        }

        void LoadDisks()
        {
            Cursor = Cursors.WaitCursor;
            try { disks = Disks.List(); }
            catch (Exception e)
            {
                disks = new List<DiskInfo>();
                MessageBox.Show(this, "Windows would not list the disks: " + e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { Cursor = Cursors.Default; }
            if (Pick(sourceNumber) == null) { sourceNumber = -1; }
            if (Pick(targetNumber) == null) { targetNumber = -1; }
            countLabel.Text = disks.Count == 1 ? "1 disk found" : disks.Count + " disks found";
            CheckHealth();
        }

        /// <summary>Load a storage driver (RAID and the like), then read the disks again and say what changed.</summary>
        void LoadDriver()
        {
            if (busy) { return; }
            int before = disks.Count;
            string summary;
            using (LoadDriversForm form = new LoadDriversForm())
            {
                form.ShowDialog(this);
                if (!form.Loaded) { return; }
                summary = form.Summary;
            }
            LoadDisks();
            Show(1);
            int more = disks.Count - before;
            MessageBox.Show(this, summary + "\n\n" + (more > 0 ? (more == 1 ? "1 new disk has" : more + " new disks have") + " appeared in the list."
                : "No new disk appeared. If the disk still does not show: check it is the driver for this controller, try \"Read the disks again\" in a minute, or restart the PC."),
                Text, MessageBoxButtons.OK, more > 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        readonly Dictionary<int, HealthVerdict> health = new Dictionary<int, HealthVerdict>();

        /// <summary>Run the health check on every disk off the window's thread, and redraw the cards as answers come in.</summary>
        void CheckHealth()
        {
            lock (health) { health.Clear(); }
            List<DiskInfo> list = disks;
            System.Threading.Thread worker = new System.Threading.Thread(delegate()
            {
                foreach (DiskInfo d in list)
                {
                    HealthVerdict v;
                    try { v = Health.Check(d, true); } catch (Exception) { continue; }
                    lock (health) { if (list == disks) { health[d.Number] = v; } }
                    try { BeginInvoke((MethodInvoker)delegate { if (list == disks) { SyncCards(); } }); } catch (Exception) { return; }
                }
            });
            worker.IsBackground = true;
            worker.Start();
        }

        DiskInfo Pick(int number) { return disks.Find(delegate(DiskInfo d) { return d.Number == number; }); }

        void Show(int to)
        {
            step = Math.Max(1, Math.Min(3, to));
            laidOutFor = ClientSize;
            side.Width = Theme.S(Compact ? 164 : 204);
            foreach (KeyValuePair<Job, NavButton> n in nav) { n.Value.Selected = n.Key == job; n.Value.Enabled = step != 2; n.Value.Invalidate(); }
            loadDriver.Enabled = refresh.Enabled = network.Enabled = step != 2;
            winRescue.Enabled = step != 2;      // not while a disk is being written
            body.SuspendLayout();
            body.Controls.Clear();
            body.AutoScrollPosition = new Point(0, 0);
            cards.Clear();
            int y = 6;
            verdict = null; folderBox = null; bar = null; logBox = null; driverList = null;
            if (step == 1) { y = DiskStep(y); } else if (step == 2) { y = RunStep(y); } else { y = ReportStep(y); }
            Label foot = new Label();
            foot.SetBounds(0, y, 10, 8);
            body.Controls.Add(foot);
            // Everything above was placed from 0,0: move it in from the edges.
            foreach (Control c in body.Controls) { c.Left += 16; c.Top += 4; }
            // ... and it was all laid out in design pixels: bring this screenful up to the screen's size, once.
            foreach (Control c in body.Controls) { Theme.Up(c); }
            body.ResumeLayout();
            back.Visible = step != 1;
            back.Enabled = step == 3 || (step == 2 && job == Job.Rescue);
            back.Text = step == 3 ? "Start again" : step == 2 && job == Job.Rescue ? "Stop" : "Back";
            confirmLabel.Visible = step == 1 && NeedsTarget;
            PlaceBottom();
            UpdateNext();
        }

        int Width0 { get { return Math.Max(300, Theme.D(body.ClientSize.Width - SystemInformation.VerticalScrollBarWidth) - 32); } }

        /// <summary>The picking screen: two columns side by side (one above the other on a small screen), then the verdict.</summary>
        int DiskStep(int y)
        {
            if (job == Job.BitLocker) { return BitLockerStep(y); }
            string leftCaption, rightCaption;
            if (job == Job.Clone) { heading.Text = "Clone to a new disk"; sub.Text = "Pick the disk to copy on the left and the new disk on the right. The old disk is only read."; leftCaption = "SOURCE  ·  COPY FROM (ONLY READ)"; rightCaption = "DESTINATION  ·  COPY TO (THIS DISK IS WIPED)"; }
            else if (job == Job.SaveImage) { heading.Text = "Save an image"; sub.Text = "Pick the disk to save and the folder to save it in. Nothing on the disk is changed."; leftCaption = "SOURCE  ·  DISK TO SAVE (ONLY READ)"; rightCaption = "DESTINATION  ·  FOLDER ON AN EXTERNAL DISK OR THE NAS"; }
            else if (job == Job.RestoreImage) { heading.Text = "Restore an image"; sub.Text = "Pick the image folder on the left and the disk to put it on on the right."; leftCaption = "SOURCE  ·  IMAGE FOLDER (THE ONE HOLDING IMAGE.JSON)"; rightCaption = "DESTINATION  ·  PUT IT ON (THIS DISK IS WIPED)"; }
            else if (job == Job.Rescue) { heading.Text = "Rescue a failing disk"; sub.Text = "People's files first, bad patches skipped, can stop and carry on. The failing disk is only read."; leftCaption = "SOURCE  ·  FAILING DISK (ONLY READ)"; rightCaption = "DESTINATION  ·  FOLDER FOR THE COPY"; }
            else if (job == Job.FixBoot) { heading.Text = "Fix Windows start-up"; sub.Text = "Rebuilds the boot menu and start-up files of a Windows that will not start."; leftCaption = "DISK HOLDING THE WINDOWS TO FIX"; rightCaption = "WHAT THIS DOES"; }
            else if (job == Job.NewPc) { heading.Text = "Move Windows to a different PC"; sub.Text = "Switches on the disk-controller drivers and adds the new PC's drivers, so a moved disk starts."; leftCaption = "DISK HOLDING THE WINDOWS TO PREPARE"; rightCaption = "DRIVERS FOR THE NEW PC"; }
            else { heading.Text = "Convert a disk from MBR to GPT"; sub.Text = "Changes the disk where it stands with Windows' own converter. The files are kept."; leftCaption = "DISK TO CONVERT"; rightCaption = "WHAT THIS DOES"; }

            int w = Width0;
            bool two = !Compact && w >= 720;
            int gap = 40, cw = two ? (w - gap) / 2 : w, rx = two ? cw + gap : 0;

            // Left column.
            int yl = AddCaption(0, y, cw, leftCaption);
            if (job == Job.RestoreImage) { yl = AddFolder(0, yl, cw, "Pick the image folder (the one named after the PC and the date)."); yl = AddWrapped(0, yl, cw, "The folder is the one Save an image made: it holds windows.wim, recovery.img and image.json.", Theme.Muted); }
            else { yl = AddCards(0, yl, cw, false); }

            // Right column (underneath on a small screen).
            int yr = two ? y : yl + 10;
            if (two && (job == Job.Clone || job == Job.RestoreImage || job == Job.SaveImage || job == Job.Rescue))
            {
                Label arrow = new Label();
                arrow.Text = "→";
                arrow.Font = Theme.F("Segoe UI", 20f, FontStyle.Regular);
                arrow.ForeColor = Theme.Muted;
                arrow.TextAlign = ContentAlignment.MiddleCenter;
                arrow.SetBounds(cw, y + 46, gap, 40);
                body.Controls.Add(arrow);
            }
            yr = AddCaption(rx, yr, cw, rightCaption);
            if (NeedsTarget)
            {
                yr = AddCards(rx, yr, cw, true);
                // MBR to GPT (or back) happens here: the new disk is laid out fresh either way.
                yr = AddChoice(rx, yr + 2, cw, "Layout of the new disk",
                    new string[] { job == Job.Clone ? "Same as the old disk (usual choice)" : "Same as the image (usual choice)", "GPT, for a PC that starts the UEFI way (converts an MBR disk)", "MBR, for an older PC that starts the BIOS way" },
                    layout == "uefi" ? 1 : layout == "bios" ? 2 : 0, delegate(int i) { layout = i == 1 ? "uefi" : i == 2 ? "bios" : "auto"; });
            }
            else if (job == Job.SaveImage)
            {
                yr = AddFolder(rx, yr, cw, "Pick the folder to save the image in. A new folder is made inside it.");
                yr = AddWrapped(rx, yr, cw, "An external disk, or the NAS typed as \\\\server\\share\\folder. A new folder named after the PC and the date is made inside it.", Theme.Muted);
                yr = AddChoice(rx, yr + 4, cw, "Compression",
                    new string[] { "Fast: about half the size of the files (usual choice)", "None: quickest, the image is as big as the files in use", "Smallest: slow, for keeping an image a long time" },
                    compression == "none" ? 1 : compression == "max" ? 2 : 0, delegate(int i) { compression = i == 1 ? "none" : i == 2 ? "max" : "fast"; Judge(); });
            }
            else if (job == Job.Rescue)
            {
                yr = AddFolder(rx, yr, cw, "Pick the folder for the copy. A new folder is made inside it.");
                yr = AddWrapped(rx, yr, cw, "The copy is a disk.vhd that Windows can open, with a map of what was read. Pick the same folder again to carry on a stopped rescue. Run this on another PC with the failing disk plugged in.", Theme.Muted);
            }
            else if (job == Job.FixBoot)
            {
                yr = AddWrapped(rx, yr, cw, "Keeps a copy of the old boot menu on this PC, deletes the start-up files and boot menu on the disk, and builds them again from the Windows found on it (BIOS or UEFI, whichever the disk is laid out for).", Theme.Ink);
                yr = AddWrapped(rx, yr + 4, cw, "The files on the disk are not touched. It works on a disk Windows is not running from: plug the disk into another PC.", Theme.Muted);
            }
            else if (job == Job.Convert)
            {
                yr = AddWrapped(rx, yr, cw, "Asks Windows' own converter (mbr2gpt) whether the disk can be changed, then changes it from MBR to GPT and adds an EFI start-up partition. The files are kept, but there is no undo.", Theme.Ink);
                yr = AddWrapped(rx, yr + 4, cw, "Afterwards the disk only starts a PC whose firmware is set to UEFI. Safer: clone to a new disk and pick the GPT layout, which leaves the old disk untouched.", Theme.Muted);
            }
            else
            {
                if (controllersHere == null) { try { controllersHere = Drivers.Controllers(); } catch (Exception) { controllersHere = new List<ControllerInfo>(); } }
                yr = AddWrapped(rx, yr, cw, "Disk controllers in this PC (a driver is checked against these hardware IDs):", Theme.Muted);
                foreach (ControllerInfo c in controllersHere) { yr = AddWrapped(rx, yr, cw, c.Name + "  ·  " + c.Id + "  ·  " + (c.HasDriver ? "has a driver (" + c.Inf + ")" : "NO DRIVER"), c.HasDriver ? Theme.Ink : Theme.Bad); }
                if (controllersHere.Count == 0) { yr = AddWrapped(rx, yr, cw, "None found.", Theme.Muted); }
                yr = AddCaption(rx, yr + 6, cw, "FOLDER OF DRIVERS TO ADD (OPTIONAL)");
                yr = AddFolder(rx, yr, cw, "Pick the folder holding the driver's .inf files.");
                CheckBox own = new CheckBox();
                own.Text = "This PC is the new PC: only use drivers that match its controllers";
                own.Checked = thisPcDrivers;
                own.SetBounds(rx, yr, cw, 22);
                own.CheckedChanged += delegate { thisPcDrivers = own.Checked; driversScanned = null; Judge(); };
                body.Controls.Add(own);
                yr += 26;
                driverList = new CheckedListBox();
                driverList.CheckOnClick = true;
                driverList.IntegralHeight = false;
                driverList.HorizontalScrollbar = true;
                driverList.SetBounds(rx, yr, cw, 110);
                driverList.ItemCheck += delegate(object sender, ItemCheckEventArgs e)
                {
                    if (fillingDrivers || e.Index >= driversFound.Count) { return; }
                    string path = driversFound[e.Index].Path;
                    driversPicked.Remove(path);
                    if (e.NewValue == CheckState.Checked) { driversPicked.Add(path); }
                    BeginInvoke((MethodInvoker)delegate { Judge(); });
                };
                body.Controls.Add(driverList);
                yr += 114;
                driversScanned = null;
            }

            y = Math.Max(yl, yr) + 8;
            verdict = new VerdictPanel();
            verdict.Font = Font;
            verdict.SetBounds(0, y, w, 60);
            body.Controls.Add(verdict);
            verdict.Resize += delegate { foreach (Control c in body.Controls) { if (c.Tag as string == "foot") { c.Top = verdict.Bottom + Theme.S(4); } } };
            Label under = new Label();
            under.Tag = "foot";
            under.SetBounds(0, y + 64, 10, 10);
            body.Controls.Add(under);
            Judge();
            return verdict.Bottom + 4;
        }

        /// <summary>Why this disk cannot be picked for this job in this column ("" when it can).</summary>
        string BlockedFor(DiskInfo d, bool asTarget)
        {
            if (asTarget)
            {
                string why = Plan.WhyNotATarget(d);
                if (why != "") { return d.IsWindowsDisk ? why + " It can never be wiped." : why + " It cannot be the destination."; }
                return job == Job.Clone && d.Number == sourceNumber ? "This is the disk being copied." : "";
            }
            if ((job == Job.FixBoot || job == Job.NewPc) && d.IsWindowsDisk) { return "Windows is running from this disk. Plug the disk to fix into another PC."; }
            if (job == Job.Rescue && d.IsWindowsDisk) { return "Windows is running from this disk. Plug the failing disk into another PC."; }
            if (job == Job.Convert && d.Style == "GPT") { return "This disk is already GPT."; }
            return "";
        }

        int AddCards(int x, int y, int w, bool asTarget)
        {
            bool compact = Compact;
            foreach (DiskInfo d in disks)
            {
                DiskCard card = new DiskCard(d, asTarget, compact);
                card.SetBounds(x, y, w, card.Height);
                DiskInfo disk = d;
                card.Chosen += delegate
                {
                    if (asTarget) { targetNumber = disk.Number; }
                    else
                    {
                        sourceNumber = disk.Number;
                        if (job == Job.Clone && targetNumber == disk.Number) { targetNumber = -1; }
                    }
                    SyncCards();
                    Judge();
                };
                cards.Add(card);
                body.Controls.Add(card);
                y += card.Height + 6;
            }
            if (disks.Count == 0) { y = AddWrapped(x, y, w, "No disks were found. If the disk is on a RAID or unusual controller, use \"Load a driver\" on the left.", Theme.Bad); }
            SyncCards();
            return y;
        }

        /// <summary>Bring every card up to date with what is picked, what is blocked and the health answers so far.</summary>
        void SyncCards()
        {
            foreach (DiskCard card in cards)
            {
                string blocked = BlockedFor(card.Disk, card.AsTarget);
                HealthVerdict v;
                lock (health) { health.TryGetValue(card.Disk.Number, out v); }
                card.Sync(blocked == "" && (card.AsTarget ? targetNumber : sourceNumber) == card.Disk.Number, blocked, v);
            }
            DiskInfo target = Pick(targetNumber);
            confirmLabel.Text = target == null ? "" : "Disk " + target.Number + " (" + DiskTools.Text.Bytes(target.Size) + ", serial " + (target.Serial == "" ? "not reported" : target.Serial) + ") will be wiped.";
        }

        delegate void Chose(int index);

        int AddChoice(int x, int y, int w, string label, string[] items, int selected, Chose chose)
        {
            Label ask = new Label();
            ask.Text = label + ":";
            ask.ForeColor = Theme.Ink;
            ask.SetBounds(x, y + 4, 138, 20);
            ComboBox pick = new ComboBox();
            pick.DropDownStyle = ComboBoxStyle.DropDownList;
            pick.Items.AddRange(items);
            pick.SelectedIndex = selected;
            pick.SetBounds(x + 140, y, Math.Max(120, w - 140), 24);
            pick.SelectedIndexChanged += delegate { chose(pick.SelectedIndex); };
            body.Controls.Add(ask);
            body.Controls.Add(pick);
            return y + 30;
        }

        int AddFolder(int x, int y, int w, string browseTitle)
        {
            folderBox = new TextBox();
            folderBox.Text = folder;
            folderBox.SetBounds(x, y, w - 98, 24);
            folderBox.TextChanged += delegate { folder = folderBox.Text.Trim(); allowed = false; UpdateNext(); judgeSoon.Stop(); judgeSoon.Start(); };
            Button browse = new Button();
            browse.Text = "Browse";
            browse.FlatStyle = FlatStyle.System;
            browse.SetBounds(x + w - 90, y - 1, 90, 26);
            TextBox box = folderBox;
            browse.Click += delegate
            {
                using (FolderBrowserDialog pick = new FolderBrowserDialog())
                {
                    pick.Description = browseTitle;
                    pick.ShowNewFolderButton = job != Job.RestoreImage && job != Job.NewPc;
                    if (pick.ShowDialog(this) == DialogResult.OK) { box.Text = pick.SelectedPath; }
                }
            };
            body.Controls.Add(folderBox);
            body.Controls.Add(browse);
            return y + 32;
        }

        /// <summary>Show what the rules say about what has been picked.</summary>
        void Judge()
        {
            if (verdict == null) { return; }
            allowed = false;
            DiskInfo source = Pick(sourceNumber), target = Pick(targetNumber);
            string waiting = job == Job.Clone ? (source == null || target == null ? "Pick both disks to see whether the clone can run." : "")
                : job == Job.SaveImage ? (source == null || folder == "" ? "Pick the disk and the folder to see whether the image can be saved." : "")
                : job == Job.Rescue ? (source == null || folder == "" ? "Pick the failing disk and the folder to see whether the rescue can run." : "")
                : Repairing ? (source == null ? "Pick the disk to see whether this can run." : "")
                : (target == null || folder == "" ? "Pick the image folder and the disk to see whether it can be restored." : "");
            if (waiting != "")
            {
                verdict.Waiting(waiting);
                UpdateNext();
                return;
            }
            Verdict v;
            string about = "";
            try
            {
                if (job == Job.Clone) { v = DiskTools.Clone.Check(source, target); }
                else if (job == Job.SaveImage) { v = DiskTools.Clone.CheckImage(source, folder, disks, compression); }
                else if (job == Job.Rescue) { v = DiskTools.Clone.CheckRescue(source, folder, disks); }
                else if (job == Job.Convert) { v = DiskTools.Clone.CheckConvert(source); }
                else if (Repairing)
                {
                    v = DiskTools.Clone.CheckRepair(source, job == Job.FixBoot ? "Fix Windows start-up" : "Prepare Windows for a different PC");
                    if (job == Job.NewPc)
                    {
                        string key = folder + "|" + thisPcDrivers;
                        List<ControllerInfo> ignored; List<DriverInfo> found;
                        Verdict dv = DiskTools.Clone.CheckDrivers(folder, thisPcDrivers, driversScanned == key ? driversPicked : null, out ignored, out found);
                        if (driversScanned != key)
                        {
                            // A new folder (or the tick changed): list what is in it, with the matching drivers ticked.
                            driversScanned = key;
                            driversFound = found;
                            driversPicked.Clear();
                            foreach (DriverInfo d in found) { if (d.IsMatch) { driversPicked.Add(d.Path); } }
                            if (driverList != null)
                            {
                                fillingDrivers = true;
                                driverList.Items.Clear();
                                foreach (DriverInfo d in found)
                                {
                                    driverList.Items.Add(d.File + (d.Provider != "" ? "  ·  " + d.Provider : "") + (d.Version != "" ? "  ·  " + d.Version : "") + "  ·  "
                                        + (d.IsMatch ? "FOR " + d.Matches + " (" + d.MatchedId + (d.GeneralMatch ? ", general match" : "") + ")" : "not for a controller in this PC"), d.IsMatch);
                                }
                                fillingDrivers = false;
                            }
                            dv = DiskTools.Clone.CheckDrivers(folder, thisPcDrivers, folder == "" ? null : driversPicked, out ignored, out found);
                        }
                        v.Refusals.AddRange(dv.Refusals); v.Warnings.AddRange(dv.Warnings); v.Notes.AddRange(dv.Notes);
                    }
                }
                else
                {
                    ImageInfo image = DiskTools.Clone.ReadImage(folder);
                    about = "Image of " + image.Computer + ", made " + image.Made.Replace('T', ' ') + " (" + image.DiskModel + ", " + DiskTools.Text.Bytes(image.WindowsUsed) + " in use).\n";
                    v = DiskTools.Clone.CheckRestore(folder, target, disks);
                }
            }
            catch (Exception e)
            {
                v = new Verdict();
                v.Refusals.Add(e.Message);
            }
            allowed = v.Allowed;
            verdict.Set(about, v);
            SyncCards();
            UpdateNext();
        }


        void UpdateNext()
        {
            if (step == 2) { next.Text = "Running"; next.Enabled = false; PaintNext(); return; }
            if (step == 3) { next.Text = "Close"; next.Enabled = true; PaintNext(); return; }
            if (job == Job.BitLocker) { next.Text = "Read again"; next.Enabled = true; PaintNext(); return; }
            next.Text = job == Job.Clone ? "Start the clone" : job == Job.SaveImage ? "Save the image" : job == Job.Rescue ? "Start the rescue" : job == Job.FixBoot ? "Fix the start-up" : job == Job.NewPc ? "Prepare it" : job == Job.Convert ? "Convert to GPT" : "Restore the image";
            DiskInfo target = Pick(targetNumber);
            next.Enabled = allowed && (!NeedsTarget || target != null);
            PaintNext();
        }

        void Forward()
        {
            if (step == 3) { Close(); return; }
            if (step != 1) { return; }
            if (job == Job.BitLocker) { bitLockerSaid = ""; LoadDisks(); Show(1); return; }
            DiskInfo source = Pick(sourceNumber), target = Pick(targetNumber);
            if (!allowed) { return; }
            // The engine still checks the serial it is given against the disk: hand it the picked disk's own.
            string typed = target == null ? "" : target.SerialTail();
            string ask = job == Job.Clone ? "Everything on Disk " + target.Number + " (" + target.Model + ", serial " + target.Serial + ") will be wiped and replaced with a copy of Disk " + source.Number + ".\n\nClose any accounting or database program first.\n\nStart now?"
                : job == Job.SaveImage ? "Disk " + source.Number + " will be saved into\n" + folder + "\n\nClose any accounting or database program first.\n\nStart now?"
                : job == Job.FixBoot ? "The start-up files and boot menu on Disk " + source.Number + " (" + source.Model + ", serial " + source.Serial + ") will be deleted and built again from the Windows on it.\n\nThe old boot menu is kept in a backup folder on this PC.\n\nStart now?"
                : job == Job.NewPc ? "The Windows on Disk " + source.Number + " (" + source.Model + ", serial " + source.Serial + ") will have its disk-controller drivers switched on" + (folder != "" ? " and the drivers in\n" + folder + "\nadded" : "") + ".\n\nStart now?"
                : job == Job.Convert ? "Disk " + source.Number + " (" + source.Model + ", serial " + source.Serial + ") will be converted from MBR to GPT where it stands. The files are kept, but there is NO undo.\n\nAfterwards it only starts a PC set to UEFI.\n\nStart now?"
                : job == Job.Rescue ? "Disk " + source.Number + " (" + source.Model + ", serial " + source.Serial + ") will be copied into\n" + folder + "\n\nIt is only read. Close any window that has this disk open.\n\nStart now?"
                : "Everything on Disk " + target.Number + " (" + target.Model + ", serial " + target.Serial + ") will be wiped and replaced with the image in\n" + folder + "\n\nStart now?";
            if (NeedsTarget || job == Job.Convert)
            {
                // A job that wipes a disk, or cannot be undone: the person types yes, then presses OK.
                using (ConfirmForm sure = new ConfirmForm(Text, ask.Replace("\n\nStart now?", ""))) { if (sure.ShowDialog(this) != DialogResult.OK) { return; } }
            }
            else if (MessageBox.Show(this, ask, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) { return; }
            running = new Status();
            try
            {
                string own = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DiskTools");
                System.IO.Directory.CreateDirectory(own);
                running.SaveTo(System.IO.Path.Combine(own, "status.json"));
            }
            catch (Exception) { }
            busy = true;
            logShown = 0;
            int from = source == null ? -1 : source.Number, to = target == null ? -1 : target.Number;
            Job doing = job;
            string where = folder, how = layout, squeeze = compression;
            bool ownDrivers = thisPcDrivers;
            List<string> picked = new List<string>(driversPicked);
            System.Threading.Thread worker = new System.Threading.Thread(delegate()
            {
                Clone engine = new Clone(running);
                engine.Layout = how;
                engine.Compression = squeeze;
                rescuing = doing == Job.Rescue ? engine : null;
                if (doing == Job.Rescue) { engine.StartRescue(from, where); }
                else if (doing == Job.FixBoot) { engine.StartFixBoot(from); }
                else if (doing == Job.NewPc) { engine.StartNewPc(from, where, ownDrivers, where == "" ? null : picked); }
                else if (doing == Job.Convert) { engine.StartConvert(from); }
                else if (doing == Job.Clone) { engine.Start(from, to, typed); }
                else if (doing == Job.SaveImage) { engine.StartSave(from, where); }
                else { engine.StartRestore(where, to, typed); }
            });
            worker.IsBackground = true;
            worker.Start();
            Show(2);
            ticker.Start();
        }

        int RunStep(int y)
        {
            heading.Text = job == Job.Clone ? "Cloning" : job == Job.SaveImage ? "Saving the image" : job == Job.Rescue ? "Rescuing the disk" : job == Job.FixBoot ? "Fixing the start-up" : job == Job.NewPc ? "Preparing Windows for a different PC" : job == Job.Convert ? "Converting to GPT" : "Restoring the image";
            sub.Text = job == Job.RestoreImage || Repairing ? "Leave the PC alone until this finishes."
                : job == Job.Rescue ? "The old disk is only read. Stop is safe at any time: start again with the same folder and it carries on."
                : "Leave the PC alone until this finishes. The old disk is only read.";
            int w = Width0;
            phaseLabel = new Label();
            phaseLabel.Font = Theme.F("Segoe UI Semibold", 11.5f, FontStyle.Regular);
            phaseLabel.ForeColor = Theme.Ink;
            phaseLabel.UseMnemonic = false;
            phaseLabel.SetBounds(0, y + 4, w, 26);
            phaseLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            body.Controls.Add(phaseLabel);
            y += 36;
            bar = new ProgressBar();
            bar.SetBounds(0, y, w, 26);
            bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            body.Controls.Add(bar);
            y += 32;
            paceLabel = new Label();
            paceLabel.ForeColor = Theme.Muted;
            paceLabel.Font = Theme.F("Segoe UI", 9.5f, FontStyle.Regular);
            paceLabel.SetBounds(0, y, w, 22);
            paceLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            body.Controls.Add(paceLabel);
            y += 28;
            y = AddCaption(0, y, w, "WHAT IS HAPPENING");
            logBox = new TextBox();
            logBox.Multiline = true;
            logBox.ReadOnly = true;
            logBox.ScrollBars = ScrollBars.Vertical;
            logBox.Font = Theme.F("Consolas", 8.5f, FontStyle.Regular);
            logBox.BackColor = Color.White;
            logBox.SetBounds(0, y, w, Math.Max(120, body.ClientSize.Height - y - 20));
            logBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            body.Controls.Add(logBox);
            return y + logBox.Height + 4;
        }

        /// <summary>Bring the progress screen up to date with the job, and move on when it ends.</summary>
        void Follow()
        {
            if (running == null || bar == null) { return; }
            phaseLabel.Text = running.Phase;
            bar.Value = Math.Max(0, Math.Min(100, running.Percent));
            int left = running.SecondsLeft;
            paceLabel.Text = running.Percent + "%"
                + (running.MbPerSecond > 0 ? " · " + running.MbPerSecond.ToString("0") + " MB a second" : "")
                + (left > 90 ? " · about " + (left + 59) / 60 + " minutes left" : left > 0 ? " · about a minute left" : "")
                + (running.ToRescue > 0 ? " · copied " + DiskTools.Text.Bytes(running.Rescued) + " of " + DiskTools.Text.Bytes(running.ToRescue) + " · unreadable " + DiskTools.Text.Bytes(running.Unreadable) + (running.Dropouts > 0 ? " · dropped out " + running.Dropouts + "×" : "") : "");
            string[] lines;
            lock (running.Log) { lines = running.Log.ToArray(); }
            if (lines.Length != logShown)
            {
                logShown = lines.Length;
                logBox.Lines = lines;
                logBox.SelectionStart = logBox.TextLength;
                logBox.ScrollToCaret();
            }
            if (running.State != "running")
            {
                ticker.Stop();
                busy = false;
                Show(3);
                LoadDisks();
            }
        }

        int ReportStep(int y)
        {
            bool ok = running != null && running.State == "done";
            string name = job == Job.Clone ? "clone" : job == Job.SaveImage ? "image" : job == Job.Rescue ? "rescue" : Repairing ? "job" : "restore";
            heading.Text = ok ? (job == Job.Clone ? "Clone finished" : job == Job.SaveImage ? "Image saved" : job == Job.Rescue || Repairing ? running.Phase : "Image restored") : "The " + name + " stopped";
            sub.Text = ok ? (Repairing ? "What was done is listed below." : job == Job.Rescue ? "The old disk was only read. What was copied is listed below." : job == Job.Clone ? "Shut down, swap the disks and start the PC from the new one." : job == Job.SaveImage ? "The image folder is listed below. Nothing on the disk was changed." : "Fit the disk and start the PC from it.")
                : Repairing ? (running != null && running.TargetChanged ? "The disk may be part changed. Read the message, then run it again or clone to a new disk." : "Nothing was changed.")
                : running != null && running.TargetChanged ? "The disk being written is not usable as it is. Nothing else was changed."
                : job == Job.SaveImage ? "Nothing on the disk was changed. A part-made image folder may be left behind; delete it."
                : job == Job.Rescue ? "The old disk was only read. What was copied so far is kept; start again with the same folder to carry on." : "Nothing was changed on either disk.";
            if (running == null) { return y; }
            int w = Width0;
            Panel box = new Panel();
            box.BackColor = Color.White;
            box.SetBounds(0, y, w, 10);
            Color stripe = ok ? Theme.Good : Theme.Bad;
            box.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen pen = new Pen(Theme.Line)) { e.Graphics.DrawRectangle(pen, 0, 0, box.Width - 1, box.Height - 1); }
                using (SolidBrush b = new SolidBrush(stripe)) { e.Graphics.FillRectangle(b, 0, 0, 5, box.Height); }
            };
            int by = 10;
            if (!ok) { by = AddWrapped(box, 18, by, w - 32, running.Message, Theme.Bad); }
            foreach (string line in running.Report) { by = AddWrapped(box, 18, by, w - 32, line, Theme.Ink); }
            box.Height = by + 8;
            body.Controls.Add(box);
            y += box.Height + 10;
            y = AddCaption(0, y, w, "WHAT HAPPENED");
            TextBox log = new TextBox();
            log.Multiline = true;
            log.ReadOnly = true;
            log.ScrollBars = ScrollBars.Vertical;
            log.Font = Theme.F("Consolas", 8.5f, FontStyle.Regular);
            log.BackColor = Color.White;
            lock (running.Log) { log.Lines = running.Log.ToArray(); }
            log.TabStop = false;
            log.Select(0, 0);
            log.SetBounds(0, y, w, Math.Max(150, body.ClientSize.Height - y - 20));
            body.Controls.Add(log);
            return y + log.Height + 4;
        }

        int AddWrapped(int x, int y, int w, string text, Color colour) { return AddWrapped(body, x, y, w, text, colour); }

        int AddWrapped(Control parent, int x, int y, int w, string text, Color colour)
        {
            Label l = new Label();
            l.UseMnemonic = false;      // show "&" as it is (hardware IDs are full of them)
            l.Font = Font;
            l.Text = text;
            l.ForeColor = colour;
            l.BackColor = parent.BackColor;
            // Ask the label itself how tall the wrapped text is: TextRenderer measured it at twice the height on a real screen.
            int height = Math.Max(17, Theme.TextHeight(l, w));
            l.SetBounds(x, y, w, height);
            parent.Controls.Add(l);
            return y + height + 4;
        }

        int AddCaption(int x, int y, int w, string text)
        {
            Label l = new Label();
            l.UseMnemonic = false;
            l.Text = text;
            l.Font = Theme.F("Segoe UI", 8f, FontStyle.Bold);
            l.ForeColor = Theme.Muted;
            l.SetBounds(x, y, w, 18);
            body.Controls.Add(l);
            return y + 22;
        }
    }
}
