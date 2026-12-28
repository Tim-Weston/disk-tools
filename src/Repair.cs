using System;
using System.Collections.Generic;
using System.IO;
using System.Management;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace DiskTools
{
    /// <summary>
    /// Two repairs for a Windows that will not start, done to a disk Windows is NOT running from (a disk plugged into
    /// another PC, a fresh clone, or the PC's own disk when the PC was started from a recovery stick):
    ///   Fix boot  - throw away the start-up files and the boot menu (BCD) and build them again from the Windows on the disk.
    ///   New PC    - get a Windows ready to start on different hardware: switch on Windows' own disk-controller drivers,
    ///               add drivers from a folder, and copy in the disk-controller drivers of the PC this is running on.
    /// Only Windows' own tools are used: bcdboot, DISM, pnputil, reg.
    /// </summary>
    public partial class Clone
    {
        public static Verdict CheckRepair(DiskInfo disk, string job) { return Plan.Repair(disk, job); }

        public bool StartFixBoot(int diskNumber)
        {
            status.Job = "fixboot";
            return Guarded(delegate() { FixBoot(diskNumber); }, "Start-up files rebuilt. Fit the disk and start the PC from it.");
        }

        public bool StartNewPc(int diskNumber, string driverFolder, bool thisPc) { return StartNewPc(diskNumber, driverFolder, thisPc, null); }

        /// <summary>
        /// chosen: the driver files (.inf) the person picked. When thisPc is true every one must be for a disk
        /// controller found in this PC (checked by hardware ID), or nothing is changed. With no list, a folder is
        /// taken whole when the disk is going to some other PC, or only its matching drivers when thisPc is true.
        /// </summary>
        public bool StartNewPc(int diskNumber, string driverFolder, bool thisPc, List<string> chosen)
        {
            status.Job = "newpc";
            return Guarded(delegate() { NewPc(diskNumber, driverFolder, thisPc, chosen); }, "Windows on the disk is ready for the other PC.");
        }

        /// <summary>What the person should see before choosing: this PC's controllers and what each driver in the folder is for.</summary>
        public static Verdict CheckDrivers(string driverFolder, bool thisPc, List<string> chosen, out List<ControllerInfo> controllers, out List<DriverInfo> found)
        {
            Verdict v = new Verdict();
            controllers = Drivers.Controllers();
            found = new List<DriverInfo>();
            if (string.IsNullOrEmpty(driverFolder)) { return v; }
            if (!Directory.Exists(driverFolder)) { v.Refusals.Add("The driver folder is not there."); return v; }
            found = Drivers.Scan(driverFolder, controllers);
            if (found.Count == 0) { v.Refusals.Add("There are no driver files (.inf) in that folder. Unpack the driver first: a setup .exe or .zip is not enough."); return v; }
            List<DriverInfo> use = new List<DriverInfo>();
            foreach (DriverInfo d in found)
            {
                bool picked = chosen == null ? (!thisPc || d.IsMatch) : chosen.Exists(delegate(string c) { return string.Equals(c, d.Path, StringComparison.OrdinalIgnoreCase); });
                if (picked) { use.Add(d); }
            }
            if (thisPc)
            {
                foreach (DriverInfo d in use)
                {
                    if (!d.IsMatch) { v.Refusals.Add(d.File + " is not for any disk controller in this PC (none of its hardware IDs match). Untick it, or untick \"this is the new PC\" if the disk is going to another PC."); }
                    else if (d.GeneralMatch) { v.Warnings.Add(d.File + " only matches " + d.Matches + " by a general ID (" + d.MatchedId + "), not by the controller's own ID. It may not be the right driver."); }
                    else { v.Notes.Add(d.File + " is for " + d.Matches + " (" + d.MatchedId + ")."); }
                }
                if (use.Count == 0)
                {
                    List<string> ids = new List<string>();
                    foreach (ControllerInfo c in controllers) { ids.Add(c.Name + " = " + c.Id); }
                    v.Refusals.Add("None of the " + found.Count + " drivers in that folder is for a disk controller in this PC. The controllers are: " + string.Join("; ", ids.ToArray()) + ".");
                }
            }
            else if (use.Count == 0) { v.Refusals.Add("No driver is ticked."); }
            else { v.Notes.Add(use.Count + " driver" + (use.Count == 1 ? "" : "s") + " will be added. They cannot be checked against the other PC's controllers from here."); }
            return v;
        }

        public static Verdict CheckConvert(DiskInfo disk) { return Plan.Convert(disk); }

        /// <summary>Convert an MBR disk to GPT where it stands, with Windows' own mbr2gpt (it checks the disk first and changes nothing if the check fails).</summary>
        public bool StartConvert(int diskNumber)
        {
            status.Job = "convert";
            return Guarded(delegate()
            {
                status.Step("Looking at the disk", 5);
                DiskInfo disk = Disks.List().Find(delegate(DiskInfo d) { return d.Number == diskNumber; });
                if (disk == null) { throw new InvalidOperationException("There is no disk " + diskNumber + "."); }
                Verdict verdict = CheckConvert(disk);
                if (!verdict.Allowed) { throw new InvalidOperationException(string.Join(" ", verdict.Refusals.ToArray())); }
                string tool = Environment.SystemDirectory + @"\mbr2gpt.exe";
                if (!File.Exists(tool)) { throw new InvalidOperationException("This Windows has no mbr2gpt.exe (it came with Windows 10 version 1703). Clone to a new disk as GPT instead."); }
                string which = "/disk:" + disk.Number + " /allowFullOS";
                status.Step("Asking Windows whether this disk can be converted", 20);
                Ran check = Run.Tool(tool, "/validate " + which, status);
                if (!check.Ok) { throw new InvalidOperationException("Windows says this disk cannot be converted where it stands (nothing was changed): " + Run.Tail(check.Output, 400) + " Clone to a new disk as GPT instead."); }
                // The small active "System Reserved" partition is not used after the change. Remember where it is so it
                // can be kept out of sight afterwards (seen 24/12/2026: the converted Windows showed it as drive D:).
                PartInfo oldStart = disk.Parts.Find(delegate(PartInfo x) { return x.IsActive && x.Size <= 1024L * 1024 * 1024; });
                status.TargetChanged = true;
                status.Step("Converting Disk " + disk.Number + " to GPT", 50);
                Ran convert = Run.Tool(tool, "/convert " + which, status);
                if (!convert.Ok) { throw new InvalidOperationException("mbr2gpt stopped (" + convert.Code + "): " + Run.Tail(convert.Output, 500)); }
                if (oldStart != null)
                {
                    try
                    {
                        DiskInfo after = Disks.List().Find(delegate(DiskInfo d) { return d.Number == diskNumber; });
                        PartInfo left = after == null ? null : after.Parts.Find(delegate(PartInfo x) { return x.Offset == oldStart.Offset && x.Size == oldStart.Size; });
                        if (left != null)
                        {
                            Run.Diskpart("select disk " + disk.Number + "\r\nselect partition " + left.Number + "\r\nremove all noerr\r\ngpt attributes=0x8000000000000000\r\n", status);
                            status.Report.Add("The old BIOS start-up partition (" + Text.Bytes(left.Size) + ") is no longer used. It is left in place and hidden so Windows does not give it a drive letter.");
                        }
                    }
                    catch (Exception e) { status.Note("The old start-up partition could not be hidden (it may show as an extra drive letter): " + e.Message); }
                }
                status.Report.Add("Disk " + disk.Number + " (" + disk.Model + ", serial " + disk.Serial + ") is now GPT with an EFI start-up partition. The files were kept.");
                status.Report.Add("Switch the PC's firmware from Legacy/CSM to UEFI before starting it from this disk, or it will say there is no operating system.");
                status.Report.Add("After the first start, turn the recovery tools on again: reagentc /enable (as administrator).");
            }, "Disk converted to GPT. Set the PC's firmware to UEFI.");
        }

        /// <summary>The Windows partition on a disk, attached to a folder if it has no drive letter. Root ends in a backslash.</summary>
        PartInfo FindWindows(DiskInfo disk, out string root, out bool mounted)
        {
            mounted = false;
            foreach (PartInfo p in disk.Parts)
            {
                if (p.Letter != "" && Directory.Exists(p.Letter + @":\Windows\System32\config")) { root = p.Letter + @":\"; return p; }
            }
            foreach (PartInfo p in disk.Parts)
            {
                if (p.Letter != "" || p.Size < 8L * 1024 * 1024 * 1024 || p.Type == "EFI system" || p.Type == "Reserved" || p.Type == "Recovery" || p.Type == "Extended") { continue; }
                string folder;
                try { folder = Mount(disk.Number, p.Number, "windows"); }
                catch (InvalidOperationException) { continue; }
                if (Directory.Exists(folder + @"Windows\System32\config")) { root = folder; mounted = true; return p; }
                Unmount(folder);
            }
            root = "";
            throw new InvalidOperationException("No Windows installation was found on Disk " + disk.Number + ".");
        }

        DiskInfo RepairDisk(int diskNumber, string job)
        {
            DiskInfo disk = Disks.List().Find(delegate(DiskInfo d) { return d.Number == diskNumber; });
            if (disk == null) { throw new InvalidOperationException("There is no disk " + diskNumber + "."); }
            Verdict verdict = CheckRepair(disk, job);
            if (!verdict.Allowed) { throw new InvalidOperationException(string.Join(" ", verdict.Refusals.ToArray())); }
            return disk;
        }

        void FixBoot(int diskNumber)
        {
            status.Step("Looking at the disk", 5);
            DiskInfo disk = RepairDisk(diskNumber, "Fix boot");
            bool bios = disk.Style == "MBR";
            status.Note(bios ? "MBR disk: start-up files for a PC that starts the BIOS way" : "GPT disk: start-up files for a PC that starts the UEFI way");

            string winRoot; bool mounted;
            PartInfo windows = FindWindows(disk, out winRoot, out mounted);
            PartInfo system = bios
                ? (disk.Parts.Find(delegate(PartInfo p) { return p.IsActive; }) ?? disk.Parts.Find(delegate(PartInfo p) { return p != windows && p.Size < 1024L * 1024 * 1024 && p.Type != "Recovery" && p.Type != "Extended"; }) ?? windows)
                : disk.Parts.Find(delegate(PartInfo p) { return p.Type == "EFI system"; });
            if (system == null) { throw new InvalidOperationException("Disk " + disk.Number + " has no EFI start-up partition. Clone or restore to a new disk instead: that makes one."); }

            List<char> letters = Run.FreeLetters();
            if (letters.Count < 1) { throw new InvalidOperationException("There is no free drive letter to work with."); }
            char letter = letters[0];
            bool lettered = false;
            string sysRoot = system == windows ? winRoot : system.Letter != "" ? system.Letter + @":\" : "";
            try
            {
                status.TargetChanged = true;
                if (sysRoot == "")
                {
                    Run.Diskpart("select disk " + disk.Number + "\r\nselect partition " + system.Number + "\r\nassign letter=" + letter + "\r\n", status);
                    lettered = true;
                    if (!Run.WaitForDrive(letter, 30)) { throw new InvalidOperationException("The start-up partition did not appear."); }
                    sysRoot = letter + @":\";
                }
                if (bios && !system.IsActive)
                {
                    status.Note("The start-up partition was not marked active. Marking it.");
                    Run.Diskpart("select disk " + disk.Number + "\r\nselect partition " + system.Number + "\r\nactive\r\n", status);
                }

                status.Step("Keeping a copy of the old boot menu, then removing the old start-up files", 30);
                string keep = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"DiskTools\boot-backup " + DateTime.Now.ToString("yyyy-MM-dd HHmmss"));
                Directory.CreateDirectory(keep);
                string[] oldMenus = bios ? new string[] { sysRoot + @"Boot\BCD" } : new string[] { sysRoot + @"EFI\Microsoft\Boot\BCD", sysRoot + @"EFI\Microsoft\Recovery\BCD" };
                foreach (string menu in oldMenus)
                {
                    if (!File.Exists(menu)) { status.Note("No boot menu at " + menu); continue; }
                    try { File.Copy(menu, Path.Combine(keep, menu.Substring(3).Replace('\\', '_')), true); status.Note("Old boot menu kept in " + keep); }
                    catch (Exception e) { status.Note("The old boot menu could not be copied (" + e.Message + "). It is damaged or locked; carrying on."); }
                }
                string[] oldFolders = bios ? new string[] { sysRoot + "Boot" } : new string[] { sysRoot + @"EFI\Microsoft", sysRoot + @"EFI\Boot" };
                foreach (string folder in oldFolders) { RemoveTree(folder); }
                if (bios) { RemoveFile(sysRoot + "bootmgr"); RemoveFile(sysRoot + "BOOTNXT"); }

                status.Step("Building the start-up files again", 60);
                Ran boot = Run.Tool(Environment.SystemDirectory + @"\bcdboot.exe", Quote(winRoot + "Windows") + " /s " + sysRoot.Substring(0, 2) + " /f " + (bios ? "BIOS" : "UEFI"), status);
                if (!boot.Ok) { throw new InvalidOperationException("bcdboot failed: " + Run.Tail(boot.Output, 300)); }
                if (bios)
                {
                    Check(sysRoot + @"Boot\BCD", "the boot menu");
                    Check(sysRoot + "bootmgr", "the boot manager");
                }
                else
                {
                    string arch = (Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "").ToUpperInvariant();
                    string fallback = sysRoot + @"EFI\Boot\boot" + (arch == "ARM64" ? "aa64" : arch == "X86" ? "ia32" : "x64") + ".efi";
                    Directory.CreateDirectory(Path.GetDirectoryName(fallback));
                    File.Copy(sysRoot + @"EFI\Microsoft\Boot\bootmgfw.efi", fallback, true);
                    Check(sysRoot + @"EFI\Microsoft\Boot\BCD", "the boot menu");
                    Check(fallback, "the fallback boot file");
                }
                status.Report.Add("Disk " + disk.Number + " (" + disk.Model + ", serial " + disk.Serial + "): start-up files and boot menu rebuilt for " + (bios ? "BIOS" : "UEFI") + " from the Windows on " + windows.Describe() + ".");
                status.Report.Add(Directory.GetFiles(keep).Length > 0 ? "The old boot menu is kept in " + keep + "." : "There was no old boot menu to keep (it was missing).");
                status.Report.Add("After the first start, turn the recovery tools on again: reagentc /enable (as administrator).");
                if (bios) { status.Report.Add("The very first boot code on the disk (in its first sector) is not rewritten by this. If the PC still says no operating system, clone to a new disk instead."); }
            }
            finally
            {
                if (mounted) { Unmount(winRoot); }
                try { if (lettered) { Run.Diskpart("select disk " + disk.Number + "\r\nselect partition " + system.Number + "\r\nremove letter=" + letter + "\r\n", status); } }
                catch (InvalidOperationException e) { status.Note("The start-up partition's letter could not be removed: " + e.Message); }
            }
        }

        void RemoveTree(string folder)
        {
            if (!Directory.Exists(folder)) { return; }
            foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch (Exception) { }
            }
            Directory.Delete(folder, true);
            status.Note("Removed " + folder);
        }

        void RemoveFile(string file)
        {
            if (!File.Exists(file)) { return; }
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
            status.Note("Removed " + file);
        }

        /// <summary>Windows' own disk-controller drivers. A Windows moved to another PC must load the right one at start-up.</summary>
        static readonly string[] StorageServices = { "storahci", "stornvme", "storvsc", "iaStorV", "iaStorAV", "iaStorAVC", "iaStorVD", "pciide", "intelide", "atapi", "msahci", "amdsata", "amdsbs", "LSI_SAS", "LSI_SAS2i", "LSI_SAS3i", "megasas", "megasas2i", "megasas35i", "vhdmp", "viostor", "vioscsi" };

        void NewPc(int diskNumber, string driverFolder, bool thisPc, List<string> chosen)
        {
            status.Step("Looking at the disk", 5);
            DiskInfo disk = RepairDisk(diskNumber, "Prepare for a new PC");
            // The drivers are checked against this PC's controllers before anything on the disk is changed.
            List<ControllerInfo> controllers; List<DriverInfo> found;
            Verdict drivers = CheckDrivers(driverFolder, thisPc, chosen, out controllers, out found);
            if (!drivers.Allowed) { throw new InvalidOperationException(string.Join(" ", drivers.Refusals.ToArray())); }
            foreach (ControllerInfo c in controllers) { status.Note("Controller in this PC: " + c.Name + " [" + c.Id + "]" + (c.HasDriver ? " driver " + c.Inf : " NO DRIVER")); }
            List<DriverInfo> use = new List<DriverInfo>();
            foreach (DriverInfo d in found)
            {
                bool picked = chosen == null ? (!thisPc || d.IsMatch) : chosen.Exists(delegate(string c) { return string.Equals(c, d.Path, StringComparison.OrdinalIgnoreCase); });
                if (picked) { use.Add(d); }
            }
            string winRoot; bool mounted;
            PartInfo windows = FindWindows(disk, out winRoot, out mounted);
            string dism = Environment.SystemDirectory + @"\dism.exe";
            string exported = "";
            try
            {
                status.TargetChanged = true;
                status.Step("Switching on Windows' own disk-controller drivers", 15);
                List<string> switched = BootStartStorage(winRoot);
                status.Report.Add(switched.Count == 0 ? "Windows' own disk-controller drivers were already set to load at start-up." : "Set to load at start-up: " + string.Join(", ", switched.ToArray()) + ".");

                if (thisPc)
                {
                    status.Step("Collecting this PC's disk-controller drivers", 30);
                    exported = Path.Combine(Path.GetTempPath(), "disktools-drivers-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(exported);
                    List<string> names = new List<string>();
                    foreach (ManagementObject d in Disks.Query(@"root\CIMV2", "SELECT DeviceName, InfName, DeviceClass FROM Win32_PnPSignedDriver WHERE DeviceClass='SCSIADAPTER' OR DeviceClass='HDC'"))
                    {
                        string inf = Convert.ToString(d["InfName"]);
                        // oemNN.inf = a driver that was added to this Windows; the others came with Windows and the disk has them too.
                        if (!inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase) || names.Contains(inf.ToLowerInvariant())) { continue; }
                        names.Add(inf.ToLowerInvariant());
                        Ran export = Run.Tool(Environment.SystemDirectory + @"\pnputil.exe", "/export-driver " + inf + " " + Quote(exported), status);
                        status.Note((export.Ok ? "Collected " : "Could not collect ") + Convert.ToString(d["DeviceName"]) + " (" + inf + ")");
                    }
                    if (names.Count == 0)
                    {
                        status.Report.Add("This PC's disk controllers all use drivers that come with Windows, so there was nothing extra to copy in.");
                    }
                    else
                    {
                        status.Step("Adding this PC's disk-controller drivers to the Windows on the disk", 45);
                        Ran add = Run.Tool(dism, "/Image:" + Quote(winRoot.TrimEnd('\\')) + " /Add-Driver /Driver:" + Quote(exported) + " /Recurse", status);
                        status.Report.Add(add.Ok ? "This PC's disk-controller drivers added: " + names.Count + "." : "This PC's drivers could NOT be added (DISM said " + add.Code + "): " + Run.Tail(add.Output, 300));
                    }
                }

                int step = 0;
                foreach (DriverInfo d in use)
                {
                    status.Step("Adding " + d.File, 60 + 30 * step++ / Math.Max(1, use.Count));
                    Ran add = Run.Tool(dism, "/Image:" + Quote(winRoot.TrimEnd('\\')) + " /Add-Driver /Driver:" + Quote(d.Path), status);
                    if (!add.Ok) { throw new InvalidOperationException("DISM could not add " + d.File + " (" + add.Code + "): " + Run.Tail(add.Output, 400)); }
                    status.Report.Add("Driver added: " + d.File + (d.Provider != "" ? " from " + d.Provider : "") + (d.Version != "" ? ", version " + d.Version : "") + (d.IsMatch ? ". It is for " + d.Matches + " (" + d.MatchedId + ")." : ". Not checked against a controller (the disk is for another PC)."));
                }
                status.Report.Add("Disk " + disk.Number + " (" + disk.Model + ", serial " + disk.Serial + "): the Windows on " + windows.Describe() + " is ready to be started in the other PC. If it still stops on a blue screen about the boot device, the controller needs a driver from its maker: put it in a folder and run this again with that folder.");
            }
            finally
            {
                if (exported != "") { try { Directory.Delete(exported, true); } catch (Exception) { } }
                if (mounted) { Unmount(winRoot); }
            }
        }

        /// <summary>
        /// In the disk's own registry, set each disk-controller driver that is present to load at start-up, and clear
        /// the "do not start" marks Windows leaves on the ones the old PC did not need.
        /// </summary>
        List<string> BootStartStorage(string winRoot)
        {
            List<string> changed = new List<string>();
            string reg = Environment.SystemDirectory + @"\reg.exe";
            Ran load = Run.Tool(reg, "load HKLM\\DiskToolsFix " + Quote(winRoot + @"Windows\System32\config\SYSTEM"), status);
            if (!load.Ok) { throw new InvalidOperationException("Could not open the registry of the Windows on the disk."); }
            try
            {
                int current = 1;
                using (RegistryKey select = Registry.LocalMachine.OpenSubKey(@"DiskToolsFix\Select"))
                {
                    if (select != null) { current = Convert.ToInt32(select.GetValue("Current", 1)); }
                }
                string services = @"DiskToolsFix\ControlSet" + current.ToString("000") + @"\Services\";
                foreach (string name in StorageServices)
                {
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(services + name, true))
                    {
                        if (key == null) { continue; }
                        bool touched = false;
                        if (Convert.ToInt32(key.GetValue("Start", 0)) != 0) { key.SetValue("Start", 0, RegistryValueKind.DWord); touched = true; }
                        using (RegistryKey over = key.OpenSubKey("StartOverride", true))
                        {
                            if (over != null)
                            {
                                foreach (string value in over.GetValueNames())
                                {
                                    if (Convert.ToInt32(over.GetValue(value, 0)) != 0) { over.SetValue(value, 0, RegistryValueKind.DWord); touched = true; }
                                }
                            }
                        }
                        if (touched) { changed.Add(name); }
                    }
                }
            }
            finally
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Ran unload = Run.Tool(reg, "unload HKLM\\DiskToolsFix", status);
                if (!unload.Ok) { Thread.Sleep(2000); Run.Tool(reg, "unload HKLM\\DiskToolsFix", status); }
            }
            return changed;
        }
    }
}
