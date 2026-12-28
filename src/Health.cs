using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Management;

namespace DiskTools
{
    /// <summary>
    /// Finds out what can be known about a disk's health without stressing it: the drive's own counters,
    /// Windows' error log, whether its volumes want a disk check, and a few timed reads spread over the disk.
    /// Nothing is written to the disk.
    /// </summary>
    public static class Health
    {
        const int SampleSpots = 48, SampleSize = 1024 * 1024, SlowMs = 1000;

        /// <summary>Gather the facts and judge them. sample: also do the timed test reads (a few seconds on a good disk).</summary>
        public static HealthVerdict Check(DiskInfo disk, bool sample)
        {
            string key = disk.Number + "|" + disk.Serial + "|" + sample;
            lock (recent)
            {
                KeyValuePair<DateTime, HealthVerdict> had;
                if (recent.TryGetValue(key, out had) && (DateTime.Now - had.Key).TotalSeconds < 120) { return had.Value; }
            }
            HealthVerdict verdict = Plan.Health(Gather(disk, sample));
            lock (recent) { recent[key] = new KeyValuePair<DateTime, HealthVerdict>(DateTime.Now, verdict); }
            return verdict;
        }

        /// <summary>Answers from the last two minutes, so the window can re-judge as the person types without reading the disk again.</summary>
        static readonly Dictionary<string, KeyValuePair<DateTime, HealthVerdict>> recent = new Dictionary<string, KeyValuePair<DateTime, HealthVerdict>>();

        public static HealthFacts Gather(DiskInfo disk, bool sample)
        {
            HealthFacts f = new HealthFacts();
            f.Disk = disk.Number;
            f.Model = disk.Model;
            f.Media = disk.Media;
            f.Bus = disk.Bus;
            f.WindowsHealth = disk.Health;
            f.Temperature = disk.Temperature;
            f.Wear = disk.Wear;
            f.PowerOnHours = disk.PowerOnHours;
            f.ReadErrorsUncorrected = disk.ReadErrorsUncorrected;
            try { Smart(disk, f); } catch (Exception) { }
            try { Events(disk, f); } catch (Exception) { }
            foreach (PartInfo p in disk.Parts)
            {
                if (p.Letter == "" || p.FileSystem == "") { continue; }
                try
                {
                    using (Raw volume = Raw.OpenRead(@"\\.\" + p.Letter + ":")) { if (volume.IsDirty()) { f.DirtyVolumes.Add(p.Letter); } }
                }
                catch (Exception) { }
            }
            if (sample && disk.Size > SampleSize * 4L && !disk.IsOffline) { Sample(disk, f); }
            return f;
        }

        /// <summary>The drive's failure flag and, for SATA drives, the three sector counts that matter (attributes 5, 197, 198).</summary>
        static void Smart(DiskInfo disk, HealthFacts f)
        {
            string pnp = "";
            foreach (ManagementObject d in Disks.Query(@"root\CIMV2", "SELECT Index, PNPDeviceID FROM Win32_DiskDrive"))
            {
                if (Convert.ToInt32(d["Index"]) == disk.Number) { pnp = Convert.ToString(d["PNPDeviceID"]); }
            }
            if (pnp == "") { return; }
            foreach (ManagementObject s in Disks.Query(@"root\WMI", "SELECT * FROM MSStorageDriver_FailurePredictStatus"))
            {
                if (!Same(Convert.ToString(s["InstanceName"]), pnp)) { continue; }
                f.SmartRead = true;
                f.PredictFailure = s["PredictFailure"] != null && Convert.ToBoolean(s["PredictFailure"]);
            }
            foreach (ManagementObject s in Disks.Query(@"root\WMI", "SELECT * FROM MSStorageDriver_FailurePredictData"))
            {
                if (!Same(Convert.ToString(s["InstanceName"]), pnp)) { continue; }
                byte[] data = s["VendorSpecific"] as byte[];
                if (data == null || data.Length < 362) { continue; }
                bool any = false;
                for (int at = 2; at + 12 <= 362; at += 12)
                {
                    int id = data[at];
                    if (id == 0) { continue; }
                    long raw = 0;
                    for (int b = 5; b >= 0; b--) { raw = (raw << 8) | data[at + 5 + b]; }
                    if (id == 5) { f.Reallocated = raw & 0xFFFFFFFF; any = true; }
                    else if (id == 197) { f.Pending = raw & 0xFFFFFFFF; any = true; }
                    else if (id == 198) { f.Uncorrectable = raw & 0xFFFFFFFF; any = true; }
                }
                if (any) { f.SmartRead = true; }
            }
        }

        static bool Same(string instance, string pnp)
        {
            return instance != null && instance.StartsWith(pnp, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Disk and file system errors Windows wrote to its System log for this disk in the last 30 days.</summary>
        static void Events(DiskInfo disk, HealthFacts f)
        {
            // Windows' log names a disk by its number, and a plugged-in disk's number is reused by the next one.
            // Only the disk Windows runs from keeps its number, so for any other disk look no further back than this start-up.
            long ms = f.EventDays * 86400000L;
            if (!disk.IsWindowsDisk)
            {
                ms = Math.Min(ms, (long)GetTickCount64());
                f.EventSpan = "since Windows was last started";
            }
            string xpath = "*[System[(EventID=7 or EventID=11 or EventID=51 or EventID=55 or EventID=153) and TimeCreated[timediff(@SystemTime) <= " + ms + "]]]";
            string device = @"\harddisk" + disk.Number + @"\";
            EventLogQuery query = new EventLogQuery("System", PathType.LogName, xpath);
            using (EventLogReader reader = new EventLogReader(query))
            {
                f.EventsRead = true;
                int seen = 0;
                for (EventRecord e = reader.ReadEvent(); e != null && seen < 5000; e = reader.ReadEvent(), seen++)
                {
                    using (e)
                    {
                        string provider = (e.ProviderName ?? "").ToLowerInvariant();
                        bool ntfs = provider == "ntfs" || provider == "microsoft-windows-ntfs";
                        if (provider != "disk" && !ntfs) { continue; }
                        if (!Mentions(e, device, disk, ntfs)) { continue; }
                        if (ntfs) { if (e.Id == 55) { f.FileSystemEvents++; } }
                        else if (e.Id == 7) { f.BadBlockEvents++; }
                        else if (e.Id == 51 || e.Id == 153) { f.RetryEvents++; }
                        else if (e.Id == 11) { f.ControllerEvents++; }
                    }
                }
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern ulong GetTickCount64();

        static bool Mentions(EventRecord e, string device, DiskInfo disk, bool ntfs)
        {
            foreach (EventProperty p in e.Properties)
            {
                string text = p.Value as string;
                if (text == null) { continue; }
                string lower = text.ToLowerInvariant();
                if (lower.Contains(device) || lower.EndsWith(@"\harddisk" + disk.Number)) { return true; }
                if (ntfs)
                {
                    foreach (PartInfo part in disk.Parts)
                    {
                        if (part.Letter != "" && lower.Trim().StartsWith(part.Letter.ToLowerInvariant() + ":")) { return true; }
                    }
                }
            }
            return false;
        }

        /// <summary>Read 1 MB at 48 places spread evenly over the disk and time each. A good disk answers each in well under a second.</summary>
        static void Sample(DiskInfo disk, HealthFacts f)
        {
            Raw raw;
            try { raw = Raw.OpenRead(@"\\.\PhysicalDrive" + disk.Number); }
            catch (Exception) { return; }
            using (raw)
            {
                byte[] buffer = new byte[SampleSize];
                long span = disk.Size - SampleSize * 2L;
                Stopwatch whole = Stopwatch.StartNew();
                for (int i = 0; i < SampleSpots; i++)
                {
                    long offset = span / (SampleSpots - 1) * i / SampleSize * SampleSize;
                    Stopwatch clock = Stopwatch.StartNew();
                    f.SampleReads++;
                    try { raw.Read(offset, buffer, SampleSize); }
                    catch (Exception) { f.SampleFailed++; }
                    int took = (int)clock.ElapsedMilliseconds;
                    if (took > f.SampleSlowestMs) { f.SampleSlowestMs = took; }
                    if (took >= SlowMs) { f.SampleSlow++; }
                    // A disk this unwell should not be pushed further by a health check.
                    if (f.SampleFailed >= 3 || whole.ElapsedMilliseconds > 60000) { break; }
                }
            }
        }
    }
}
