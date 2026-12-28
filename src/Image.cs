using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DiskTools
{
    /// <summary>
    /// Saving a Windows disk as an image folder (on an external disk or the NAS) and putting one back onto a disk.
    /// The folder holds windows.wim (the files, compressed; 7-Zip and DISM can open it), recovery.img (the
    /// recovery partition, sector for sector) and image.json (what it is an image of).
    /// </summary>
    public partial class Clone
    {
        public const string ImageFile = "windows.wim", RecoveryFile = "recovery.img", InfoFile = "image.json";

        /// <summary>Read an image folder's description. Throws when the folder is not a Disk Tools image.</summary>
        public static ImageInfo ReadImage(string folder)
        {
            string info = Path.Combine(folder, InfoFile);
            if (!File.Exists(info) || !File.Exists(Path.Combine(folder, ImageFile))) { throw new InvalidOperationException("\"" + folder + "\" is not a Disk Tools image folder (it needs " + InfoFile + " and " + ImageFile + ")."); }
            ImageInfo image = new JavaScriptSerializer().Deserialize<ImageInfo>(File.ReadAllText(info));
            if (image == null || image.WindowsUsed <= 0) { throw new InvalidOperationException(InfoFile + " in \"" + folder + "\" cannot be read."); }
            if (image.Extra == null) { image.Extra = new List<string>(); }
            return image;
        }

        /// <summary>The disk a folder is stored on, or -1 for a network folder or one that cannot be placed.</summary>
        public static int DiskOfFolder(string folder, List<DiskInfo> disks)
        {
            string full = Path.GetFullPath(folder);
            if (full.StartsWith(@"\\") || full.Length < 2 || full[1] != ':') { return -1; }
            string letter = full.Substring(0, 1).ToUpperInvariant();
            foreach (DiskInfo d in disks)
            {
                foreach (PartInfo p in d.Parts) { if (p.Letter.ToUpperInvariant() == letter) { return d.Number; } }
            }
            return -1;
        }

        public static long FolderFree(string folder)
        {
            try
            {
                string probe = folder;
                while (!Directory.Exists(probe))
                {
                    string parent = Path.GetDirectoryName(probe);
                    if (string.IsNullOrEmpty(parent)) { return -1; }
                    probe = parent;
                }
                long any, size, free;
                return GetDiskFreeSpaceEx(probe, out any, out size, out free) ? any : -1;
            }
            catch (Exception) { return -1; }
        }

        public static Verdict CheckImage(DiskInfo source, string folder, List<DiskInfo> disks) { return CheckImage(source, folder, disks, "fast"); }

        public static Verdict CheckImage(DiskInfo source, string folder, List<DiskInfo> disks, string compression)
        {
            Verdict v = Plan.Image(source, FolderFree(folder), DiskOfFolder(folder, disks) == source.Number, compression);
            AddHealth(source, v, "Save an image");
            if (Vss.RestartPending()) { v.Refusals.Add("Windows has updates waiting for a restart. Restart this PC, let the updates finish, then save the image."); }
            return v;
        }

        public static Verdict CheckRestore(string folder, DiskInfo target, List<DiskInfo> disks)
        {
            return Plan.Restore(ReadImage(folder), target, DiskOfFolder(folder, disks) == target.Number);
        }

        /// <summary>Save an image of a disk into a new folder under the one given. Returns true when saved and checked.</summary>
        public bool StartSave(int sourceNumber, string folder)
        {
            status.Job = "image";
            return Guarded(delegate() { Save(sourceNumber, folder); }, "Image saved and checked.");
        }

        /// <summary>Put a saved image onto a disk. Returns true when the disk is written and checked.</summary>
        public bool StartRestore(string folder, int targetNumber, string serialTyped)
        {
            status.Job = "restore";
            return Guarded(delegate() { Restore(folder, targetNumber, serialTyped); }, "Image restored. Fit the disk and start the PC from it.");
        }

        bool Guarded(Action work, string finished)
        {
            try
            {
                SetThreadExecutionState(0x80000001);
                using (OneJob()) { work(); }
                status.State = "done";
                status.Percent = 100;
                status.SecondsLeft = 0;
                status.Step(finished, 100);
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

        void Save(int sourceNumber, string folder)
        {
            status.Step("Checking the disk and the folder", 1);
            List<DiskInfo> disks = Disks.List();
            DiskInfo source = disks.Find(delegate(DiskInfo d) { return d.Number == sourceNumber; });
            if (source == null) { throw new InvalidOperationException("The disk is no longer there."); }
            if (!File.Exists(wimlib)) { throw new FileNotFoundException("wimlib is missing: " + wimlib); }
            try { Directory.CreateDirectory(folder); }
            catch (Exception e) { throw new InvalidOperationException("The folder \"" + folder + "\" cannot be reached or made: " + e.Message); }
            Verdict verdict = CheckImage(source, folder, disks, Compression);
            if (!verdict.Allowed) { throw new InvalidOperationException(string.Join(" ", verdict.Refusals.ToArray())); }
            if (source.Style != "GPT" && source.Style != "MBR") { throw new InvalidOperationException("Disk " + source.Number + " has no partition table Windows can read."); }
            bool live = source.IsWindowsDisk;      // a disk that is only plugged in (or any disk, from the boot USB) is read directly, no snapshot
            if (live && Vss.WindowsIsServicing()) { throw new InvalidOperationException("Windows is installing updates right now. Wait for it to finish (or restart), then save the image."); }

            PartInfo windows = source.Parts.Find(delegate(PartInfo p) { return p.Letter != "" && Directory.Exists(p.Letter + @":\Windows\System32\config"); });
            if (windows == null) { throw new InvalidOperationException("No Windows installation was found on Disk " + source.Number + "."); }
            PartInfo recovery = source.Parts.Find(delegate(PartInfo p) { return p.Type == "Recovery"; });
            foreach (PartInfo p in source.Parts)
            {
                if (p == windows || p == recovery || p.Type == "EFI system" || p.Type == "Reserved" || p.Type == "System Reserved" || (source.Style == "MBR" && p.IsActive && p.Size < 2048L * Mib)) { continue; }
                throw new InvalidOperationException("Disk " + source.Number + " has another partition (" + p.Describe() + "). This build saves a standard Windows layout only.");
            }

            string into = Path.Combine(folder, Safe(Environment.MachineName) + " " + DateTime.Now.ToString("yyyy-MM-dd HHmm"));
            if (Directory.Exists(into)) { throw new InvalidOperationException("\"" + into + "\" is already there. Wait a minute and try again."); }
            Directory.CreateDirectory(into);
            status.Note("Image folder: " + into);
            string image = Path.Combine(into, ImageFile);

            ImageInfo info = new ImageInfo();
            info.Tool = "Disk Tools " + Program.Version;
            info.Made = DateTime.Now.ToString("s");
            info.Computer = Environment.MachineName;
            info.WindowsName = Vss.WindowsName();
            info.Style = source.Style;
            info.DiskModel = source.Model;
            info.DiskSerial = source.Serial;
            info.DiskSize = source.Size;
            info.WindowsLabel = windows.Label;
            info.WindowsSize = windows.Size;
            info.WindowsUsed = windows.Used;

            status.Step("Saving Windows (" + Text.Bytes(windows.Used) + ")", 3);
            Dictionary<string, ulong> room = live ? Vss.Raise(windows.Letter, status) : new Dictionary<string, ulong>();
            List<string> skipped;
            captureCompress = Compression == "none" || Compression == "max" ? Compression : "fast";
            status.Note("Compression: " + (captureCompress == "none" ? "none (quickest, the image is as big as the files)" : captureCompress == "max" ? "smallest (slow)" : "fast (about half size)"));
            try { skipped = CaptureWithRetries(windows.Letter, image, 3, 78, live); }
            finally { Vss.Restore(room, status); }

            if (skipped.Count > 0)
            {
                Snapshot snap = live ? Snapshot.Create(windows.Letter, status) : null;
                string from = live ? snap.Device : windows.Letter + ":";
                try
                {
                    foreach (string path in skipped)
                    {
                        try
                        {
                            string to = Path.Combine(into, "extra") + path;
                            Directory.CreateDirectory(Path.GetDirectoryName(to));
                            File.Copy(from + path, to, true);
                            info.Extra.Add(path);
                            status.Report.Add("Saved separately (wimlib could not read it): " + path);
                        }
                        catch (Exception e) { status.Report.Add("NOT SAVED: " + path + " (" + e.Message + ")."); }
                    }
                }
                finally { if (snap != null) { snap.Dispose(); } }
            }

            if (recovery != null)
            {
                status.Step("Saving the recovery partition", 79);
                using (Raw from = Raw.OpenRead(Raw.PartitionPath(source.Number, recovery.Number)))
                using (FileStream to = new FileStream(Path.Combine(into, RecoveryFile), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                {
                    byte[] buffer = new byte[4 * 1024 * 1024];
                    for (long at = 0; at < recovery.Size; )
                    {
                        int count = (int)Math.Min(buffer.Length, recovery.Size - at);
                        from.Read(at, buffer, count);
                        to.Write(buffer, 0, count);
                        at += count;
                    }
                }
                info.RecoverySize = recovery.Size;
            }

            status.Step("Checking the image can be read back", 81);
            Wim("verify " + Quote(image), "Checking the image", 81, 99);

            File.WriteAllText(Path.Combine(into, InfoFile), new JavaScriptSerializer().Serialize(info), new UTF8Encoding(false));
            long bytes = 0;
            foreach (string file in Directory.GetFiles(into, "*", SearchOption.AllDirectories)) { bytes += new FileInfo(file).Length; }
            status.Report.Add("Saved Disk " + source.Number + " (" + source.Model + ", serial " + source.Serial + ") of " + Environment.MachineName + ".");
            status.Report.Add("Image folder: " + into);
            status.Report.Add("Windows: " + Text.Bytes(windows.Used) + " in use, saved as " + Text.Bytes(bytes) + ". The page file and hibernation file are not saved.");
            status.Report.Add(recovery == null ? "Recovery tools: the disk has no recovery partition." : "Recovery partition: saved.");
            status.Report.Add("The image was read back and checked.");
        }

        void Restore(string folder, int targetNumber, string serialTyped)
        {
            status.Step("Checking the image and the disk", 1);
            ImageInfo info = ReadImage(folder);
            List<DiskInfo> disks = Disks.List();
            DiskInfo target = disks.Find(delegate(DiskInfo d) { return d.Number == targetNumber; });
            if (target == null) { throw new InvalidOperationException("The disk is no longer there."); }
            if (!File.Exists(wimlib)) { throw new FileNotFoundException("wimlib is missing: " + wimlib); }
            Verdict verdict = Plan.Restore(info, target, DiskOfFolder(folder, disks) == target.Number);
            if (!verdict.Allowed) { throw new InvalidOperationException(string.Join(" ", verdict.Refusals.ToArray())); }
            if (!Plan.SerialConfirmed(target, serialTyped)) { throw new InvalidOperationException("The serial number typed does not match Disk " + target.Number + "."); }
            string recoveryImage = Path.Combine(folder, RecoveryFile);
            bool hasRecovery = info.RecoverySize > 0 && File.Exists(recoveryImage);
            status.Note("Image of " + info.Computer + " made " + info.Made + " (" + info.DiskModel + ", " + Text.Bytes(info.WindowsUsed) + " in use)");

            // The disk is laid out the way the PC it came from starts: MBR for an older BIOS PC, GPT for UEFI.
            bool bios = Layout == "bios" || (Layout != "uefi" && info.Style == "MBR");
            status.Note(bios ? "Layout: MBR, for a PC that starts the BIOS way" : "Layout: GPT, for a PC that starts the UEFI way");
            long totalMb = target.Size / Mib;
            long efiMb = bios ? 500 : 260;
            long recoveryMb = hasRecovery ? Math.Max(750, (info.RecoverySize + Mib - 1) / Mib) : 0;
            long windowsMb = totalMb - efiMb - (bios ? 0 : 16) - recoveryMb - 8;
            if (windowsMb * Mib < info.WindowsUsed + Plan.Margin / 2) { throw new InvalidOperationException("The disk is too small for this image once the boot and recovery partitions are made."); }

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
                StringBuilder script = new StringBuilder("select disk " + target.Number + "\r\n");
                foreach (PartInfo p in fresh.Parts) { script.Append("select partition " + p.Number + "\r\ndelete partition override\r\n"); }
                script.Append(SystemPartitionScript(bios, efiMb));
                script.Append("create partition primary size=" + windowsMb + "\r\nformat quick fs=ntfs" + (Safe(info.WindowsLabel) == "" ? "" : " label=\"" + Safe(info.WindowsLabel) + "\"") + "\r\n");
                if (hasRecovery) { script.Append("create partition primary\r\n"); }
                Run.Diskpart(script.ToString(), status);
                Thread.Sleep(1500);
                fresh = Fresh(target);
                PartInfo newEfi = NewSystem(fresh, bios);
                List<PartInfo> data = NewData(fresh, bios);
                if (newEfi == null || data.Count != (hasRecovery ? 2 : 1)) { throw new InvalidOperationException("The new partitions are not where they were expected. Stopped."); }
                efiPartition = newEfi.Number;
                windowsPartition = data[0].Number;
                if (hasRecovery) { recoveryPartition = data[1].Number; }

                winRoot = Mount(target.Number, windowsPartition, "windows");
                status.Step("Writing Windows to the disk (" + Text.Bytes(info.WindowsUsed) + ")", 5);
                Wim("apply " + Quote(Path.Combine(folder, ImageFile)) + " 1 " + Quote(winRoot), "Writing the disk", 5, 90);
                foreach (string path in info.Extra)
                {
                    try
                    {
                        string to = winRoot.TrimEnd('\\') + path;
                        Directory.CreateDirectory(Path.GetDirectoryName(to));
                        File.Copy(Path.Combine(folder, "extra") + path, to, true);
                    }
                    catch (Exception e) { status.Report.Add("NOT RESTORED: " + path + " (" + e.Message + "). Run sfc /scannow after the first start."); }
                }

                if (hasRecovery)
                {
                    status.Step("Writing the recovery partition", 91);
                    using (FileStream from = new FileStream(recoveryImage, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                    using (Raw to = Raw.OpenWrite(Raw.PartitionPath(target.Number, recoveryPartition)))
                    {
                        to.LockAndDismount();
                        if (to.Length() < from.Length) { throw new InvalidOperationException("The new recovery partition is smaller than the saved one."); }
                        byte[] buffer = new byte[4 * 1024 * 1024];
                        long at = 0;
                        while (at < from.Length)
                        {
                            int want = (int)Math.Min(buffer.Length, from.Length - at), got = 0;
                            while (got < want)
                            {
                                int n = from.Read(buffer, got, want - got);
                                if (n <= 0) { throw new IOException(RecoveryFile + " ended early."); }
                                got += n;
                            }
                            int padded = (got + 4095) / 4096 * 4096;
                            if (padded > got) { Array.Clear(buffer, got, padded - got); }
                            to.Write(at, buffer, padded);
                            at += got;
                        }
                        to.Flush();
                    }
                }

                bool winre = MakeBootable(target, efiPartition, recoveryPartition, winRoot, sysLetter, ref sysLettered, ref recRoot, bios);
                long size = 0, free = 0, any;
                GetDiskFreeSpaceEx(winRoot, out any, out size, out free);
                status.Report.Add("Restored the image of " + info.Computer + " (made " + info.Made.Replace('T', ' ') + ") to Disk " + target.Number + " (" + target.Model + ", serial " + target.Serial + ").");
                status.Report.Add("Windows: " + Text.Bytes(size - free) + " in use on a " + Text.Bytes(size) + " partition.");
                status.Report.Add("Boot files: written (UEFI).");
                status.Report.Add(!hasRecovery ? "Recovery tools: the image has no recovery partition." : winre ? "Recovery tools: restored. After the first start from this disk, turn them on: reagentc /enable (as administrator)." : "Recovery tools: the recovery partition was restored but holds no recovery image.");
            }
            finally
            {
                Unmount(winRoot);
                Unmount(recRoot);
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
    }
}
