using System;
using System.Collections.Generic;

namespace DiskTools
{
    /// <summary>The answer to "may this job run on these disks": reasons it may not, and things the person should know.</summary>
    public class Verdict
    {
        public List<string> Refusals = new List<string>();
        public List<string> Warnings = new List<string>();
        public List<string> Notes = new List<string>();
        public bool Allowed { get { return Refusals.Count == 0; } }
    }

    /// <summary>The rules that decide which disks a job may read and which it may wipe. No disk is touched here.</summary>
    /// <summary>What an image folder says about itself (image.json).</summary>
    public class ImageInfo
    {
        public string Tool = "";
        public string Made = "";
        public string Computer = "";
        public string WindowsName = "";
        public string DiskModel = "";
        public string DiskSerial = "";
        /// <summary>"GPT" or "MBR": how the disk the image came from was laid out. Empty in images made before this was recorded (all GPT).</summary>
        public string Style = "";
        public long DiskSize;
        public string WindowsLabel = "";
        public long WindowsSize;
        public long WindowsUsed;
        public long RecoverySize;
        public List<string> Extra = new List<string>();
    }

    /// <summary>What was found out about one disk's health. -1 means "could not be read".</summary>
    public class HealthFacts
    {
        public int Disk;
        public string Model = "";
        public string Media = "";
        public string Bus = "";
        public string WindowsHealth = "";
        public bool SmartRead;
        public bool PredictFailure;
        public long Reallocated = -1;
        public long Pending = -1;
        public long Uncorrectable = -1;
        public long ReadErrorsUncorrected = -1;
        public int Temperature = -1;
        public int Wear = -1;
        public long PowerOnHours = -1;
        public int EventDays = 30;
        public string EventSpan = "in the last 30 days";
        public int BadBlockEvents;
        public int RetryEvents;
        public int ControllerEvents;
        public int FileSystemEvents;
        public bool EventsRead;
        public int SampleReads;
        public int SampleFailed;
        public int SampleSlow;
        public int SampleSlowestMs = -1;
        public List<string> DirtyVolumes = new List<string>();
    }

    /// <summary>The health answer: good, caution or failing, why, and what to do.</summary>
    public class HealthVerdict
    {
        public string Level = "good";
        public List<string> Reasons = new List<string>();
        public List<string> Facts = new List<string>();
        public string Advice = "";
        public bool Failing { get { return Level == "failing"; } }
    }

    public static class Plan
    {
        /// <summary>Room kept free on the target beyond the data, for boot files and Windows to breathe.</summary>
        public const long Margin = 12L * 1024 * 1024 * 1024;

        /// <summary>May this disk ever be wiped? The disk Windows runs from never may.</summary>
        public static string WhyNotATarget(DiskInfo target)
        {
            if (target.IsWindowsDisk) { return "Windows is running from this disk."; }
            if (target.IsMedia) { return "This is the boot USB this PC was started from."; }
            if (target.IsReadOnly) { return "This disk is set read-only."; }
            if (target.Bus == "Storage Spaces" || target.Bus == "RAID") { return "This is a " + target.Bus + " disk."; }
            if (target.Size <= 0) { return "Windows does not report a size for this disk."; }
            return "";
        }

        /// <summary>A healthy-disk clone of source onto target.</summary>
        public static Verdict Clone(DiskInfo source, DiskInfo target)
        {
            Verdict v = new Verdict();
            if (source.Number == target.Number) { v.Refusals.Add("The disk to copy from and the disk to copy to are the same disk."); return v; }
            string why = WhyNotATarget(target);
            if (why != "") { v.Refusals.Add("Disk " + target.Number + " cannot be the target: " + why); }

            SourceRules(source, v, "Clone");

            long need = source.UsedBytes() + Margin;
            if (target.Size > 0 && need > target.Size)
            {
                v.Refusals.Add("Not enough room: " + Text.Bytes(source.UsedBytes()) + " to copy plus " + Text.Bytes(Margin) + " spare will not fit on " + Text.Bytes(target.Size) + ".");
            }
            else if (target.Size > 0)
            {
                v.Notes.Add(Text.Bytes(source.UsedBytes()) + " will fit on the " + Text.Bytes(target.Size) + " disk. Windows gets the extra space.");
            }

            if (target.HoldsData()) { v.Warnings.Add("Disk " + target.Number + " holds files now: " + target.Contents() + "."); }
            if (target.Bus == "USB") { v.Notes.Add("The new disk is on USB. That is fine for the copy; it boots once fitted inside the PC."); }
            v.Notes.Add("The page file and hibernation file are not copied. Windows makes new ones.");
            v.Warnings.Add("Everything on Disk " + target.Number + " (" + target.Model + ", serial ending " + target.SerialTail() + ") will be erased.");
            return v;
        }

        /// <summary>What stops a disk being read as a healthy Windows disk, for a clone or an image.</summary>
        static void SourceRules(DiskInfo source, Verdict v, string job)
        {
            foreach (PartInfo p in source.Parts)
            {
                if (p.Type == "Dynamic disk") { v.Refusals.Add("Disk " + source.Number + " is a dynamic disk. " + job + " does not handle those."); break; }
                if (p.Type == "Storage Spaces") { v.Refusals.Add("Disk " + source.Number + " belongs to Storage Spaces. " + job + " does not handle those."); break; }
                if (p.Type == "Linux" || p.Type == "Linux swap") { v.Refusals.Add("Disk " + source.Number + " also holds Linux (dual boot). " + job + " would lose it, so it stops here."); break; }
            }
            foreach (PartInfo p in source.Parts)
            {
                string where = p.Letter != "" ? p.Letter + ":" : "a partition";
                if (p.BitLocker == "locked") { v.Refusals.Add("BitLocker has " + where + " locked. Unlock it on the BitLocker screen with its recovery key first."); }
                else if (p.BitLocker == "encrypting" || p.BitLocker == "decrypting" || p.BitLocker == "paused") { v.Refusals.Add("BitLocker is still " + p.BitLocker + " " + where + ". Let it finish first."); }
                else if (p.BitLocker == "on" || p.BitLocker == "suspended")
                {
                    // An unlocked BitLocker volume reads as ordinary files, so the copy comes out unencrypted.
                    v.Warnings.Add("BitLocker is on for " + where + ". The copy will NOT be encrypted. Turn BitLocker on again afterwards if the customer wants it, and keep their recovery key.");
                }
            }
            if (source.Style == "RAW") { v.Refusals.Add("Disk " + source.Number + " has no partition table Windows can read."); }
            if (source.Health != "" && source.Health != "Healthy")
            {
                v.Refusals.Add("Disk " + source.Number + " reports " + source.Health + ". Use Rescue a failing disk, not " + job + ".");
            }
        }

        /// <summary>Saving an image of source into a folder with this much room free (-1 when unknown).</summary>
        public static Verdict Image(DiskInfo source, long folderFree, bool folderOnSource) { return Image(source, folderFree, folderOnSource, "fast"); }

        /// <summary>compression: "none" (image as big as the files in use), "fast" (about half to three quarters), "max" (smallest).</summary>
        public static Verdict Image(DiskInfo source, long folderFree, bool folderOnSource, string compression)
        {
            Verdict v = new Verdict();
            SourceRules(source, v, "Save an image");
            if (folderOnSource) { v.Refusals.Add("The folder is on the disk being saved. Pick an external disk or the NAS."); }
            long likely = (long)(source.UsedBytes() * (compression == "none" ? 1.02 : compression == "max" ? 0.65 : 0.75));
            if (folderFree >= 0 && folderFree < likely) { v.Refusals.Add("Not enough room: the image may need " + Text.Bytes(likely) + " and the folder has " + Text.Bytes(folderFree) + " free."); }
            else if (folderFree >= 0) { v.Notes.Add("The image will take up to about " + Text.Bytes(likely) + "; the folder has " + Text.Bytes(folderFree) + " free."); }
            else { v.Warnings.Add("The folder's free space could not be read. The image may need " + Text.Bytes(likely) + "."); }
            v.Notes.Add("The page file and hibernation file are not saved. Windows makes new ones.");
            return v;
        }

        /// <summary>Putting a saved image onto target.</summary>
        public static Verdict Restore(ImageInfo image, DiskInfo target, bool folderOnTarget)
        {
            Verdict v = new Verdict();
            string why = WhyNotATarget(target);
            if (why != "") { v.Refusals.Add("Disk " + target.Number + " cannot be the target: " + why); }
            if (folderOnTarget) { v.Refusals.Add("The image is stored on Disk " + target.Number + " itself, which would be wiped."); }
            long need = image.WindowsUsed + image.RecoverySize + Margin;
            if (target.Size > 0 && need > target.Size) { v.Refusals.Add("Not enough room: the image holds " + Text.Bytes(image.WindowsUsed) + " and needs " + Text.Bytes(Margin) + " spare, which will not fit on " + Text.Bytes(target.Size) + "."); }
            else if (target.Size > 0) { v.Notes.Add(Text.Bytes(image.WindowsUsed) + " will fit on the " + Text.Bytes(target.Size) + " disk. Windows gets the extra space."); }
            if (target.HoldsData()) { v.Warnings.Add("Disk " + target.Number + " holds files now: " + target.Contents() + "."); }
            v.Warnings.Add("Everything on Disk " + target.Number + " (" + target.Model + ", serial ending " + target.SerialTail() + ") will be erased.");
            return v;
        }

        /// <summary>The stop rules. Failing: do not clone or image it the normal way, rescue it. Caution: may go on, told why.</summary>
        public static HealthVerdict Health(HealthFacts f)
        {
            HealthVerdict v = new HealthVerdict();
            List<string> bad = new List<string>(), care = new List<string>();

            if (f.WindowsHealth != "" && f.WindowsHealth != "Healthy") { bad.Add("Windows reports this disk as " + f.WindowsHealth + "."); }
            if (f.PredictFailure) { bad.Add("The drive itself says it is about to fail (SMART)."); }
            if (f.Pending > 0) { bad.Add(f.Pending + " sectors are waiting to be replaced (the drive could not read them)."); }
            if (f.Uncorrectable > 0) { bad.Add(f.Uncorrectable + " sectors could not be read or repaired."); }
            if (f.Reallocated >= 100) { bad.Add(f.Reallocated + " bad sectors have been replaced with spares. That many means the surface is going."); }
            else if (f.Reallocated > 0) { care.Add(f.Reallocated + " bad sectors have been replaced with spares."); }
            if (f.ReadErrorsUncorrected > 0) { care.Add("The drive counts " + f.ReadErrorsUncorrected + " reads it could not correct."); }
            if (f.SampleFailed > 0) { bad.Add(f.SampleFailed + " of " + f.SampleReads + " test reads across the disk failed."); }
            else if (f.SampleSlowestMs >= 3000 || f.SampleSlow >= 3) { care.Add("Some test reads were very slow (slowest " + (f.SampleSlowestMs / 1000.0).ToString("0.0") + " s). The drive may be struggling."); }
            if (f.BadBlockEvents > 0) { bad.Add("Windows logged a bad block on this disk " + f.BadBlockEvents + " time" + (f.BadBlockEvents == 1 ? "" : "s") + " " + f.EventSpan + "."); }
            if (f.RetryEvents >= 5) { care.Add("Windows had to retry reads or writes on this disk " + f.RetryEvents + " times " + f.EventSpan + "."); }
            if (f.ControllerEvents >= 5) { care.Add("Windows logged " + f.ControllerEvents + " controller errors for this disk " + f.EventSpan + " (cable, port or drive)."); }
            if (f.FileSystemEvents > 0) { care.Add("Windows logged file system damage on this disk " + f.FileSystemEvents + " time" + (f.FileSystemEvents == 1 ? "" : "s") + " " + f.EventSpan + "."); }
            foreach (string letter in f.DirtyVolumes) { care.Add(letter + ": is marked as needing a disk check."); }
            int hot = f.Media == "hard disk" ? 55 : 70;
            if (f.Temperature >= hot) { care.Add("The drive is hot (" + f.Temperature + " C). Let it cool or put a fan on it."); }
            if (f.Wear >= 90) { care.Add("The SSD has used " + f.Wear + "% of its rated life."); }

            if (bad.Count > 0)
            {
                v.Level = "failing";
                v.Advice = "Do not clone or image this disk the normal way and do not run a disk check on it. Use Rescue a failing disk.";
            }
            else if (care.Count > 0)
            {
                v.Level = "caution";
                v.Advice = "The job can run. If it stops on a read error, use Rescue a failing disk.";
            }
            else { v.Advice = "Nothing found that stops a clone or an image."; }
            v.Reasons.AddRange(bad);
            v.Reasons.AddRange(care);

            if (f.Temperature > 0) { v.Facts.Add("Temperature " + f.Temperature + " C"); }
            if (f.PowerOnHours >= 0) { v.Facts.Add("Powered on " + f.PowerOnHours + " hours"); }
            if (f.Wear >= 0) { v.Facts.Add("Wear " + f.Wear + "%"); }
            if (f.SmartRead) { v.Facts.Add("SMART: " + (f.Reallocated < 0 ? "no sector counts" : "replaced " + f.Reallocated + ", waiting " + Math.Max(0, f.Pending) + ", unreadable " + Math.Max(0, f.Uncorrectable))); }
            else { v.Facts.Add("SMART sector counts could not be read on this drive" + (f.Bus == "USB" ? " (common through a USB adapter)" : "") + "."); }
            if (f.SampleReads > 0) { v.Facts.Add(f.SampleReads + " test reads across the disk, slowest " + f.SampleSlowestMs + " ms"); }
            v.Facts.Add(f.EventsRead ? "Windows' error log was checked (" + f.EventSpan + ")" : "Windows' error log could not be read");
            return v;
        }

        /// <summary>Put a health answer into a job's verdict: failing stops it, caution warns.</summary>
        public static void ApplyHealth(HealthVerdict health, int disk, Verdict v, string job)
        {
            if (health.Failing)
            {
                v.Refusals.Add("Disk " + disk + " looks like it is failing: " + string.Join(" ", health.Reasons.ToArray()) + " Use Rescue a failing disk, not " + job + ".");
            }
            else
            {
                foreach (string reason in health.Reasons) { v.Warnings.Add("Disk " + disk + ": " + reason); }
            }
        }

        /// <summary>Rescuing a failing disk into a picture file in a folder with this much room free (-1 when unknown).</summary>
        public static Verdict Rescue(DiskInfo source, long folderFree, bool folderOnSource)
        {
            Verdict v = new Verdict();
            if (source.IsWindowsDisk) { v.Refusals.Add("Windows is running from Disk " + source.Number + ". A failing disk is rescued from another PC: take it out and connect it to a working PC (a USB dock is fine)."); }
            if (source.Size <= 0) { v.Refusals.Add("Windows does not report a size for Disk " + source.Number + "."); }
            if (folderOnSource) { v.Refusals.Add("The folder is on the disk being rescued. Pick another disk or the NAS."); }
            // Only what Windows can actually measure counts: a partition with no drive letter has no known figure.
            long used = 0;
            foreach (PartInfo p in source.Parts) { if (p.Used > 0) { used += p.Used; } }
            if (folderFree >= 0 && used > 0 && folderFree < used) { v.Refusals.Add("Not enough room: the disk holds " + Text.Bytes(used) + " and the folder has " + Text.Bytes(folderFree) + " free."); }
            else if (folderFree >= 0 && used > 0 && folderFree >= used + used / 4 + Margin) { v.Notes.Add("About " + Text.Bytes(used) + " to copy; the folder has " + Text.Bytes(folderFree) + " free."); }
            else if (folderFree >= 0 && folderFree < source.Size) { v.Warnings.Add("The folder has " + Text.Bytes(folderFree) + " free and the disk is " + Text.Bytes(source.Size) + ". The copy only takes the room of what is in use, but if Windows cannot say how much that is, it may not fit."); }
            else if (folderFree < 0) { v.Warnings.Add("The folder's free space could not be read. The copy may need up to " + Text.Bytes(source.Size) + "."); }
            foreach (PartInfo p in source.Parts)
            {
                if (p.BitLocker != "" && p.BitLocker != "off") { v.Notes.Add("BitLocker is on. The whole encrypted partition is copied as it is; unlock the copy afterwards with the recovery key."); break; }
            }
            v.Notes.Add("The old disk is only read. People's files are copied first, bad patches are skipped and gone back to, and the job can be stopped and carried on later.");
            return v;
        }

        /// <summary>
        /// Fixing the start-up files of, or adding drivers to, a Windows that is on this disk. Both change the disk,
        /// and neither can be done to the Windows that is running: the PC is started from something else (another
        /// Windows, a recovery stick) or the disk is plugged into another PC.
        /// </summary>
        public static Verdict Repair(DiskInfo disk, string job)
        {
            Verdict v = new Verdict();
            if (disk.IsWindowsDisk) { v.Refusals.Add("Windows is running from Disk " + disk.Number + ". " + job + " works on a disk Windows is not running from: plug the disk into another PC, or start this PC from a recovery stick."); }
            if (disk.IsReadOnly) { v.Refusals.Add("Disk " + disk.Number + " is set read-only."); }
            if (disk.IsOffline) { v.Refusals.Add("Disk " + disk.Number + " is offline. Bring it online in Disk Management first."); }
            if (disk.Style != "GPT" && disk.Style != "MBR") { v.Refusals.Add("Disk " + disk.Number + " has no partition table Windows can read."); }
            foreach (PartInfo p in disk.Parts)
            {
                if (p.BitLocker == "locked") { v.Refusals.Add("BitLocker has " + (p.Letter != "" ? p.Letter + ":" : "a partition") + " locked. Unlock it on the BitLocker screen with its recovery key first."); break; }
            }
            if (disk.Health != "" && disk.Health != "Healthy") { v.Refusals.Add("Disk " + disk.Number + " reports " + disk.Health + ". Rescue it first; do not write to a failing disk."); }
            v.Warnings.Add("This changes Disk " + disk.Number + " (" + disk.Model + ", serial ending " + disk.SerialTail() + "). The files on it are not touched, only Windows' start-up files or drivers.");
            return v;
        }

        /// <summary>Converting a disk from MBR to GPT where it stands, with Windows' own mbr2gpt. Files are kept.</summary>
        public static Verdict Convert(DiskInfo disk)
        {
            Verdict v = new Verdict();
            if (disk.Style == "GPT") { v.Refusals.Add("Disk " + disk.Number + " is already GPT."); return v; }
            if (disk.Style != "MBR") { v.Refusals.Add("Disk " + disk.Number + " has no partition table Windows can read."); return v; }
            if (disk.IsReadOnly) { v.Refusals.Add("Disk " + disk.Number + " is set read-only."); }
            if (disk.IsOffline) { v.Refusals.Add("Disk " + disk.Number + " is offline. Bring it online in Disk Management first."); }
            int primaries = 0;
            foreach (PartInfo p in disk.Parts)
            {
                if (p.Type == "Extended") { v.Refusals.Add("Disk " + disk.Number + " has an extended partition (logical drives). Windows' converter does not handle those; clone to a new disk as GPT instead."); }
                else { primaries++; }
                if (p.Type == "Dynamic disk" || p.Type == "Linux" || p.Type == "Linux swap") { v.Refusals.Add("Disk " + disk.Number + " holds a " + p.Type + " partition. Windows' converter does not handle that; clone to a new disk as GPT instead."); }
                if (p.BitLocker != "" && p.BitLocker != "off") { v.Refusals.Add("BitLocker is " + p.BitLocker + " on " + (p.Letter != "" ? p.Letter + ":" : "a partition") + ". Turn it off and let it finish decrypting before converting."); }
            }
            if (primaries > 3) { v.Refusals.Add("Disk " + disk.Number + " has " + primaries + " partitions. Windows' converter needs room for one more and allows at most 3; clone to a new disk as GPT instead."); }
            if (disk.Health != "" && disk.Health != "Healthy") { v.Refusals.Add("Disk " + disk.Number + " reports " + disk.Health + ". Do not convert a failing disk."); }
            v.Warnings.Add("Disk " + disk.Number + " (" + disk.Model + ", serial ending " + disk.SerialTail() + ") is changed where it stands. The files stay, but there is no undo: save an image first if the files matter.");
            v.Warnings.Add(disk.IsWindowsDisk ? "This is the disk Windows is running from. After converting, this PC only starts if its firmware is switched from Legacy/CSM to UEFI, and it must be a PC that can start the UEFI way."
                : "After converting, the disk only starts a PC whose firmware is set to UEFI (not Legacy/CSM).");
            v.Notes.Add("A safer way to get the same result: clone to a new disk and pick the GPT layout. The old disk is then untouched.");
            return v;
        }

        /// <summary>Does what the person typed match the end of the target's serial number?</summary>
        public static bool SerialConfirmed(DiskInfo target, string typed)
        {
            string tail = target.SerialTail();
            return tail != "" && string.Equals(tail, (typed ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
