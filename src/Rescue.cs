using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Text;
using System.Threading;

namespace DiskTools
{
    /// <summary>What a rescue folder says about itself (rescue.json), so a later run can carry on with the same disk.</summary>
    public class RescueInfo
    {
        public string Tool = "";
        public string Started = "";
        public string Computer = "";
        public string DiskModel = "";
        public string DiskSerial = "";
        public long DiskSize;
    }

    public partial class Clone
    {
        public const string RescueImage = "disk.vhd", RescueMapFile = "rescue.map", RescueInfoFile = "rescue.json", DamagedFile = "damaged-files.txt", StopFile = "STOP.txt";

        public static readonly string GlobalStopFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"DiskTools\" + StopFile);

        public static Verdict CheckRescue(DiskInfo source, string folder, List<DiskInfo> disks)
        {
            return Plan.Rescue(source, FolderFree(folder), DiskOfFolder(folder, disks) == source.Number);
        }

        /// <summary>One rescue at a time on a PC: the stop file under ProgramData is shared.</summary>
        static IDisposable OneRescue()
        {
            Mutex mutex = new Mutex(false, @"Global\DiskToolsOneRescue");
            bool mine;
            try { mine = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { mine = true; }
            if (!mine)
            {
                mutex.Dispose();
                throw new InvalidOperationException("Another rescue is already running on this PC. Wait for it to finish or stop it first.");
            }
            return new Held(mutex);
        }

        /// <summary>Set by the window's Stop button. The job stops at the next safe point and can be carried on later.</summary>
        public volatile bool StopRequested;

        /// <summary>Copy a failing disk into a picture file. Returns true when it ran to its end or was stopped tidily.</summary>
        public bool StartRescue(int sourceNumber, string folder)
        {
            status.Job = "rescue";
            try
            {
                SetThreadExecutionState(0x80000001);
                RescueRun run = new RescueRun(status, delegate() { return StopRequested; });
                string finished;
                using (OneRescue()) { finished = run.Go(sourceNumber, folder); }
                status.State = "done";
                status.SecondsLeft = 0;
                status.Step(finished, status.Percent);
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
    }

    /// <summary>
    /// The rescue copier. Reads a failing disk in order of value (the file system's own records, people's files,
    /// program settings, then Windows and programs), in passes that take the easy parts first: forward skipping
    /// past trouble, back through what was skipped, then the edges of each bad patch, then sector by sector.
    /// Every read has a time limit. If the drive drops out it is rested and found again by its serial number.
    /// Progress is kept in a map file, so the job can stop and carry on. The old disk is only ever read.
    /// </summary>
    class RescueRun
    {
        const int Block = 1024 * 1024, SmallBlock = 64 * 1024;
        const int ReadTimeout = 20000, EdgeTimeout = 8000, SlowMs = 4000;
        const long MinSkip = 64 * 1024, MaxSkip = 64L * 1024 * 1024;
        static readonly string[] GroupNames = { "the file system's own records", "people's files", "program settings", "Windows and programs", "files Windows rebuilds" };

        class Stopped : Exception { }

        class Volume
        {
            public NtfsScan Scan;
            public long Offset;
            public string Name = "";
        }

        readonly Status status;
        readonly Func<bool> stop;
        byte[] buffer = new byte[Block];
        readonly List<Volume> volumes = new List<Volume>();
        readonly List<Extent>[] groups = new List<Extent>[5];
        readonly Stopwatch clock = Stopwatch.StartNew();

        DiskInfo source;
        string into, serial, model, pnp = "";
        long size;
        int unit = 512, sector = 512;
        RescueReader reader;
        RescueTarget target;
        RescueMap map;

        bool tookOffline;
        long skip = MinSkip, lastErrorAt = -1, lastGoodAt = -1, lastRecoverAt = -1;
        int blockNow = Block, goodInARow, timeouts, dropouts;
        long errors, slowReads, domain;
        long lastTick, lastSave, rateBytes, rateAt;
        double rate;
        string doing = "";

        public RescueRun(Status status, Func<bool> stop)
        {
            this.status = status;
            this.stop = stop;
            for (int g = 0; g < groups.Length; g++) { groups[g] = new List<Extent>(); }
        }

        public string Go(int sourceNumber, string folder)
        {
            status.Step("Checking the disk and the folder", 0);
            List<DiskInfo> disks = Disks.List();
            source = disks.Find(delegate(DiskInfo d) { return d.Number == sourceNumber; });
            if (source == null) { throw new InvalidOperationException("There is no disk " + sourceNumber + "."); }
            try { Directory.CreateDirectory(folder); }
            catch (Exception e) { throw new InvalidOperationException("The folder \"" + folder + "\" cannot be reached or made: " + e.Message); }
            Verdict verdict = Clone.CheckRescue(source, folder, disks);
            if (!verdict.Allowed) { throw new InvalidOperationException(string.Join(" ", verdict.Refusals.ToArray())); }
            serial = source.Serial; model = source.Model; size = source.Size;
            sector = source.LogicalSector;
            unit = Math.Min(4096, Math.Max(sector, source.PhysicalSector));
            size -= size % sector;
            pnp = PnpId(source.Number);

            bool resumed = FindFolder(folder);
            status.Note((resumed ? "Carrying on the rescue in " : "Rescue folder: ") + into);
            string mapPath = Path.Combine(into, Clone.RescueMapFile);
            map = resumed && File.Exists(mapPath) ? RescueMap.Load(mapPath, size) : new RescueMap(size);
            if (resumed) { status.Note("Already copied: " + Text.Bytes(map.Total(RescueMap.Good)) + ". Known bad: " + Text.Bytes(map.Total(RescueMap.Bad)) + "."); }
            string stopFile = Path.Combine(into, Clone.StopFile);
            if (File.Exists(stopFile)) { File.Delete(stopFile); }
            if (File.Exists(Clone.GlobalStopFile)) { File.Delete(Clone.GlobalStopFile); }

            target = new RescueTarget(Path.Combine(into, RescueTarget.FileNameFor(size)), size);
            // Keep Windows' own hands off the failing disk while it is copied. Nothing is written to the disk for this.
            if (!source.IsOffline)
            {
                tookOffline = Raw.SetOffline(source.Number, true);
                status.Note(tookOffline ? "Windows has been told to leave Disk " + source.Number + " alone (its drive letters are hidden until it is unplugged or the PC restarts)."
                    : "Windows would not set Disk " + source.Number + " aside, so keep its windows closed while it is copied.");
            }
            reader = RescueReader.Open(source.Number);
            bool wasStopped = false;
            try
            {
                try
                {
                    Layout();
                    Passes();
                }
                catch (Stopped) { wasStopped = true; }
                return Finish(wasStopped);
            }
            finally
            {
                try { target.Flush(); map.Save(mapPath, "Disk " + model + " serial " + serial); } catch (Exception) { }
                target.Dispose();
                CloseReader();
                // The old disk is deliberately NOT handed back to Windows here. The moment it is, Explorer opens it and
                // Windows starts tidying it (seen 23/12/2026), which a failing disk should be spared. It comes back by
                // itself when it is unplugged and plugged in again, or when the PC restarts.
            }
        }

        /// <summary>Use the folder of an unfinished rescue of this same disk if there is one, else make a new one.</summary>
        bool FindFolder(string folder)
        {
            System.Web.Script.Serialization.JavaScriptSerializer json = new System.Web.Script.Serialization.JavaScriptSerializer();
            List<string> candidates = new List<string>();
            candidates.Add(folder);
            try { candidates.AddRange(Directory.GetDirectories(folder)); } catch (Exception) { }
            foreach (string candidate in candidates)
            {
                string infoPath = Path.Combine(candidate, Clone.RescueInfoFile);
                if (!File.Exists(infoPath)) { continue; }
                try
                {
                    RescueInfo had = json.Deserialize<RescueInfo>(File.ReadAllText(infoPath));
                    if (had != null && had.DiskSerial == serial && had.DiskSize == size && had.DiskModel == model) { into = candidate; return true; }
                }
                catch (Exception) { }
            }
            string tail = source.SerialTail();
            into = Path.Combine(folder, "Rescue " + Clean(model) + (tail == "" ? "" : " " + Clean(tail)) + " " + DateTime.Now.ToString("yyyy-MM-dd HHmm"));
            Directory.CreateDirectory(into);
            RescueInfo info = new RescueInfo();
            info.Tool = "Disk Tools " + Program.Version;
            info.Started = DateTime.Now.ToString("s");
            info.Computer = Environment.MachineName;
            info.DiskModel = model; info.DiskSerial = serial; info.DiskSize = size;
            File.WriteAllText(Path.Combine(into, Clone.RescueInfoFile), json.Serialize(info), new UTF8Encoding(false));
            return false;
        }

        static string Clean(string text)
        {
            StringBuilder b = new StringBuilder();
            foreach (char c in text) { if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_') { b.Append(c); } }
            return b.ToString().Trim();
        }

        static string PnpId(int number)
        {
            try
            {
                foreach (ManagementObject d in Disks.Query(@"root\CIMV2", "SELECT Index, PNPDeviceID FROM Win32_DiskDrive"))
                {
                    if (Convert.ToInt32(d["Index"]) == number) { return Convert.ToString(d["PNPDeviceID"]); }
                }
            }
            catch (Exception) { }
            return "";
        }

        // ---------------------------------------------------------------- what to copy, in what order

        long Down(long value) { return value - value % unit; }
        long Up(long value) { return Down(value + unit - 1); }

        void Layout()
        {
            Say("Reading the disk's layout");
            List<Extent> edges = new List<Extent>();
            edges.Add(new Extent(0, Math.Min(size, 1024 * 1024)));
            // The spare partition table is at the very end. A file that is not sparse would have to be filled
            // with zeros up to there first, so in that case the end is left to its turn.
            if (target.Sparse && size > 4 * 1024 * 1024) { edges.Add(new Extent(Down(size - 1024 * 1024), size - Down(size - 1024 * 1024))); }
            Thorough(edges);
            groups[NtfsScan.GroupMeta].AddRange(edges);
            if (!target.Sparse && size > 4 * 1024 * 1024) { groups[NtfsScan.GroupLast].Add(new Extent(Down(size - 1024 * 1024), size - Down(size - 1024 * 1024))); }

            if (source.Parts.Count == 0)
            {
                status.Note("Windows cannot see any partitions on this disk, so the whole disk is copied from start to end.");
                groups[NtfsScan.GroupRest].Add(new Extent(0, size));
            }
            foreach (PartInfo part in source.Parts)
            {
                if (part.Size <= 0 || part.Offset < 0 || part.Offset >= size) { continue; }
                Prepare(part);
            }
            for (int g = 0; g < groups.Length; g++) { groups[g] = Extents.Tidy(groups[g]); }
            // Nothing is counted or copied twice: each group gives up what a more valuable group already holds.
            List<Extent> taken = groups[0];
            for (int g = 1; g < groups.Length; g++)
            {
                int order = g == NtfsScan.GroupRest ? NtfsScan.GroupLast : g == NtfsScan.GroupLast ? NtfsScan.GroupRest : g;
                groups[order] = Extents.Subtract(groups[order], taken);
                List<Extent> both = new List<Extent>(taken);
                both.AddRange(groups[order]);
                taken = Extents.Tidy(both);
            }
            domain = Extents.Total(taken);
            for (int g = 0; g < groups.Length; g++)
            {
                if (groups[g].Count > 0) { status.Note("To copy, " + GroupNames[g] + ": " + Text.Bytes(Extents.Total(groups[g]))); }
            }
            status.Note("In all " + Text.Bytes(domain) + " of the " + Text.Bytes(size) + " disk. Empty space is not read.");
        }

        void Prepare(PartInfo part)
        {
            long partEnd = Math.Min(size, part.Offset + part.Size);
            long partStart = Down(part.Offset);
            string label = part.Type + (part.Letter != "" ? " " + part.Letter + ":" : "") + " (" + Text.Bytes(part.Size) + ")";
            List<Extent> head = new List<Extent>();
            head.Add(new Extent(partStart, Math.Min(partEnd - partStart, 64 * 1024)));
            Thorough(head);
            groups[NtfsScan.GroupMeta].AddRange(head);

            ReadAt readCopy = delegate(long offset, byte[] into2, int count)
            {
                long at = part.Offset + offset;
                if (offset < 0 || at + count > partEnd) { return false; }
                long from = Down(at), to = Up(at + count);
                if (map.TotalIn(RescueMap.Good, from, to - from) != to - from) { return false; }
                return target.Read(at, into2, count);
            };

            byte[] boot = new byte[512];
            bool bootRead = readCopy(0, boot, 512);
            NtfsScan scan = bootRead ? NtfsScan.FromBoot(boot) : null;
            if (scan == null)
            {
                bool locked = bootRead && Encoding.ASCII.GetString(boot, 3, 8) == "-FVE-FS-";
                int g = part.Size <= 4L * 1024 * 1024 * 1024 ? NtfsScan.GroupMeta : NtfsScan.GroupRest;
                groups[g].Add(new Extent(partStart, Up(partEnd) > size ? size - partStart : Up(partEnd) - partStart));
                status.Note(label + ": " + (locked ? "BitLocker is on, so the whole partition is copied as it is. Unlock the copy afterwards with the recovery key."
                    : !bootRead ? "its first sector cannot be read, so the whole partition is copied."
                    : "not NTFS, so the whole partition is copied."));
                return;
            }

            // The first records of the file table say where the rest of it is. NTFS keeps a spare copy of them.
            List<Extent> first = new List<Extent>();
            first.Add(new Extent(Down(part.Offset + scan.MftLcn * scan.BytesPerCluster), Math.Max(64 * 1024, scan.RecordSize * 16)));
            if (scan.MirrorLcn > 0 && scan.MirrorLcn < scan.TotalClusters) { first.Add(new Extent(Down(part.Offset + scan.MirrorLcn * scan.BytesPerCluster), Math.Max(unit, Up(scan.RecordSize * 4)))); }
            first = Clip(first, partStart, partEnd);
            Thorough(first);
            groups[NtfsScan.GroupMeta].AddRange(first);
            if (!scan.FindTable(readCopy))
            {
                groups[NtfsScan.GroupRest].Add(new Extent(partStart, partEnd - partStart));
                status.Note(label + ": the start of its file table cannot be read, so the whole partition is copied and files cannot be put in order of value.");
                return;
            }

            Say("Copying the file table of " + label);
            List<Extent> table = new List<Extent>();
            foreach (Extent e in scan.MftRuns) { table.Add(new Extent(part.Offset + e.Start * scan.BytesPerCluster, e.Count * scan.BytesPerCluster)); }
            foreach (Extent e in scan.BitmapRuns) { table.Add(new Extent(part.Offset + e.Start * scan.BytesPerCluster, e.Count * scan.BytesPerCluster)); }
            table = Clip(Extents.Tidy(table), partStart, partEnd);
            Thorough(table);
            groups[NtfsScan.GroupMeta].AddRange(table);

            Say("Reading the list of files on " + label);
            scan.ReadTable(readCopy, null);
            // A file table that carries on in its own later records: copy the new parts and read again.
            for (int again = 0; again < 4; again++)
            {
                List<Extent> more = new List<Extent>();
                foreach (Extent e in scan.MftRuns) { more.Add(new Extent(part.Offset + e.Start * scan.BytesPerCluster, e.Count * scan.BytesPerCluster)); }
                more = Clip(Extents.Subtract(Extents.Tidy(more), Extents.Tidy(table)), partStart, partEnd);
                if (more.Count == 0) { break; }
                Thorough(more);
                groups[NtfsScan.GroupMeta].AddRange(more);
                table.AddRange(more);
                scan.ReadTable(readCopy, null);
            }

            List<Extent>[] mine = new List<Extent>[5];
            for (int g = 0; g < 5; g++) { mine[g] = new List<Extent>(); }
            foreach (NtfsRun run in scan.Runs)
            {
                mine[scan.GroupOf(run.Record)].Add(new Extent(part.Offset + run.Lcn * scan.BytesPerCluster, run.Clusters * scan.BytesPerCluster));
            }
            List<Extent> used = scan.UsedClusters(readCopy);
            if (used == null)
            {
                mine[NtfsScan.GroupRest].Add(new Extent(partStart, partEnd - partStart));
                status.Note(label + ": its map of used space cannot be found, so the whole partition is copied (people's files still first).");
            }
            else
            {
                foreach (Extent e in used) { mine[NtfsScan.GroupRest].Add(new Extent(part.Offset + e.Start * scan.BytesPerCluster, e.Count * scan.BytesPerCluster)); }
            }
            for (int g = 0; g < 5; g++) { groups[g].AddRange(Clip(Extents.Tidy(mine[g]), partStart, partEnd)); }

            Volume volume = new Volume();
            volume.Scan = scan; volume.Offset = part.Offset; volume.Name = label;
            volumes.Add(volume);
            status.Note(label + ": " + scan.RecordsRead + " file records read" + (scan.RecordsUnreadable > 0 ? ", " + scan.RecordsUnreadable + " could not be read" : "") + ".");
        }

        /// <summary>Keep stretches inside from..to and on whole sectors of the size we read in.</summary>
        List<Extent> Clip(List<Extent> list, long from, long to)
        {
            List<Extent> result = new List<Extent>();
            foreach (Extent e in list)
            {
                long start = Math.Max(Down(e.Start), Down(from)), end = Math.Min(Math.Min(Up(e.Start + e.Count), Up(to)), size);
                if (end > start) { result.Add(new Extent(start, end - start)); }
            }
            return Extents.Tidy(result);
        }

        // ---------------------------------------------------------------- the passes

        void Passes()
        {
            int[] order = { NtfsScan.GroupMeta, NtfsScan.GroupUser, NtfsScan.GroupAppData, NtfsScan.GroupRest, NtfsScan.GroupLast };
            foreach (int g in order)
            {
                if (groups[g].Count == 0) { continue; }
                map.Pass = 1;
                Say("Copying " + GroupNames[g]);
                Forward(groups[g]);
                map.Pass = 2;
                Say("Going back for the parts of " + GroupNames[g] + " that were skipped");
                Backward(groups[g]);
                map.Pass = 3;
                Say("Finding the edges of the bad patches in " + GroupNames[g]);
                Trim(groups[g]);
            }
            foreach (int g in order)
            {
                if (g == NtfsScan.GroupLast || groups[g].Count == 0) { continue; }
                long waiting = 0;
                foreach (Extent e in groups[g]) { waiting += map.TotalIn(RescueMap.Unscraped, e.Start, e.Count); }
                if (waiting == 0) { continue; }
                map.Pass = 4;
                Say("Reading the bad patches in " + GroupNames[g] + " one sector at a time (" + Text.Bytes(waiting) + ")");
                Scrape(groups[g]);
            }
        }

        /// <summary>Everything at once for a few precious stretches: forward, back, edges, sector by sector.</summary>
        void Thorough(List<Extent> extents)
        {
            Forward(extents);
            Backward(extents);
            Trim(extents);
            Scrape(extents);
        }

        void Good(long start, int count)
        {
            try { target.Write(start, buffer, count); }
            catch (IOException e)
            {
                throw new InvalidOperationException("The copy could not be written (" + e.Message.Trim() + "). If the folder's disk is full, make room and run Rescue again with the same folder: it carries on.");
            }
            map.Set(start, count, RescueMap.Good);
            lastGoodAt = start;
            rateBytes += count;
        }

        void AfterBigRead(bool ok, long start)
        {
            if (ok && reader.LastMs <= SlowMs)
            {
                if (++goodInARow >= 32) { blockNow = Block; }
                return;
            }
            if (ok) { slowReads++; } else { errors++; }
            goodInARow = 0;
            blockNow = SmallBlock;
        }

        void Forward(List<Extent> extents)
        {
            foreach (Extent e in extents)
            {
                long pos = e.Start, end = e.Start + e.Count, start, count;
                while (map.Next(RescueMap.Untried, pos, end, blockNow, out start, out count))
                {
                    if (lastErrorAt >= 0 && Math.Abs(start - lastErrorAt) > 2 * MaxSkip) { skip = MinSkip; }
                    ReadResult r = Read(start, (int)count, ReadTimeout);
                    bool ok = r == ReadResult.Ok;
                    if (ok) { Good(start, (int)count); } else { map.Set(start, count, RescueMap.Untrimmed); }
                    AfterBigRead(ok, start);
                    if (ok && reader.LastMs <= SlowMs) { pos = start + count; skip = MinSkip; }
                    else { lastErrorAt = start; pos = start + count + skip; skip = Math.Min(skip * 2, MaxSkip); }
                    map.Position = start;
                    Tick();
                }
            }
        }

        void Backward(List<Extent> extents)
        {
            skip = MinSkip;
            for (int i = extents.Count - 1; i >= 0; i--)
            {
                long from = extents[i].Start, pos = extents[i].Start + extents[i].Count, start, count;
                while (map.Previous(RescueMap.Untried, from, pos, blockNow, out start, out count))
                {
                    if (lastErrorAt >= 0 && Math.Abs(start - lastErrorAt) > 2 * MaxSkip) { skip = MinSkip; }
                    ReadResult r = Read(start, (int)count, ReadTimeout);
                    bool ok = r == ReadResult.Ok;
                    if (ok) { Good(start, (int)count); } else { map.Set(start, count, RescueMap.Untrimmed); }
                    AfterBigRead(ok, start);
                    if (ok && reader.LastMs <= SlowMs) { pos = start; skip = MinSkip; }
                    else { lastErrorAt = start; pos = start - skip; skip = Math.Min(skip * 2, MaxSkip); }
                    map.Position = start;
                    Tick();
                }
            }
            // Whatever both directions jumped over is read now with no more skipping.
            foreach (Extent e in extents)
            {
                long pos = e.Start, end = e.Start + e.Count, start, count;
                while (map.Next(RescueMap.Untried, pos, end, SmallBlock, out start, out count))
                {
                    ReadResult r = Read(start, (int)count, ReadTimeout);
                    if (r == ReadResult.Ok) { Good(start, (int)count); } else { map.Set(start, count, RescueMap.Untrimmed); errors++; }
                    pos = start + count;
                    map.Position = start;
                    Tick();
                }
            }
        }

        /// <summary>Read each failed stretch a sector at a time from both ends until each end hits the bad part.</summary>
        void Trim(List<Extent> extents)
        {
            foreach (Extent e in extents)
            {
                long pos = e.Start, end = e.Start + e.Count, start, count;
                while (map.Next(RescueMap.Untrimmed, pos, end, long.MaxValue, out start, out count))
                {
                    long a = start, b = start + count;
                    while (a < b)
                    {
                        int n = (int)Math.Min(unit, b - a);
                        bool ok = Read(a, n, EdgeTimeout) == ReadResult.Ok;
                        if (ok) { Good(a, n); } else { map.Set(a, n, RescueMap.Bad); }
                        a += n;
                        Tick();
                        if (!ok) { break; }
                    }
                    while (b > a)
                    {
                        int n = (int)Math.Min(unit, b - a);
                        bool ok = Read(b - n, n, EdgeTimeout) == ReadResult.Ok;
                        if (ok) { Good(b - n, n); } else { map.Set(b - n, n, RescueMap.Bad); }
                        b -= n;
                        Tick();
                        if (!ok) { break; }
                    }
                    if (b > a) { map.Set(a, b - a, RescueMap.Unscraped); }
                    pos = start + count;
                }
            }
        }

        void Scrape(List<Extent> extents)
        {
            foreach (Extent e in extents)
            {
                long pos = e.Start, end = e.Start + e.Count, start, count;
                while (map.Next(RescueMap.Unscraped, pos, end, unit, out start, out count))
                {
                    if (Read(start, (int)count, EdgeTimeout) == ReadResult.Ok) { Good(start, (int)count); } else { map.Set(start, count, RescueMap.Bad); }
                    pos = start + count;
                    map.Position = start;
                    Tick();
                }
            }
        }

        // ---------------------------------------------------------------- reading, and what to do when the drive drops out

        /// <summary>One read into the buffer. Comes back Ok or Failed; a drive that drops out is waited for inside here.</summary>
        ReadResult Read(long offset, int count, int timeout)
        {
            while (true)
            {
                if (StopAsked()) { throw new Stopped(); }
                ReadResult r = reader.Read(offset, buffer, count, timeout);
                if (r == ReadResult.Ok) { timeouts = 0; return r; }
                if (r == ReadResult.Failed) { return r; }
                if (r == ReadResult.TimedOut)
                {
                    // One slow answer is a bad patch. Three in a row may be the whole drive: ask it for something it could read before.
                    if (++timeouts < 3 || Probe()) { if (timeouts >= 3) { timeouts = 0; } return ReadResult.Failed; }
                }
                // Gone, hung, or not answering at all.
                // After a hang Windows may still write into the old buffer one day, so it is never used again.
                if (r == ReadResult.Hung) { buffer = new byte[Block]; }
                bool sameSpot = lastRecoverAt == offset;
                lastRecoverAt = offset;
                Recover();
                timeouts = 0;
                if (sameSpot)
                {
                    // This very place took the drive down twice. Leave it and move well away.
                    skip = MaxSkip;
                    return ReadResult.Failed;
                }
            }
        }

        /// <summary>Stop was pressed in the window, or a STOP.txt was put in the rescue folder or in ProgramData\DiskTools (a remote page can do that).</summary>
        bool StopAsked()
        {
            return stop() || File.Exists(Path.Combine(into, Clone.StopFile)) || File.Exists(Clone.GlobalStopFile);
        }

        bool Probe()
        {
            byte[] small = new byte[unit];
            long at = lastGoodAt >= 0 ? lastGoodAt : 0;
            return reader.Read(at, small, unit, 10000) == ReadResult.Ok;
        }

        void CloseReader()
        {
            RescueReader old = reader;
            reader = null;
            if (old == null) { return; }
            // Closing a handle with a stuck read on it can itself wait, so it is done to one side.
            Thread closer = new Thread(delegate() { try { old.Dispose(); } catch (Exception) { } });
            closer.IsBackground = true;
            closer.Start();
        }

        /// <summary>
        /// The cool-down ladder. 1: rest the drive, longer each time, and look for it again by serial number.
        /// 2: ask Windows to restart the device. 3: run the power-cycle script if the workshop has set one up.
        /// 4: ask the person to unplug it, wait and plug it back in. It stays on step 4 until the drive is back.
        /// </summary>
        void Recover()
        {
            dropouts++;
            string was = doing;
            try { target.Flush(); map.Save(Path.Combine(into, Clone.RescueMapFile), "Disk " + model + " serial " + serial); } catch (Exception) { }
            CloseReader();
            int[] rests = { 30, 60, 180, 300 };
            int rest = rests[Math.Min(dropouts - 1, rests.Length - 1)];
            status.Note("The old drive stopped answering (time " + dropouts + "). Resting it for " + rest + " s.");
            Wait(rest, "The old drive stopped answering. Letting it rest, then carrying on");
            if (Reopen()) { Back(was); return; }

            status.Note("The drive is still not answering. Asking Windows to restart it.");
            Say("Asking Windows to restart the old drive");
            if (pnp != "") { Run.Tool("pnputil.exe", "/restart-device \"" + pnp + "\"", status); }
            Run.Tool("pnputil.exe", "/scan-devices", status);
            for (int i = 0; i < 12; i++) { Wait(5, "Waiting for the old drive to come back"); if (Reopen()) { Back(was); return; } }

            string script = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"DiskTools\power-cycle.cmd");
            if (File.Exists(script))
            {
                status.Note("Switching the drive's power off and on (power-cycle.cmd).");
                Say("Switching the old drive's power off and on");
                Run.Tool("cmd.exe", "/c \"\"" + script + "\" \"" + serial + "\"\"", null);
                for (int i = 0; i < 24; i++) { Wait(5, "Waiting for the old drive to come back"); if (Reopen()) { Back(was); return; } }
            }

            status.Note("The drive has not come back by itself. Waiting for someone to unplug it, wait a minute, and plug it back in.");
            while (true)
            {
                Wait(5, "WAITING FOR YOU: unplug the old drive, wait a minute, then plug it back in. The copy carries on by itself");
                if (Reopen()) { Back(was); return; }
            }
        }

        void Back(string was)
        {
            status.Note("The drive is answering again. Carrying on.");
            Say(was);
        }

        void Wait(int seconds, string why)
        {
            for (int left = seconds; left > 0; left--)
            {
                if (StopAsked()) { throw new Stopped(); }
                status.Phase = why + (seconds > 5 ? " (" + left + " s)" : "") + ".";
                status.MbPerSecond = 0;
                status.SecondsLeft = -1;
                if (left % 2 == 0) { status.Save(); }
                Thread.Sleep(1000);
            }
        }

        /// <summary>Find the disk again by serial number and size (its disk number may have changed) and check it reads.</summary>
        bool Reopen()
        {
            try
            {
                List<DiskInfo> disks = Disks.ListBare();
                DiskInfo found = disks.Find(delegate(DiskInfo d)
                {
                    return !d.IsWindowsDisk && d.Size - d.Size % sector == size && d.Model == model && d.Serial == serial;
                });
                if (found == null) { return false; }
                RescueReader fresh = RescueReader.Open(found.Number);
                byte[] small = new byte[unit];
                long at = lastGoodAt >= 0 ? lastGoodAt : 0;
                if (fresh.Read(at, small, unit, 15000) != ReadResult.Ok) { fresh.Dispose(); return false; }
                reader = fresh;
                // A drive that was unplugged comes back with its drive letters showing again.
                if (tookOffline && !found.IsOffline) { Raw.SetOffline(found.Number, true); }
                source = found;
                pnp = PnpId(found.Number);
                return true;
            }
            catch (Exception) { return false; }
        }

        // ---------------------------------------------------------------- progress and the end

        void Say(string what)
        {
            doing = what;
            status.Phase = what;
            status.Note(what);
        }

        void Tick()
        {
            long ms = clock.ElapsedMilliseconds;
            if (ms - lastTick < 2000) { return; }
            lastTick = ms;
            if (ms - rateAt >= 10000 || rateAt == 0)
            {
                if (rateAt > 0) { rate = rateBytes / 1000000.0 / Math.Max(1, (ms - rateAt) / 1000.0); }
                rateAt = ms; rateBytes = 0;
            }
            long good = map.Total(RescueMap.Good), bad = map.Total(RescueMap.Bad) + map.Total(RescueMap.Untrimmed) + map.Total(RescueMap.Unscraped);
            status.Phase = doing;
            status.MbPerSecond = Math.Round(rate, 1);
            if (domain > 0)
            {
                status.Percent = (int)Math.Min(99, good * 100 / domain);
                long left = Math.Max(0, domain - good - bad);
                status.SecondsLeft = rate > 0.05 ? (int)Math.Min(int.MaxValue, left / 1000000.0 / rate) : -1;
            }
            status.Rescued = good; status.Unreadable = bad; status.ToRescue = domain; status.Dropouts = dropouts;
            if (ms - lastSave >= 30000)
            {
                lastSave = ms;
                target.Flush();
                map.Save(Path.Combine(into, Clone.RescueMapFile), "Disk " + model + " serial " + serial);
            }
            status.Save();
        }

        string Finish(bool wasStopped)
        {
            Say(wasStopped ? "Stopping tidily" : "Finishing");
            target.Flush();
            map.Save(Path.Combine(into, Clone.RescueMapFile), "Disk " + model + " serial " + serial);
            bool mountable = target.Mountable;

            long good = 0, bad = 0, untried = 0;
            List<Extent> all = new List<Extent>();
            foreach (List<Extent> g in groups) { all.AddRange(g); }
            foreach (Extent e in Extents.Tidy(all))
            {
                good += map.TotalIn(RescueMap.Good, e.Start, e.Count);
                untried += map.TotalIn(RescueMap.Untried, e.Start, e.Count);
                bad += e.Count - map.TotalIn(RescueMap.Good, e.Start, e.Count) - map.TotalIn(RescueMap.Untried, e.Start, e.Count);
            }
            if (domain == 0) { domain = good + bad + untried; }
            status.Rescued = good; status.Unreadable = bad; status.ToRescue = domain; status.Dropouts = dropouts;
            status.Percent = domain > 0 ? (int)(good * 100 / domain) : 0;

            List<string> report = status.Report;
            report.Add("Old disk: " + model + ", serial " + serial + ", " + Text.Bytes(size) + ".");
            report.Add("Copied " + Text.Bytes(good) + " of " + Text.Bytes(domain) + (domain > 0 ? " (" + (good * 100.0 / domain).ToString("0.##") + "%)" : "") + ". Empty space was not read.");
            if (bad > 0) { report.Add("Could not be read" + (wasStopped ? " so far" : "") + ": " + Text.Bytes(bad) + "."); }
            if (untried > 0) { report.Add("Not tried yet: " + Text.Bytes(untried) + ". Run Rescue again with the same folder to carry on."); }
            if (bad == 0 && untried == 0) { report.Add("Every part that holds files was read."); }
            if (dropouts > 0) { report.Add("The drive stopped answering " + dropouts + " time" + (dropouts == 1 ? "" : "s") + " and was rested each time."); }
            Damaged(report);
            if (tookOffline) { report.Add("Windows is still leaving the old disk alone (Disk Management shows it Offline). Unplug it now. It shows up normally again the next time it is plugged in."); }
            report.Add("The copy: " + target.Path);
            if (mountable) { report.Add("To see the files: unplug the old disk first, then double-click disk.vhd (or Disk Management, Action, Attach VHD) and it shows up as a drive. Run any disk check on that copy, never on the old disk."); }
            else if (target.IsFile) { report.Add("This disk is too big for a picture Windows can mount (the limit is 2,040 GB), so the copy is a plain picture of the disk (disk.img). 7-Zip can open it to get files out."); }
            report.Add("Rescue folder: " + into);
            if (wasStopped) { return "Rescue stopped. Run it again with the same folder to carry on."; }
            return bad == 0 && untried == 0 ? "Rescue finished: everything was read." : "Rescue finished. Some parts could not be read; see the list.";
        }

        /// <summary>Name the files that have parts which were not read, people's files first.</summary>
        void Damaged(List<string> report)
        {
            if (volumes.Count == 0) { return; }
            List<KeyValuePair<string, long>>[] byGroup = new List<KeyValuePair<string, long>>[5];
            for (int g = 0; g < 5; g++) { byGroup[g] = new List<KeyValuePair<string, long>>(); }
            int unreadableRecords = 0;
            foreach (Volume v in volumes)
            {
                unreadableRecords += v.Scan.RecordsUnreadable;
                Dictionary<int, long> missing = new Dictionary<int, long>();
                foreach (NtfsRun run in v.Scan.Runs)
                {
                    long start = v.Offset + run.Lcn * v.Scan.BytesPerCluster, length = run.Clusters * v.Scan.BytesPerCluster;
                    // Only parts that were tried and failed count as missing. Parts not reached yet are simply not copied yet.
                    long lost = length - map.TotalIn(RescueMap.Good, start, length) - map.TotalIn(RescueMap.Untried, start, length);
                    if (lost <= 0) { continue; }
                    long sum; missing.TryGetValue(run.Record, out sum);
                    missing[run.Record] = sum + lost;
                }
                foreach (KeyValuePair<int, long> m in missing)
                {
                    byGroup[v.Scan.GroupOf(m.Key)].Add(new KeyValuePair<string, long>(v.Scan.PathOf(m.Key) + (v.Scan.IsFolder(m.Key) ? "  (folder listing)" : ""), m.Value));
                }
            }
            int total = 0;
            StringBuilder text = new StringBuilder();
            text.Append("Files with parts that were not read from " + model + " serial " + serial + "\r\n");
            text.Append("Made " + DateTime.Now.ToString("dd/MM/yyyy HH:mm") + ". The missing parts are zeros in the copy.\r\n");
            for (int g = 0; g < 5; g++)
            {
                if (byGroup[g].Count == 0) { continue; }
                byGroup[g].Sort(delegate(KeyValuePair<string, long> a, KeyValuePair<string, long> b) { return string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase); });
                text.Append("\r\n" + GroupNames[g].ToUpperInvariant() + " (" + byGroup[g].Count + ")\r\n");
                foreach (KeyValuePair<string, long> f in byGroup[g]) { text.Append(Text.Bytes(f.Value).PadLeft(9) + " missing  " + f.Key + "\r\n"); }
                total += byGroup[g].Count;
            }
            if (unreadableRecords > 0) { text.Append("\r\n" + unreadableRecords + " file records could not be read at all, so some files may be missing without being named here.\r\n"); }
            string path = Path.Combine(into, Clone.DamagedFile);
            if (total == 0 && unreadableRecords == 0)
            {
                if (File.Exists(path)) { File.Delete(path); }
                report.Add("No file has a missing part.");
                return;
            }
            File.WriteAllText(path, text.ToString(), new UTF8Encoding(true));
            report.Add("Files with a missing part: " + total + " (" + byGroup[NtfsScan.GroupUser].Count + " of them people's files). The list is in " + Clone.DamagedFile + ".");
            if (unreadableRecords > 0) { report.Add(unreadableRecords + " file records could not be read, so some files may be missing without being named."); }
            int shown = 0;
            foreach (KeyValuePair<string, long> f in byGroup[NtfsScan.GroupUser])
            {
                if (shown++ >= 20) { report.Add("... and " + (byGroup[NtfsScan.GroupUser].Count - 20) + " more."); break; }
                report.Add("  " + f.Key + " (" + Text.Bytes(f.Value) + " missing)");
            }
        }
    }
}
