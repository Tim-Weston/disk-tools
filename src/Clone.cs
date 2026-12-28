using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace DiskTools
{
    /// <summary>
    /// Clones a healthy Windows disk onto a new disk from inside the running Windows.
    /// The source is only ever read (through a VSS snapshot); every write goes to the target.
    /// </summary>
    public partial class Clone
    {
        const long Mib = 1024 * 1024;
        const string RecoveryGuid = "de94bba4-06d1-4d40-a16a-bfd50179d6ac";

        readonly Status status;
        readonly string wimlib;

        /// <summary>"auto" picks the method from the disk sizes; "block" or "file" force one (for testing).</summary>
        public string Engine = "auto";
        /// <summary>"auto" follows the old disk (GPT for UEFI PCs, MBR for older BIOS PCs). "bios" or "uefi" forces one, for testing.</summary>
        public string Layout = "auto";
        /// <summary>How hard a saved image is squeezed: "none" (quickest, as big as the files), "fast" (about half), "max" (smallest, slow).</summary>
        public string Compression = "fast";
        string captureCompress = "fast";

        public Clone(Status status)
        {
            this.status = status;
            string here = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
            wimlib = Path.Combine(here, @"wimlib\wimlib-imagex.exe");
        }

        /// <summary>Run the whole clone. Returns true when the copy is finished and checked.</summary>
        public bool Start(int sourceNumber, int targetNumber, string serialTyped)
        {
            status.Job = "clone";
            try
            {
                SetThreadExecutionState(0x80000001);   // keep the PC awake while this thread works
                using (OneJob()) { Work(sourceNumber, targetNumber, serialTyped); }
                status.State = "done";
                status.Percent = 100;
                status.SecondsLeft = 0;
                status.Step("Clone finished. Shut down, swap the disks and start the PC.", 100);
                return true;
            }
            catch (Exception e)
            {
                status.State = "failed";
                status.Message = e.Message;
                status.Note("STOPPED: " + e.Message);
                return false;
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern uint SetThreadExecutionState(uint flags);

        void Work(int sourceNumber, int targetNumber, string serialTyped)
        {
            status.Step("Checking the disks", 1);
            List<DiskInfo> disks = Disks.List();
            DiskInfo source = disks.Find(delegate(DiskInfo d) { return d.Number == sourceNumber; });
            DiskInfo target = disks.Find(delegate(DiskInfo d) { return d.Number == targetNumber; });
            if (source == null || target == null) { throw new InvalidOperationException("One of the disks is no longer there."); }
            Verdict verdict = Check(source, target);
            if (!verdict.Allowed) { throw new InvalidOperationException(string.Join(" ", verdict.Refusals.ToArray())); }
            if (!Plan.SerialConfirmed(target, serialTyped)) { throw new InvalidOperationException("The serial number typed does not match Disk " + target.Number + "."); }
            if (source.Style != "GPT" && source.Style != "MBR") { throw new InvalidOperationException("Disk " + source.Number + " has no partition table Windows can read."); }
            // An older PC that starts the BIOS way has an MBR disk, and its new disk must be MBR too or it will not start.
            bool bios = Layout == "bios" || (Layout != "uefi" && source.Style == "MBR");
            long msrMb = bios ? 0 : 16;
            // "Live" = the old disk is the one this Windows is running from, so it must be read through a snapshot.
            // A disk that is only plugged in (a customer's disk in a dock, or a rescued picture that has been mounted)
            // is read directly and nothing at all is written to it.
            bool live = source.IsWindowsDisk;

            PartInfo windows = source.Parts.Find(delegate(PartInfo p) { return p.Letter != "" && Directory.Exists(p.Letter + @":\Windows\System32\config"); });
            if (windows == null) { throw new InvalidOperationException("No Windows installation was found on Disk " + source.Number + "." + (live ? "" : " If its Windows partition has no drive letter, give it one in Disk Management and try again.")); }
            // The partition the old PC starts from: EFI on a GPT disk; on an MBR disk the small one marked active
            // (Windows only calls it "System Reserved" when it is the running PC's own).
            PartInfo efi = source.Parts.Find(delegate(PartInfo p) { return p.Type == "EFI system" || p.Type == "System Reserved" || (source.Style == "MBR" && p != windows && p.IsActive && p.Size < 2048L * Mib); });
            PartInfo recovery = source.Parts.Find(delegate(PartInfo p) { return p.Type == "Recovery"; });
            foreach (PartInfo p in source.Parts)
            {
                if (p == windows || p == efi || p == recovery || p.Type == "Reserved") { continue; }
                throw new InvalidOperationException("Disk " + source.Number + " has another partition (" + p.Describe() + "). This build clones a standard Windows layout only.");
            }



            long totalMb = target.Size / Mib;
            long sourceWindowsMb = (windows.Size + Mib - 1) / Mib;
            long sourceEfiMb = efi == null ? 100 : (efi.Size + Mib - 1) / Mib;
            long sourceRecoveryMb = recovery == null ? 0 : (recovery.Size + Mib - 1) / Mib;

            // Sector copy needs the new Windows partition to be at least as big as the old one. Try the roomy
            // layout first, then one that mirrors the old disk's small partitions exactly.
            long roomyMb = bios ? 500 : 260;
            long efiMb = Math.Max(roomyMb, sourceEfiMb);
            long recoveryMb = sourceRecoveryMb;
            long windowsMb = totalMb - efiMb - msrMb - recoveryMb - 4;
            bool block = windows.FileSystem == "NTFS" && windowsMb >= sourceWindowsMb;
            if (!block && windows.FileSystem == "NTFS" && totalMb - Math.Max(100, sourceEfiMb) - msrMb - recoveryMb - 4 >= sourceWindowsMb)
            {
                efiMb = Math.Max(100, sourceEfiMb);
                windowsMb = totalMb - efiMb - msrMb - recoveryMb - 4;
                block = true;
            }
            bool exactFit = false;
            if (!block && windows.FileSystem == "NTFS" && 1 + Math.Max(100, sourceEfiMb) + msrMb + sourceWindowsMb + recoveryMb + 1 <= totalMb)
            {
                // A new disk the same size as the old one (seen 23/12/2026: it fell to the slow file copy by 1 MB).
                // Give Windows exactly its old size and let the recovery partition take what is left, which is then
                // at least its old size: 1 MB is kept free at each end for the partition tables.
                efiMb = Math.Max(100, sourceEfiMb);
                windowsMb = sourceWindowsMb;
                block = true;
                exactFit = true;
            }
            if (Engine == "file") { block = false; }
            if (Engine == "block" && !block) { throw new InvalidOperationException("The new disk's Windows partition would be smaller than the old one, so a sector copy cannot be used."); }
            if (!block)
            {
                if (!File.Exists(wimlib)) { throw new FileNotFoundException("wimlib is missing: " + wimlib); }
                efiMb = Math.Max(roomyMb, sourceEfiMb);
                recoveryMb = recovery == null ? 0 : Math.Max(750, sourceRecoveryMb);
                windowsMb = totalMb - efiMb - msrMb - recoveryMb - 8;
                if (live && Vss.WindowsIsServicing()) { throw new InvalidOperationException("Windows is installing updates right now. Wait for it to finish (or restart), then run the clone again."); }
            }
            if (windowsMb * Mib < windows.Used + Plan.Margin / 2) { throw new InvalidOperationException("The new disk is too small for Windows once the boot and recovery partitions are made."); }
            status.Note(bios ? "Layout: MBR, for a PC that starts the BIOS way" : "Layout: GPT, for a PC that starts the UEFI way");
            status.Note(live ? "The old disk is the one Windows is running from: it is read through a snapshot" : "The old disk is not the one Windows is running from: it is read directly and nothing is written to it");
            if (block && exactFit) { status.Note("The new disk is the same size as the old one: the partitions are laid out exactly as they were"); }
            status.Note(block ? "Method: sector copy of the space in use" : "Method: file copy (the new Windows partition is smaller than the old one)");

            List<char> letters = Run.FreeLetters();
            if (letters.Count < 1) { throw new InvalidOperationException("There is no free drive letter to work with."); }
            char sysLetter = letters[0];
            bool sysLettered = false;
            int efiPartition = 0, windowsPartition = 0, recoveryPartition = 0;
            string winRoot = "", recRoot = "";

            try
            {
                status.TargetChanged = true;
                status.Step("Wiping Disk " + target.Number + " and making its partitions", 3);
                Run.Diskpart("select disk " + target.Number + "\r\nclean\r\nconvert " + (bios ? "mbr" : "gpt") + "\r\n", status);
                Thread.Sleep(1500);
                DiskInfo fresh = Fresh(target);
                StringBuilder script = new StringBuilder();
                script.Append("select disk " + target.Number + "\r\n");
                foreach (PartInfo p in fresh.Parts) { script.Append("select partition " + p.Number + "\r\ndelete partition override\r\n"); }
                script.Append(SystemPartitionScript(bios, efiMb));

                // The new partitions get no drive letters, so Explorer does not pop windows open for them.
                // The ones we need to read are attached to folders under ProgramData instead.
                if (block)
                {
                    // On an MBR disk a partition made without formatting is labelled FAT (type 6). The sector copy puts
                    // NTFS in it, so label it NTFS (type 7) to match (seen 23/12/2026; it started Windows either way).
                    script.Append("create partition primary size=" + windowsMb + "\r\n" + (bios ? "set id=07 override\r\n" : ""));
                    // The recovery partition is made as an ordinary one and only marked as recovery at the very end:
                    // Windows will not attach a recovery partition to a folder (seen 22/12/2026).
                    if (recovery != null) { script.Append("create partition primary\r\n"); }
                    Run.Diskpart(script.ToString(), status);
                    Thread.Sleep(1500);
                    fresh = Fresh(target);
                    PartInfo newEfi = NewSystem(fresh, bios);
                    PartInfo newWindows = NewData(fresh, bios).Count > 0 ? NewData(fresh, bios)[0] : null;
                    PartInfo newRecovery = recovery == null ? null : fresh.Parts[fresh.Parts.Count - 1];
                    if (newEfi == null || newWindows == null || (recovery != null && (newRecovery == newWindows || newRecovery == newEfi || (!bios && newRecovery.Type != "Data")))) { throw new InvalidOperationException("The new partitions are not where they were expected. Stopped."); }
                    efiPartition = newEfi.Number;
                    windowsPartition = newWindows.Number;
                    if (newRecovery != null) { recoveryPartition = newRecovery.Number; }
                    // Checked before any copying, not after it.
                    if (newWindows.Size < windows.Size) { throw new InvalidOperationException("The new Windows partition came out smaller than the old one (" + newWindows.Size + " against " + windows.Size + " bytes). Run the clone again with the file copy method."); }
                    if (newRecovery != null && newRecovery.Size < recovery.Size) { throw new InvalidOperationException("The new recovery partition came out smaller than the old one (" + newRecovery.Size + " against " + recovery.Size + " bytes). Run the clone again with the file copy method."); }

                    status.Step("Copying Windows (" + Text.Bytes(windows.Used) + ")", 5);
                    if (live && Vss.WindowsIsServicing()) { status.Note("Windows is installing updates right now. The copy still works, but the snapshot needs more room."); }
                    Dictionary<string, ulong> room = live ? Vss.Raise(windows.Letter, status) : new Dictionary<string, ulong>();
                    try { SectorCopyWindows(windows.Letter, target.Number, windowsPartition, 5, 90, live); }
                    finally { Vss.Restore(room, status); }

                    if (recovery != null)
                    {
                        status.Step("Copying the recovery partition", 91);
                        SectorCopyWhole(Raw.PartitionPath(source.Number, recovery.Number), recovery.Size, Raw.PartitionPath(target.Number, recoveryPartition));
                    }

                    status.Step("Opening the copy", 93);
                    winRoot = Mount(target.Number, windowsPartition, "windows");
                    try { Run.Diskpart("select disk " + target.Number + "\r\nselect partition " + windowsPartition + "\r\nextend filesystem\r\n", status); }
                    catch (InvalidOperationException e) { status.Note("Growing the copy to fill its partition: " + e.Message); }
                    try
                    {
                        string hibernation = winRoot + "hiberfil.sys";
                        if (File.Exists(hibernation)) { File.SetAttributes(hibernation, FileAttributes.Normal); File.Delete(hibernation); status.Note("hiberfil.sys removed from the copy (Windows makes a new one)"); }
                    }
                    catch (Exception e) { status.Note("hiberfil.sys could not be removed from the copy: " + e.Message); }
                }
                else
                {
                    // File copy. Best is through a temporary image file kept in spare room at the end of the new disk
                    // (one read of the old disk). When there is no room for that, stream it (slow: two reads).
                    // The temporary image is not compressed when the new disk has room for it at full size: squeezing
                    // it only costs time on a disk-to-disk copy. It is compressed only to make it fit a tight disk.
                    long scratchMb = (long)(windows.Used * 1.25 / Mib) + 4096;   // room for files Windows keeps compressed, stored at full size
                    captureCompress = "none";
                    if ((windowsMb - scratchMb) * Mib < windows.Used + 6L * 1024 * Mib)
                    {
                        scratchMb = (long)(windows.Used * 0.7 / Mib) + 1024;
                        captureCompress = "fast";
                    }
                    status.Note(captureCompress == "none" ? "The temporary image is not compressed (the new disk has room for it)" : "The temporary image is compressed to fit the new disk");
                    long firstWindowsMb = windowsMb - scratchMb;
                    bool viaFile = firstWindowsMb * Mib >= windows.Used + 6L * 1024 * Mib;
                    script.Append("create partition primary size=" + (viaFile ? firstWindowsMb : windowsMb) + "\r\nformat quick fs=ntfs" + (Safe(windows.Label) == "" ? "" : " label=\"" + Safe(windows.Label) + "\"") + "\r\n");
                    if (viaFile) { script.Append("create partition primary size=" + scratchMb + "\r\nformat quick fs=ntfs label=\"DiskToolsTemp\"\r\n"); }
                    Run.Diskpart(script.ToString(), status);
                    Thread.Sleep(1500);
                    fresh = Fresh(target);
                    PartInfo newEfi = NewSystem(fresh, bios);
                    List<PartInfo> data = NewData(fresh, bios);
                    if (newEfi == null || data.Count != (viaFile ? 2 : 1)) { throw new InvalidOperationException("The new partitions are not where they were expected. Stopped."); }
                    efiPartition = newEfi.Number;
                    windowsPartition = data[0].Number;
                    winRoot = Mount(target.Number, windowsPartition, "windows");

                    status.Step("Copying Windows (" + Text.Bytes(windows.Used) + ")", 5);
                    Dictionary<string, ulong> room = live ? Vss.Raise(windows.Letter, status) : new Dictionary<string, ulong>();
                    try
                    {
                        if (viaFile)
                        {
                            string tempRoot = Mount(target.Number, data[1].Number, "temp");
                            string image = tempRoot + "clone.wim";
                            List<string> skipped = CaptureWithRetries(windows.Letter, image, 5, 50, live);
                            Vss.Restore(room, status);
                            room = new Dictionary<string, ulong>();
                            status.Step("Writing Windows to the new disk", 50);
                            Wim("apply " + Quote(image) + " 1 " + Quote(winRoot), "Writing the new disk", 50, 89);
                            CopySkipped(windows.Letter, winRoot, skipped);
                            status.Step("Giving the spare room back to Windows", 89);
                            Unmount(tempRoot);
                            Run.Diskpart("select disk " + target.Number + "\r\nselect partition " + data[1].Number + "\r\ndelete partition override\r\nselect partition " + windowsPartition + "\r\nextend size=" + scratchMb + "\r\n", status);
                        }
                        else
                        {
                            status.Note("There is no spare room on the new disk for a temporary image, so the old disk is read twice. This is slow.");
                            Pipe(windows.Letter + @":\", winRoot, live, windows.Used, 5, 90);
                        }
                    }
                    finally { Vss.Restore(room, status); }

                    if (recovery != null)
                    {
                        Run.Diskpart("select disk " + target.Number + "\r\ncreate partition primary\r\n", status);
                        Thread.Sleep(1500);
                        fresh = Fresh(target);
                        PartInfo newRecovery = fresh.Parts[fresh.Parts.Count - 1];
                        if (newRecovery.Number == windowsPartition || newRecovery.Number == efiPartition || (!bios && newRecovery.Type != "Data")) { throw new InvalidOperationException("The new recovery partition is not where it was expected. Stopped."); }
                        recoveryPartition = newRecovery.Number;
                        status.Step("Copying the recovery partition", 91);
                        SectorCopyWhole(Raw.PartitionPath(source.Number, recovery.Number), recovery.Size, Raw.PartitionPath(target.Number, recoveryPartition));
                    }
                }

                bool winre = MakeBootable(target, efiPartition, recoveryPartition, winRoot, sysLetter, ref sysLettered, ref recRoot, bios);
                long size = 0, free = 0, any;
                GetDiskFreeSpaceEx(winRoot, out any, out size, out free);

                status.Report.Add("Copied Disk " + source.Number + " (" + source.Model + ") to Disk " + target.Number + " (" + target.Model + ", serial " + target.Serial + ").");
                status.Report.Add("Windows: " + Text.Bytes(windows.Used) + " in use on the old disk, " + Text.Bytes(size - free) + " on the new one." + (block ? "" : " The page file and hibernation file are not copied."));
                status.Report.Add("Windows partition on the new disk: " + Text.Bytes(size) + ".");
                status.Report.Add(bios ? "Boot files: written (BIOS, MBR disk)." : "Boot files: written (UEFI).");
                status.Report.Add(recovery == null ? "Recovery tools: the old disk had no recovery partition." : winre ? "Recovery tools: copied. After the first start from the new disk, turn them on: reagentc /enable (as administrator)." : "Recovery tools: the recovery partition was copied but holds no recovery image.");
            }
            finally
            {
                // Whatever happened, leave no folders or letters pointing at the new disk.
                Unmount(winRoot);
                Unmount(recRoot);
                Unmount(MountFolder("temp"));
                try
                {
                    if (sysLettered) { Run.Diskpart("select disk " + target.Number + "\r\nselect partition " + efiPartition + "\r\nremove letter=" + sysLetter + "\r\n", status); }
                }
                catch (InvalidOperationException e) { status.Note("The boot partition's letter " + sysLetter + ": could not be removed: " + e.Message); }
            }
            if (recoveryPartition > 0)
            {
                MarkRecovery(target.Number, recoveryPartition, bios);
            }
        }

        /// <summary>The script lines that make the partition the PC starts from: EFI + reserved for UEFI, an active NTFS one for BIOS.</summary>
        static string SystemPartitionScript(bool bios, long sizeMb)
        {
            if (bios) { return "create partition primary size=" + sizeMb + "\r\nformat quick fs=ntfs label=\"System Reserved\"\r\nactive\r\n"; }
            return "create partition efi size=" + sizeMb + "\r\nformat quick fs=fat32 label=\"System\"\r\ncreate partition msr size=16\r\n";
        }

        /// <summary>The start-up partition just made on the new disk: the EFI one, or on an MBR disk the first one.</summary>
        static PartInfo NewSystem(DiskInfo fresh, bool bios)
        {
            if (bios) { return fresh.Parts.Count > 0 ? fresh.Parts[0] : null; }
            return fresh.Parts.Find(delegate(PartInfo p) { return p.Type == "EFI system"; });
        }

        /// <summary>The ordinary partitions just made on the new disk, in order, leaving out the start-up one.</summary>
        static List<PartInfo> NewData(DiskInfo fresh, bool bios)
        {
            PartInfo system = NewSystem(fresh, bios);
            // On an MBR disk Windows calls a new, not yet formatted partition "FAT" (type 6), so there every partition
            // after the start-up one counts (seen 23/12/2026); on GPT only ordinary data partitions do.
            return fresh.Parts.FindAll(delegate(PartInfo p) { return p != system && (bios ? p.Type != "Extended" : p.Type == "Data"); });
        }

        /// <summary>Mark the last partition as the recovery partition. Done at the very end: Windows will not attach one to a folder.</summary>
        void MarkRecovery(int disk, int partition, bool bios)
        {
            Run.Diskpart("select disk " + disk + "\r\nselect partition " + partition + "\r\n" + (bios ? "set id=27\r\n" : "set id=\"" + RecoveryGuid + "\"\r\ngpt attributes=0x8000000000000001\r\n"), status);
        }

        /// <summary>
        /// Make a freshly written Windows partition start: boot files, recovery tools pointer, old drive letters
        /// cleared, and a check that the parts a PC needs are there. Returns true when recovery tools were found.
        /// </summary>
        bool MakeBootable(DiskInfo target, int efiPartition, int recoveryPartition, string winRoot, char sysLetter, ref bool sysLettered, ref string recRoot, bool bios)
        {
            bool winre = false;
            if (recoveryPartition > 0)
            {
                recRoot = Mount(target.Number, recoveryPartition, "recovery");
                winre = File.Exists(recRoot + @"Recovery\WindowsRE\Winre.wim");
            }

            status.Step("Writing the boot files", 95);
            Run.Diskpart("select disk " + target.Number + "\r\nselect partition " + efiPartition + "\r\nassign letter=" + sysLetter + "\r\n", status);
            sysLettered = true;
            if (!Run.WaitForDrive(sysLetter, 30)) { throw new InvalidOperationException("The new boot partition did not appear."); }
            Ran boot = Run.Tool(Environment.SystemDirectory + @"\bcdboot.exe", Quote(winRoot + "Windows") + " /s " + sysLetter + ": /f " + (bios ? "BIOS" : "UEFI"), status);
            if (!boot.Ok) { throw new InvalidOperationException("bcdboot failed: " + Run.Tail(boot.Output, 300)); }
            string fallback = "";
            if (!bios)
            {
            // A PC's firmware remembers the OLD disk's boot partition. With the disks swapped it falls back to
            // \EFI\Boot\boot<arch>.efi. bcdboot wrote it on the test disk; make sure of it everywhere.
            string manager = sysLetter + @":\EFI\Microsoft\Boot\bootmgfw.efi";
            string arch = (Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "").ToUpperInvariant();
            fallback = sysLetter + @":\EFI\Boot\boot" + (arch == "ARM64" ? "aa64" : arch == "X86" ? "ia32" : "x64") + ".efi";
            Directory.CreateDirectory(Path.GetDirectoryName(fallback));
            File.Copy(manager, fallback, true);
            }

            if (winre)
            {
                status.Step("Pointing Windows at its recovery tools", 96);
                // Windows PE has no reagentc; winrecfg (the WinPE-WinReCfg part) takes the same words for a Windows that is not running.
                string reTool = Environment.SystemDirectory + @"\reagentc.exe";
                if (!File.Exists(reTool)) { reTool = Environment.SystemDirectory + @"\winrecfg.exe"; }
                if (!File.Exists(reTool)) { status.Note("Recovery tools not pointed at their partition: this Windows has neither reagentc nor winrecfg."); }
                else
                {
                    if (reTool.EndsWith("winrecfg.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        // The copied settings still say "enabled, on the old disk", and winrecfg then refuses (183). Clearing
                        // them first lets it write the new disk's place; reagentc /enable after the first start then works
                        // (seen 26/12/2026 from the boot disk).
                        try
                        {
                            string settings = winRoot + @"Windows\System32\Recovery\ReAgent.xml";
                            if (File.Exists(settings)) { File.Copy(settings, settings + ".before-clone", true); }
                            Directory.CreateDirectory(Path.GetDirectoryName(settings));
                            File.WriteAllText(settings, CleanReAgent, new UTF8Encoding(true));
                        }
                        catch (Exception e) { status.Note("Could not clear the old recovery settings: " + e.Message); }
                    }
                    Ran re = Run.Tool(reTool, "/setreimage /path " + Quote(recRoot + @"Recovery\WindowsRE") + " /target " + Quote(winRoot + "Windows"), status);
                    if (!re.Ok) { status.Note(Path.GetFileName(reTool) + " /setreimage did not take (" + re.Code + ")"); }
                }
            }

            status.Step("Clearing old drive letters from the copy", 97);
            ClearMountedDevices(winRoot);

            status.Step("Checking the copy", 98);
            Check(winRoot + @"Windows\System32\ntoskrnl.exe", "Windows' core file");
            Check(winRoot + @"Windows\System32\config\SYSTEM", "the registry");
            if (bios)
            {
                Check(sysLetter + @":\Boot\BCD", "the boot menu");
                Check(sysLetter + @":\bootmgr", "the boot manager");
            }
            else
            {
                Check(sysLetter + @":\EFI\Microsoft\Boot\BCD", "the boot menu");
                Check(fallback, "the fallback boot file");
            }
            return winre;
        }

        /// <summary>The plan's rules plus what only the running PC can say. Used before the job is offered and again when it starts.</summary>
        /// <summary>The health check's answer for the disk being read, unless Windows' own flag has already refused it.</summary>
        static void AddHealth(DiskInfo source, Verdict v, string job)
        {
            if (source.Health != "" && source.Health != "Healthy") { return; }
            try { Plan.ApplyHealth(Health.Check(source, true), source.Number, v, job); }
            catch (Exception e) { v.Notes.Add("The health check could not run (" + e.Message + ")."); }
        }

        public static Verdict Check(DiskInfo source, DiskInfo target)
        {
            Verdict v = Plan.Clone(source, target);
            AddHealth(source, v, "Clone");
            if (source.IsWindowsDisk && Vss.RestartPending()) { v.Refusals.Add("Windows has updates waiting for a restart. Restart this PC, let the updates finish, then run the clone again."); }
            if (!source.IsWindowsDisk) { v.Notes.Add("Disk " + source.Number + " is not the disk Windows is running from, so it is read directly and nothing is written to it."); }
            return v;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern bool GetDiskFreeSpaceEx(string directory, out long freeToCaller, out long total, out long free);

        /// <summary>Read the target disk again and make sure it is still the same disk.</summary>
        DiskInfo Fresh(DiskInfo target)
        {
            DiskInfo fresh = Disks.List().Find(delegate(DiskInfo d) { return d.Number == target.Number; });
            if (fresh == null || fresh.Serial != target.Serial) { throw new InvalidOperationException("Disk " + target.Number + " changed while it was being prepared. Stopped."); }
            return fresh;
        }

        static string MountFolder(string name)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"DiskTools\mount\" + name) + @"\";
        }

        sealed class Held : IDisposable
        {
            readonly Mutex mutex;
            public Held(Mutex mutex) { this.mutex = mutex; }
            public void Dispose() { try { mutex.ReleaseMutex(); } catch (Exception) { } mutex.Dispose(); }
        }

        /// <summary>
        /// Only one clone, image save or restore may run on a PC at a time: they share working folders under
        /// ProgramData, and two at once pull each other's disks away (seen 23/12/2026 on the test VM).
        /// </summary>
        static IDisposable OneJob()
        {
            Mutex mutex = new Mutex(false, @"Global\DiskToolsOneJob");
            bool mine;
            try { mine = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { mine = true; }
            if (!mine)
            {
                mutex.Dispose();
                throw new InvalidOperationException("Another Disk Tools clone, image or restore is already running on this PC. Wait for it to finish, then start this one. Nothing was changed.");
            }
            return new Held(mutex);
        }

        /// <summary>Attach a partition of the new disk to a folder (no drive letter). Returns the folder, ending in a backslash.</summary>
        /// <summary>Windows' recovery settings file in its never-set-up state.</summary>
        const string CleanReAgent = "<?xml version='1.0' encoding='utf-8'?>\r\n\r\n<WindowsRE version=\"2.0\">\r\n  <WinreBCD id=\"{00000000-0000-0000-0000-000000000000}\"/>\r\n  <WinreLocation path=\"\" id=\"0\" offset=\"0\" guid=\"{00000000-0000-0000-0000-000000000000}\"/>\r\n  <ImageLocation path=\"\" id=\"0\" offset=\"0\" guid=\"{00000000-0000-0000-0000-000000000000}\"/>\r\n  <PBRImageLocation path=\"\" id=\"0\" offset=\"0\" guid=\"{00000000-0000-0000-0000-000000000000}\" index=\"0\"/>\r\n  <PBRCustomImageLocation path=\"\" id=\"0\" offset=\"0\" guid=\"{00000000-0000-0000-0000-000000000000}\" index=\"0\"/>\r\n  <InstallState state=\"0\"/>\r\n  <OsInstallAvailable state=\"0\"/>\r\n  <CustomImageAvailable state=\"0\"/>\r\n  <IsAutoRepairOn state=\"0\"/>\r\n  <WinREStaged state=\"0\"/>\r\n  <OperationParam path=\"\"/>\r\n  <OperationPermanent state=\"0\"/>\r\n  <OsBuildVersion path=\"\"/>\r\n  <OemTool state=\"0\"/>\r\n  <IsServer state=\"0\"/>\r\n  <DownlevelWinreLocation path=\"\" id=\"0\" offset=\"0\" guid=\"{00000000-0000-0000-0000-000000000000}\"/>\r\n  <IsWimBoot state=\"0\"/>\r\n  <NarratorScheduled state=\"0\"/>\r\n  <ScheduledOperation state=\"4\"/>\r\n</WindowsRE>";

        string Mount(int disk, int partition, string name)
        {
            if (Disks.InWinPe)
            {
                // Windows PE's own drive (X:, a RAM disk) cannot hold a mount folder, and there is no Explorer to pop windows
                // open, so the partition simply gets a spare drive letter for the job.
                string taken = string.Join("", Environment.GetLogicalDrives()).ToUpperInvariant();
                for (char l = 'W'; l >= 'F'; l--)
                {
                    if (taken.IndexOf(l) >= 0) { continue; }
                    Run.Diskpart("select disk " + disk + "\r\nselect partition " + partition + "\r\nassign letter=" + l + "\r\n", status);
                    for (int i = 0; i < 240; i++)
                    {
                        long any, size, free;
                        if (GetDiskFreeSpaceEx(l + @":\", out any, out size, out free) && size > 0) { return l + @":\"; }
                        Thread.Sleep(250);
                    }
                    break;
                }
                throw new InvalidOperationException("Windows PE could not give partition " + partition + " of disk " + disk + " a drive letter.");
            }
            string folder = MountFolder(name);
            Unmount(folder);
            Directory.CreateDirectory(folder);
            Run.Diskpart("select disk " + disk + "\r\nselect partition " + partition + "\r\nassign mount=\"" + folder.TrimEnd('\\') + "\"\r\n", status);
            for (int i = 0; i < 240; i++)
            {
                long any, size, free;
                if (GetDiskFreeSpaceEx(folder, out any, out size, out free) && size > 0 && (File.GetAttributes(folder.TrimEnd('\\')) & FileAttributes.ReparsePoint) != 0) { return folder; }
                Thread.Sleep(250);
            }
            throw new InvalidOperationException("Windows could not read partition " + partition + " of the new disk.");
        }

        void Unmount(string folder)
        {
            if (string.IsNullOrEmpty(folder)) { return; }
            if (folder.Length == 3 && folder[1] == ':')
            {
                // A drive letter given by Mount in Windows PE.
                try { Run.Tool(Environment.SystemDirectory + @"\mountvol.exe", folder.Substring(0, 2) + " /D", status); }
                catch (Exception e) { status.Note("Could not take the letter off " + folder + ": " + e.Message); }
                return;
            }
            if (!Directory.Exists(folder)) { return; }
            try
            {
                if ((File.GetAttributes(folder.TrimEnd('\\')) & FileAttributes.ReparsePoint) != 0)
                {
                    Run.Tool(Environment.SystemDirectory + @"\mountvol.exe", "\"" + folder.TrimEnd('\\') + "\" /D", status);
                }
                Directory.Delete(folder.TrimEnd('\\'), false);
            }
            catch (Exception e) { status.Note("Could not detach " + folder + ": " + e.Message); }
        }

        /// <summary>Snapshot the Windows drive and copy every cluster in use to the same place on the new partition.</summary>
        void SectorCopyWindows(string letter, int targetDisk, int targetPartition, int percentFrom, int percentTo, bool live)
        {
            // A disk that is only plugged in is held still with a volume lock and read as it is. If something has
            // a file open on it Windows refuses the lock, and a snapshot is used after all.
            Raw direct = null;
            NtfsShape heldShape = null;
            byte[] heldMap = null;
            if (!live)
            {
                // Ask about the file system first: once the volume is locked Windows lets go of it and can no
                // longer answer (error 21, seen 23/12/2026). The lock follows at once, so nothing can change between.
                direct = Raw.OpenRead(@"\\.\" + letter + ":");
                try
                {
                    heldShape = direct.Ntfs();
                    heldMap = direct.Bitmap(heldShape.Clusters);
                    if (direct.TryLock()) { status.Note(letter + ": is held still for the copy (nothing else can change it)"); }
                    else
                    {
                        direct.Dispose();
                        direct = null;
                        status.Note(letter + ": has files open, so it is read through a snapshot instead. Close any window showing that drive to avoid this.");
                    }
                }
                catch (Exception e)
                {
                    direct.Dispose();
                    direct = null;
                    status.Note(letter + ": could not be read directly (" + e.Message + "), so it is read through a snapshot instead.");
                }
            }
            using (Snapshot snap = direct == null ? Snapshot.Create(letter, status) : null)
            using (Raw from = direct ?? Raw.OpenRead(snap.Device))
            using (Raw to = Raw.OpenWrite(Raw.PartitionPath(targetDisk, targetPartition)))
            {
                NtfsShape shape = direct != null ? heldShape : from.Ntfs();
                to.LockAndDismount();
                long room = to.Length();
                long needed = (shape.Sectors + 1) * shape.BytesPerSector;
                if (room < needed) { throw new InvalidOperationException("The new partition (" + room + " bytes) is smaller than the old Windows volume (" + needed + " bytes)."); }
                List<Extent> extents = Raw.Extents(direct != null ? heldMap : from.Bitmap(shape.Clusters), shape.Clusters, 64);
                long inUse = (shape.Clusters - shape.FreeClusters) * shape.BytesPerCluster;
                status.Note("Old volume: " + shape.Clusters + " clusters of " + shape.BytesPerCluster + " bytes, " + Text.Bytes(inUse) + " in use, in " + extents.Count + " stretches");
                BlockCopy.Copy(from, to, extents, shape.BytesPerCluster, status, percentFrom, percentTo, snap == null ? (Func<bool>)null : delegate() { return snap.Alive(); });
                if (snap != null && !snap.Alive()) { throw new InvalidOperationException("Windows threw the snapshot away before the copy finished (its room filled up). Restart the PC and run the clone again."); }
                // NTFS keeps a spare copy of its first sector just past the end of the volume.
                byte[] first = new byte[shape.BytesPerSector];
                from.Read(0, first, first.Length);
                to.Write(shape.Sectors * shape.BytesPerSector, first, first.Length);
                to.Flush();
            }
        }

        /// <summary>Copy a small partition whole, sector for sector.</summary>
        void SectorCopyWhole(string fromPath, long bytes, string toPath)
        {
            using (Raw from = Raw.OpenRead(fromPath))
            using (Raw to = Raw.OpenWrite(toPath))
            {
                to.LockAndDismount();
                if (to.Length() < bytes) { throw new InvalidOperationException("The new recovery partition is smaller than the old one."); }
                List<Extent> all = new List<Extent>();
                all.Add(new Extent(0, bytes / 4096));
                BlockCopy.Copy(from, to, all, 4096, status, 91, 93, null);
                to.Flush();
            }
        }

        void Check(string file, string what)
        {
            if (!File.Exists(file)) { throw new InvalidOperationException("The copy is missing " + what + " (" + file + ")."); }
        }

        static string Safe(string label)
        {
            string clean = Regex.Replace(label ?? "", "[^A-Za-z0-9 _-]", "");
            return clean.Length > 32 ? clean.Substring(0, 32) : clean;
        }

        /// <summary>The \\?\Volume{...}\ path of a partition that has no drive letter.</summary>
        static string VolumePath(int disk, int partition)
        {
            using (System.Management.ManagementObjectSearcher s = new System.Management.ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                "SELECT AccessPaths FROM MSFT_Partition WHERE DiskNumber=" + disk + " AND PartitionNumber=" + partition))
            {
                foreach (System.Management.ManagementObject p in s.Get())
                {
                    string[] paths = p["AccessPaths"] as string[];
                    if (paths == null) { continue; }
                    foreach (string path in paths) { if (path.StartsWith(@"\\?\Volume", StringComparison.OrdinalIgnoreCase)) { return path; } }
                }
            }
            return "";
        }

        string lastWimErrors = "";

        /// <summary>
        /// Capture the Windows drive to an image file. wimlib stops dead on a file it cannot open (seen on a stray
        /// "WofCompressedData" stream Windows refuses to hand out), so each such file is left out and the capture
        /// run again; CopySkipped then copies those files the ordinary way.
        /// </summary>
        List<string> CaptureWithRetries(string letter, string image, int percentFrom, int percentTo) { return CaptureWithRetries(letter, image, percentFrom, percentTo, true); }

        List<string> CaptureWithRetries(string letter, string image, int percentFrom, int percentTo, bool snapshot)
        {
            List<string> skipped = new List<string>();
            string config = Path.Combine(Path.GetTempPath(), "disktools-capture-" + Guid.NewGuid().ToString("N") + ".ini");
            Regex cannotOpen = new Regex(@"Can't open ""\\\?\?\\GLOBALROOT\\Device\\HarddiskVolumeShadowCopy\d+(\\[^""]+?)(?::[^\\"":]+)?"" for reading");
            try
            {
                for (int attempt = 1; ; attempt++)
                {
                    StringBuilder list = new StringBuilder("[ExclusionList]\r\n\\$ntfs.log\r\n\\hiberfil.sys\r\n\\pagefile.sys\r\n\\swapfile.sys\r\n\\System Volume Information\r\n\\RECYCLER\r\n\\$RECYCLE.BIN\r\n\\$Recycle.Bin\r\n\\Windows\\CSC\r\n\\ProgramData\\DiskTools\r\n");
                    foreach (string path in skipped) { list.Append(path + "\r\n"); }
                    File.WriteAllText(config, list.ToString(), new UTF8Encoding(false));
                    try
                    {
                        Wim("capture " + Quote(letter + @":\") + " " + Quote(image) + " Clone" + (snapshot ? " --snapshot" : "") + " --compress=" + (captureCompress == "max" ? "maximum" : captureCompress == "none" ? "none" : "fast") + " --config=" + Quote(config), "Reading the old disk", percentFrom, percentTo);
                        return skipped;
                    }
                    catch (InvalidOperationException)
                    {
                        // An uncompressed image can come out bigger than the space in use (files Windows keeps compressed
                        // are stored at full size; seen 24/12/2026: 70 GB in use overflowed a 68 GB temporary partition).
                        if (captureCompress == "none" && (lastWimErrors.Contains("err=112") || lastWimErrors.Contains("No space left") || lastWimErrors.Contains("not enough space")))
                        {
                            captureCompress = "fast";
                            status.Note("The uncompressed image did not fit. Reading again with compression.");
                            try { File.Delete(image); } catch (IOException) { }
                            continue;
                        }
                        Match m = cannotOpen.Match(lastWimErrors);
                        if (!m.Success || attempt >= 8 || skipped.Contains(m.Groups[1].Value)) { throw; }
                        skipped.Add(m.Groups[1].Value);
                        status.Note("wimlib could not open " + m.Groups[1].Value + ". Leaving it out and reading again (try " + (attempt + 1) + "); it is copied separately afterwards.");
                        try { File.Delete(image); } catch (IOException) { }
                    }
                }
            }
            finally { try { File.Delete(config); } catch (IOException) { } }
        }

        /// <summary>Copy the files wimlib had to leave out, from a fresh snapshot, with their permissions.</summary>
        void CopySkipped(string letter, string winRoot, List<string> skipped)
        {
            if (skipped.Count == 0) { return; }
            using (Snapshot snap = Snapshot.Create(letter, status))
            {
                foreach (string path in skipped)
                {
                    string from = snap.Device + path, to = winRoot.TrimEnd('\\') + path;
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(to));
                        File.Copy(from, to, true);
                        try
                        {
                            System.Security.AccessControl.FileSecurity rules = new System.Security.AccessControl.FileSecurity();
                            rules.SetSecurityDescriptorSddlForm(File.GetAccessControl(from, System.Security.AccessControl.AccessControlSections.Access).GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access), System.Security.AccessControl.AccessControlSections.Access);
                            File.SetAccessControl(to, rules);
                        }
                        catch (Exception e) { status.Note("Permissions on " + path + " were not copied: " + e.Message); }
                        status.Report.Add("Copied separately (wimlib could not read it): " + path);
                    }
                    catch (Exception e) { status.Report.Add("NOT COPIED: " + path + " (" + e.Message + "). Run sfc /scannow after the first start."); }
                }
            }
        }

        /// <summary>Run wimlib and follow the percentage it prints.</summary>
        void Wim(string arguments, string what, int percentFrom, int percentTo)
        {
            ProcessStartInfo start = new ProcessStartInfo(wimlib, arguments);
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardError = true;
            start.RedirectStandardOutput = true;
            // wimlib's fast whole-drive scan sees hidden "WofCompressedData" streams that Windows then refuses to
            // open (seen 22/12/2026, Windows 11 26300: every run died on a different system file). Its own
            // switch turns the fast scan off; the ordinary scan reads the same files without trouble.
            start.EnvironmentVariables["WIMLIB_DISABLE_QUERY_FILE_LAYOUT"] = "1";
            status.Note("> wimlib-imagex " + arguments);
            using (Process p = Process.Start(start))
            {
                StringBuilder said = new StringBuilder(), errors = new StringBuilder();
                Thread log = Reader(p.StandardError, errors);
                Thread output = Reader(p.StandardOutput, said);
                Stopwatch clock = Stopwatch.StartNew();
                Regex done = new Regex(@"(\d+) [KMGT]iB of (\d+) [KMGT]iB \((\d+)%\) done");
                while (!p.WaitForExit(2000))
                {
                    string tail;
                    lock (said) { tail = said.Length > 400 ? said.ToString(said.Length - 400, 400) : said.ToString(); }
                    MatchCollection found = done.Matches(tail);
                    if (found.Count == 0) { continue; }
                    double share = int.Parse(found[found.Count - 1].Groups[3].Value) / 100.0;
                    double seconds = clock.Elapsed.TotalSeconds;
                    status.Percent = percentFrom + (int)((percentTo - percentFrom) * share);
                    status.SecondsLeft = share > 0.02 ? (int)(seconds / share - seconds) : -1;
                    status.Save();
                }
                p.WaitForExit();
                log.Join(3000); output.Join(3000);
                status.Note(what + ": wimlib ended " + p.ExitCode + " after " + (int)clock.Elapsed.TotalSeconds + " s");
                lastWimErrors = errors.ToString();
                string warnings = Warnings(errors.ToString());
                if (warnings != "") { status.Note(warnings); }
                if (p.ExitCode != 0) { throw new InvalidOperationException(what + " failed (wimlib " + p.ExitCode + "): " + Run.Tail(LastLines(errors.ToString()), 400)); }
            }
        }

        /// <summary>
        /// Stream one volume into another: wimlib captures the source to a pipe and a second wimlib applies it,
        /// so nothing is written anywhere but the target. Progress is read from the capture side.
        /// </summary>
        void Pipe(string from, string to, bool snapshot, long expectBytes, int percentFrom, int percentTo)
        {
            ProcessStartInfo capture = new ProcessStartInfo(wimlib);
            capture.Arguments = "capture " + Quote(from) + " - Clone --compress=none" + (snapshot ? " --snapshot" : "");
            ProcessStartInfo apply = new ProcessStartInfo(wimlib, "apply - 1 " + Quote(to));
            foreach (ProcessStartInfo i in new ProcessStartInfo[] { capture, apply })
            {
                i.UseShellExecute = false;
                i.CreateNoWindow = true;
                i.RedirectStandardError = true;
            }
            capture.EnvironmentVariables["WIMLIB_DISABLE_QUERY_FILE_LAYOUT"] = "1";
            capture.RedirectStandardOutput = true;
            apply.RedirectStandardInput = true;
            apply.RedirectStandardOutput = true;
            status.Note("> wimlib-imagex " + capture.Arguments + " | wimlib-imagex " + apply.Arguments);

            using (Process c = Process.Start(capture))
            using (Process a = Process.Start(apply))
            {
                StringBuilder captureSaid = new StringBuilder(), applySaid = new StringBuilder();
                long moved = 0;
                Stopwatch clock = Stopwatch.StartNew();
                Thread captureLog = Reader(c.StandardError, captureSaid);
                Thread applyLog = Reader(a.StandardError, applySaid);
                Thread applyOut = Reader(a.StandardOutput, applySaid);

                Exception pumpError = null;
                Thread pump = new Thread(delegate()
                {
                    try
                    {
                        byte[] buffer = new byte[4 * 1024 * 1024];
                        Stream input = c.StandardOutput.BaseStream, output = a.StandardInput.BaseStream;
                        int n;
                        while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            output.Write(buffer, 0, n);
                            Interlocked.Add(ref moved, n);
                        }
                        output.Close();
                    }
                    catch (Exception e) { pumpError = e; }
                });
                pump.IsBackground = true;
                pump.Start();

                while (!pump.Join(2000))
                {
                    long done = Interlocked.Read(ref moved);
                    double seconds = Math.Max(1, clock.Elapsed.TotalSeconds);
                    status.MbPerSecond = Math.Round(done / 1000000.0 / seconds, 1);
                    double share = expectBytes > 0 ? Math.Min(1.0, (double)done / expectBytes) : 0;
                    status.Percent = percentFrom + (int)((percentTo - percentFrom) * share);
                    status.SecondsLeft = share > 0.01 ? (int)(seconds / share - seconds) : -1;
                    status.Save();
                }
                c.WaitForExit();
                a.WaitForExit();
                captureLog.Join(3000); applyLog.Join(3000); applyOut.Join(3000);
                status.Note("capture ended " + c.ExitCode + ", apply ended " + a.ExitCode + ", " + Text.Bytes(Interlocked.Read(ref moved)) + " moved in " + (int)clock.Elapsed.TotalSeconds + " s");
                string warnings = Warnings(captureSaid.ToString() + "\n" + applySaid.ToString());
                if (warnings != "") { status.Note(warnings); }
                if (pumpError != null && (c.ExitCode != 0 || a.ExitCode != 0)) { status.Note("pipe: " + pumpError.Message); }
                if (c.ExitCode != 0) { throw new InvalidOperationException("Reading " + from + " failed (wimlib " + c.ExitCode + "): " + Run.Tail(LastLines(captureSaid.ToString()), 400)); }
                if (a.ExitCode != 0) { throw new InvalidOperationException("Writing " + to + " failed (wimlib " + a.ExitCode + "): " + Run.Tail(LastLines(applySaid.ToString()), 400)); }
            }
        }

        static string Quote(string path)
        {
            // A trailing backslash before a closing quote would escape the quote, so double it.
            return "\"" + (path.EndsWith("\\") ? path + "\\" : path) + "\"";
        }

        static Thread Reader(StreamReader reader, StringBuilder into)
        {
            Thread t = new Thread(delegate()
            {
                char[] buffer = new char[4096];
                int n;
                try
                {
                    while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        lock (into)
                        {
                            into.Append(buffer, 0, n);
                            if (into.Length > 200000) { into.Remove(0, into.Length - 100000); }
                        }
                    }
                }
                catch (IOException) { }
            });
            t.IsBackground = true;
            t.Start();
            return t;
        }

        static string LastLines(string said)
        {
            string[] lines = said.Replace('\r', '\n').Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int from = Math.Max(0, lines.Length - 6);
            return string.Join(" / ", lines, from, lines.Length - from);
        }

        static string Warnings(string said)
        {
            List<string> found = new List<string>();
            foreach (string line in said.Replace('\r', '\n').Split('\n'))
            {
                if (line.IndexOf("WARNING", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (found.Count < 12) { found.Add(line.Trim()); }
                }
            }
            return string.Join(" / ", found.ToArray());
        }

        /// <summary>
        /// The copy's registry remembers which disk was C:. Clearing those entries makes Windows hand out
        /// letters afresh on first start, so the new disk comes up as C:.
        /// </summary>
        void ClearMountedDevices(string winRoot)
        {
            string reg = Environment.SystemDirectory + @"\reg.exe";
            Ran load = Run.Tool(reg, "load HKLM\\DiskToolsClone " + Quote(winRoot + @"Windows\System32\config\SYSTEM"), status);
            if (!load.Ok) { throw new InvalidOperationException("Could not open the copy's registry."); }
            int cleared = 0;
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"DiskToolsClone\MountedDevices", true))
                {
                    if (key != null)
                    {
                        foreach (string name in key.GetValueNames()) { key.DeleteValue(name, false); cleared++; }
                    }
                }
            }
            finally
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Ran unload = Run.Tool(reg, "unload HKLM\\DiskToolsClone", status);
                if (!unload.Ok) { Thread.Sleep(2000); Run.Tool(reg, "unload HKLM\\DiskToolsClone", status); }
            }
            status.Note(cleared + " old drive-letter entries cleared");
        }
    }
}
