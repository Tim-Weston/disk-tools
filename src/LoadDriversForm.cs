using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace DiskTools
{
    /// <summary>
    /// Load a storage driver into the Windows that is running now (RAID, Intel RST/VMD, some NVMe and SAS cards),
    /// so a disk Windows could not see shows up. Lists this PC's disk controllers, reads the hardware IDs out of
    /// every .inf in a folder, ticks the ones that match, installs the ticked ones and asks Windows to look for
    /// new hardware. The main window then reads the disks again.
    /// </summary>
    class LoadDriversForm : Form
    {
        public bool Loaded;
        public string Summary = "";

        List<ControllerInfo> controllers = new List<ControllerInfo>();
        readonly List<DriverInfo> shown = new List<DriverInfo>();
        List<DriverInfo> found = new List<DriverInfo>();
        readonly ListBox controllerList = new ListBox();
        readonly TextBox folderBox = new TextBox();
        readonly CheckBox onlyMatching = new CheckBox();
        readonly CheckedListBox driverList = new CheckedListBox();
        readonly Button load = new Button();
        readonly Label note = new Label();

        static bool InWinPe
        {
            get { try { using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT")) { return k != null; } } catch (Exception) { return false; } }
        }

        public LoadDriversForm()
        {
            Text = "Load a storage driver";
            Font = Theme.F("Segoe UI", 9f, FontStyle.Regular);
            BackColor = Theme.Page;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(Math.Min(760, Theme.D(area.Width) - 20), Math.Min(560, Theme.D(area.Height) - 40));
            int w = ClientSize.Width - 28, y = 12;

            Label intro = new Label();
            intro.Text = "A disk on a RAID, Intel RST / VMD, SAS or unusual NVMe controller does not show until Windows has that controller's driver. "
                + "Get the driver from the PC or controller maker, unpack it, and pick its folder here. The driver is installed into the Windows running now"
                + (InWinPe ? " (this recovery environment; it is gone after a restart)." : ".");
            intro.ForeColor = Theme.Ink;
            intro.SetBounds(14, y, w, 50);
            Controls.Add(intro);
            y += 54;

            y = Caption("DISK CONTROLLERS IN THIS PC", y);
            controllerList.SetBounds(14, y, w, 82);
            controllerList.IntegralHeight = false;
            controllerList.HorizontalScrollbar = true;
            controllerList.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(controllerList);
            y += 90;

            y = Caption("FOLDER HOLDING THE DRIVER (ITS .INF FILES; SUB-FOLDERS ARE SEARCHED)", y);
            folderBox.SetBounds(14, y, w - 196, 24);
            folderBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            folderBox.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Scan(); } };
            Button browse = new Button();
            browse.Text = "Browse";
            browse.FlatStyle = FlatStyle.System;
            browse.SetBounds(14 + w - 190, y - 1, 90, 26);
            browse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            browse.Click += delegate
            {
                using (FolderBrowserDialog pick = new FolderBrowserDialog())
                {
                    pick.Description = "Pick the folder holding the driver's .inf files.";
                    pick.ShowNewFolderButton = false;
                    if (pick.ShowDialog(this) == DialogResult.OK) { folderBox.Text = pick.SelectedPath; Scan(); }
                }
            };
            Button scan = new Button();
            scan.Text = "Search it";
            scan.FlatStyle = FlatStyle.System;
            scan.SetBounds(14 + w - 94, y - 1, 94, 26);
            scan.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            scan.Click += delegate { Scan(); };
            Controls.Add(folderBox); Controls.Add(browse); Controls.Add(scan);
            y += 32;

            onlyMatching.Text = "Only show drivers made for a controller in this PC";
            onlyMatching.Checked = true;
            onlyMatching.SetBounds(14, y, w, 22);
            onlyMatching.CheckedChanged += delegate { Fill(); };
            Controls.Add(onlyMatching);
            y += 26;

            y = Caption("DRIVERS FOUND (TICK THE ONES TO LOAD)", y);
            driverList.CheckOnClick = true;
            driverList.IntegralHeight = false;
            driverList.HorizontalScrollbar = true;
            driverList.SetBounds(14, y, w, ClientSize.Height - y - 96);
            driverList.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            driverList.ItemCheck += delegate { BeginInvoke((MethodInvoker)delegate { load.Enabled = driverList.CheckedIndices.Count > 0; }); };
            Controls.Add(driverList);

            note.SetBounds(14, ClientSize.Height - 90, w, 38);
            note.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            note.ForeColor = Theme.Muted;
            note.UseMnemonic = false;
            note.Text = "Pick a folder to see the drivers in it.";
            Controls.Add(note);

            load.Text = "Load the ticked drivers and look for disks";
            load.Enabled = false;
            load.SetBounds(ClientSize.Width - 14 - 290 - 100, ClientSize.Height - 44, 290, 32);
            load.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            load.FlatStyle = FlatStyle.System;
            load.Click += delegate { LoadNow(); };
            Button close = new Button();
            close.Text = "Close";
            close.SetBounds(ClientSize.Width - 14 - 92, ClientSize.Height - 44, 92, 32);
            close.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            close.FlatStyle = FlatStyle.System;
            close.Click += delegate { Close(); };
            CancelButton = close;
            Controls.Add(load); Controls.Add(close);

            Theme.Up(this);
            ReadControllers();
        }

        int Caption(string text, int y)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = Theme.F("Segoe UI", 8f, FontStyle.Bold);
            l.ForeColor = Theme.Muted;
            l.SetBounds(14, y, ClientSize.Width - 28, 18);
            Controls.Add(l);
            return y + 20;
        }

        void ReadControllers()
        {
            try { controllers = Drivers.Controllers(); } catch (Exception) { controllers = new List<ControllerInfo>(); }
            controllerList.Items.Clear();
            foreach (ControllerInfo c in controllers)
            {
                controllerList.Items.Add((c.HasDriver ? "Has a driver    " : "NO DRIVER    ") + c.Name + "   ·   " + c.Id + (c.HasDriver && c.Inf != "" ? "   ·   " + c.Inf : ""));
            }
            if (controllers.Count == 0) { controllerList.Items.Add("None found."); }
        }

        void Scan()
        {
            string folder = folderBox.Text.Trim();
            if (folder == "" || !Directory.Exists(folder)) { note.ForeColor = Theme.Bad; note.Text = "That folder does not exist."; return; }
            Cursor = Cursors.WaitCursor;
            try { found = Drivers.Scan(folder, controllers); } finally { Cursor = Cursors.Default; }
            Fill();
        }

        void Fill()
        {
            driverList.Items.Clear();
            shown.Clear();
            int matching = 0;
            foreach (DriverInfo d in found)
            {
                if (d.IsMatch) { matching++; }
                if (onlyMatching.Checked && !d.IsMatch) { continue; }
                shown.Add(d);
                driverList.Items.Add(d.File + (d.Provider != "" ? "   ·   " + d.Provider : "") + (d.Version != "" ? "   ·   " + d.Version : "") + (d.Class != "" ? "   ·   " + d.Class : "") + "   ·   "
                    + (d.IsMatch ? "FOR " + d.Matches + (d.GeneralMatch ? " (general match)" : "") : "not for a controller in this PC"), d.IsMatch);
            }
            load.Enabled = driverList.CheckedIndices.Count > 0;
            note.ForeColor = found.Count > 0 && matching == 0 ? Theme.Amber : Theme.Muted;
            note.Text = found.Count == 0 ? (folderBox.Text.Trim() == "" ? "Pick a folder to see the drivers in it." : "No driver (.inf) files were found in that folder.")
                : matching == 0 ? found.Count + (found.Count == 1 ? " driver file" : " driver files") + " found, none made for a controller in this PC. Untick the box above to see them all; loading one that does not match does nothing useful."
                : found.Count + (found.Count == 1 ? " driver file" : " driver files") + " found, " + matching + " for a controller in this PC (ticked).";
        }

        void LoadNow()
        {
            List<DriverInfo> picked = new List<DriverInfo>();
            foreach (int i in driverList.CheckedIndices) { if (i < shown.Count) { picked.Add(shown[i]); } }
            if (picked.Count == 0) { return; }
            if (MessageBox.Show(this, picked.Count + (picked.Count == 1 ? " driver" : " drivers") + " will be installed into the Windows running on this PC now, then Windows is asked to look for new hardware.\n\nLoad now?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) { return; }
            Cursor = Cursors.WaitCursor;
            Enabled = false;
            int ok = 0;
            bool restart = false;
            List<string> failed = new List<string>();
            try
            {
                bool pe = InWinPe;
                string system = Environment.SystemDirectory;
                foreach (DriverInfo d in picked)
                {
                    Ran ran = pe && File.Exists(Path.Combine(system, "drvload.exe"))
                        ? Run.Tool(Path.Combine(system, "drvload.exe"), "\"" + d.Path + "\"", null)
                        : Run.Tool(Path.Combine(system, "pnputil.exe"), "/add-driver \"" + d.Path + "\" /install", null);
                    // pnputil: 0 = installed, 259 = added but no device needed it, 3010 = installed and wants a restart.
                    if (ran.Code == 0 || ran.Code == 259 || ran.Code == 3010) { ok++; restart |= ran.Code == 3010; }
                    else { failed.Add(d.File + ": " + Run.Tail(ran.Output, 200)); }
                }
                if (ok > 0)
                {
                    try { Run.Tool(Path.Combine(system, "pnputil.exe"), "/scan-devices", null); } catch (Exception) { }
                    System.Threading.Thread.Sleep(5000);
                }
            }
            catch (Exception e) { failed.Add(e.Message); }
            finally { Enabled = true; Cursor = Cursors.Default; }
            Loaded = ok > 0;
            Summary = ok + (ok == 1 ? " driver loaded." : " drivers loaded.") + (restart ? " Windows says a restart is needed before it is used." : "")
                + (failed.Count > 0 ? "\n\nNot loaded:\n" + string.Join("\n", failed.ToArray()) : "");
            if (failed.Count > 0 && ok == 0)
            {
                note.ForeColor = Theme.Bad;
                note.Text = "Windows would not load it: " + failed[0];
                ReadControllers();
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
