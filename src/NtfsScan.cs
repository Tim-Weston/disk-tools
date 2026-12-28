using System;
using System.Collections.Generic;
using System.Text;

namespace DiskTools
{
    /// <summary>Reads count bytes at a place in the volume. False when any of it could not be read.</summary>
    public delegate bool ReadAt(long offset, byte[] buffer, int count);

    /// <summary>One stretch of clusters and the file record that owns it.</summary>
    public struct NtfsRun
    {
        public long Lcn, Clusters;
        public int Record;
        public NtfsRun(long lcn, long clusters, int record) { Lcn = lcn; Clusters = clusters; Record = record; }
    }

    /// <summary>
    /// Our own reader for an NTFS volume's file table, so a failing disk can be copied in order of value
    /// (the file table, then people's files, then the rest) and so damaged areas can be named as files.
    /// It only ever reads; it works from whatever reader it is given, usually the copy made so far.
    /// </summary>
    public class NtfsScan
    {
        public const int GroupMeta = 0, GroupUser = 1, GroupAppData = 2, GroupRest = 3, GroupLast = 4;

        public int BytesPerSector, BytesPerCluster, RecordSize;
        public long TotalClusters, MftLcn, MirrorLcn;
        /// <summary>Where the file table itself lives, in order.</summary>
        public List<Extent> MftRuns = new List<Extent>();
        /// <summary>Where the map of used clusters lives.</summary>
        public List<Extent> BitmapRuns = new List<Extent>();
        public long BitmapBytes;
        /// <summary>Every stretch of clusters a file record owns.</summary>
        public List<NtfsRun> Runs = new List<NtfsRun>();
        public int Records, RecordsRead, RecordsUnreadable;

        long[] parent = new long[0];
        string[] name = new string[0];
        byte[] flags = new byte[0];
        sbyte[] group = new sbyte[0];

        const byte InUse = 1, IsDirectory = 2, Seen = 4;

        /// <summary>Read the boot sector. Null when this is not an NTFS volume (or its first sector is unreadable).</summary>
        public static NtfsScan Open(ReadAt read)
        {
            byte[] boot = new byte[512];
            if (!read(0, boot, 512)) { return null; }
            return FromBoot(boot);
        }

        public static NtfsScan FromBoot(byte[] boot)
        {
            if (boot.Length < 512 || Encoding.ASCII.GetString(boot, 3, 8) != "NTFS    ") { return null; }
            NtfsScan scan = new NtfsScan();
            scan.BytesPerSector = BitConverter.ToUInt16(boot, 0x0B);
            int perCluster = boot[0x0D];
            if (perCluster > 0x80) { perCluster = 1 << (256 - perCluster); }
            if (scan.BytesPerSector < 512 || scan.BytesPerSector > 4096 || perCluster == 0) { return null; }
            scan.BytesPerCluster = scan.BytesPerSector * perCluster;
            long sectors = BitConverter.ToInt64(boot, 0x28);
            scan.TotalClusters = sectors / perCluster;
            scan.MftLcn = BitConverter.ToInt64(boot, 0x30);
            scan.MirrorLcn = BitConverter.ToInt64(boot, 0x38);
            int perRecord = (sbyte)boot[0x40];
            scan.RecordSize = perRecord < 0 ? 1 << -perRecord : perRecord * scan.BytesPerCluster;
            if (scan.RecordSize < 512 || scan.RecordSize > 65536 || scan.MftLcn <= 0 || scan.MftLcn >= scan.TotalClusters) { return null; }
            return scan;
        }

        /// <summary>
        /// Find where the file table and the cluster map live, from the table's first records. Needs only the
        /// first 16 records to be readable. False when the table's own record is unreadable.
        /// </summary>
        public bool FindTable(ReadAt read)
        {
            byte[] record = new byte[RecordSize];
            if (!read(MftLcn * BytesPerCluster, record, RecordSize) || !Fix(record))
            {
                // NTFS keeps a spare copy of the table's first four records for exactly this.
                if (MirrorLcn <= 0 || MirrorLcn >= TotalClusters || !read(MirrorLcn * BytesPerCluster, record, RecordSize) || !Fix(record)) { return false; }
            }
            MftRuns.Clear();
            foreach (Extent e in DataRuns(record, 0x80)) { MftRuns.Add(e); }
            if (MftRuns.Count == 0) { return false; }
            long at;
            if (Locate(6, out at) && read(at, record, RecordSize) && Fix(record))
            {
                BitmapRuns = DataRuns(record, 0x80);
                BitmapBytes = RealSize(record, 0x80);
            }
            return true;
        }

        /// <summary>Where record number n is in the volume. False when the known part of the table does not reach it.</summary>
        bool Locate(long n, out long offset)
        {
            long want = n * RecordSize;
            foreach (Extent e in MftRuns)
            {
                long bytes = e.Count * BytesPerCluster;
                if (want < bytes) { offset = e.Start * BytesPerCluster + want; return true; }
                want -= bytes;
            }
            offset = 0;
            return false;
        }

        /// <summary>
        /// Read every file record: its name, its folder, and the clusters it owns. Records that cannot be read
        /// are counted and skipped; their files are still copied later as "the rest of the used space".
        /// </summary>
        public void ReadTable(ReadAt read, Action<int, int> progress)
        {
            long tableBytes = 0;
            foreach (Extent e in MftRuns) { tableBytes += e.Count * BytesPerCluster; }
            Records = (int)Math.Min(int.MaxValue / 2, tableBytes / RecordSize);
            parent = new long[Records];
            name = new string[Records];
            flags = new byte[Records];
            group = new sbyte[Records];
            for (int i = 0; i < Records; i++) { parent[i] = -1; group[i] = -1; }
            Runs.Clear();
            RecordsRead = 0; RecordsUnreadable = 0;

            int perChunk = Math.Max(1, (1024 * 1024) / RecordSize);
            byte[] chunk = new byte[perChunk * RecordSize];
            byte[] one = new byte[RecordSize];
            int index = 0;
            for (int run = 0; run < MftRuns.Count; run++)
            {
                // The table can grow into runs listed in its later records; MftRuns may get longer while we go.
                long runStart = MftRuns[run].Start * BytesPerCluster, runBytes = MftRuns[run].Count * BytesPerCluster;
                for (long done = 0; done + RecordSize <= runBytes && index < Records; )
                {
                    int count = (int)Math.Min(perChunk, (runBytes - done) / RecordSize);
                    count = Math.Min(count, Records - index);
                    if (read(runStart + done, chunk, count * RecordSize))
                    {
                        for (int i = 0; i < count; i++)
                        {
                            Buffer.BlockCopy(chunk, i * RecordSize, one, 0, RecordSize);
                            Take(index + i, one);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < count; i++)
                        {
                            if (read(runStart + done + (long)i * RecordSize, one, RecordSize)) { Take(index + i, one); }
                            else { RecordsUnreadable++; }
                        }
                    }
                    index += count;
                    done += (long)count * RecordSize;
                    if (progress != null) { progress(index, Records); }
                }
            }
        }

        void Take(int index, byte[] record)
        {
            if (record[0] != 'F' || record[1] != 'I' || record[2] != 'L' || record[3] != 'E') { return; }
            if (!Fix(record)) { RecordsUnreadable++; return; }
            RecordsRead++;
            int recordFlags = BitConverter.ToUInt16(record, 0x16);
            if ((recordFlags & 1) == 0) { return; }
            long baseRecord = BitConverter.ToInt64(record, 0x20) & 0xFFFFFFFFFFFFL;
            int owner = baseRecord != 0 && baseRecord < Records ? (int)baseRecord : index;
            if (baseRecord == 0)
            {
                flags[index] = (byte)(InUse | Seen | ((recordFlags & 2) != 0 ? IsDirectory : 0));
            }
            int at = BitConverter.ToUInt16(record, 0x14);
            int used = Math.Min(record.Length, BitConverter.ToInt32(record, 0x18));
            int bestSpace = -1;
            while (at + 16 <= used)
            {
                uint type = BitConverter.ToUInt32(record, at);
                int length = BitConverter.ToInt32(record, at + 4);
                if (type == 0xFFFFFFFF || length <= 0 || at + length > used) { break; }
                bool nonResident = record[at + 8] != 0;
                if (type == 0x30 && !nonResident && baseRecord == 0)
                {
                    int content = at + BitConverter.ToUInt16(record, at + 0x14);
                    if (content + 0x42 <= at + length)
                    {
                        int chars = record[content + 0x40], space = record[content + 0x41];
                        // Prefer the long name: a DOS-only name (2) is the worst choice.
                        int rank = space == 2 ? 0 : 1;
                        if (content + 0x42 + chars * 2 <= at + length && rank > bestSpace)
                        {
                            bestSpace = rank;
                            parent[index] = BitConverter.ToInt64(record, content) & 0xFFFFFFFFFFFFL;
                            name[index] = Encoding.Unicode.GetString(record, content + 0x42, chars * 2);
                        }
                    }
                }
                else if (nonResident && index != 8 && owner != 8)
                {
                    // Record 8 is the bad-cluster file: it "owns" the whole volume as a sparse stream, so it is left out.
                    bool tableData = owner == 0 && type == 0x80 && record[at + 9] == 0;
                    long startVcn = BitConverter.ToInt64(record, at + 0x10);
                    List<Extent> runs = RunList(record, at + BitConverter.ToUInt16(record, at + 0x20), at + length);
                    foreach (Extent e in runs) { Runs.Add(new NtfsRun(e.Start, e.Count, owner)); }
                    if (tableData && index != 0 && startVcn > 0)
                    {
                        // More of the file table itself, listed in a later record.
                        long known = 0;
                        foreach (Extent e in MftRuns) { known += e.Count; }
                        if (startVcn == known)
                        {
                            MftRuns.AddRange(runs);
                            long bytes = 0;
                            foreach (Extent e in MftRuns) { bytes += e.Count * BytesPerCluster; }
                            int more = (int)Math.Min(int.MaxValue / 2, bytes / RecordSize);
                            if (more > Records) { Grow(more); }
                        }
                    }
                }
                at += length;
            }
        }

        void Grow(int records)
        {
            int old = Records;
            Array.Resize(ref parent, records);
            Array.Resize(ref name, records);
            Array.Resize(ref flags, records);
            Array.Resize(ref group, records);
            for (int i = old; i < records; i++) { parent[i] = -1; group[i] = -1; }
            Records = records;
        }

        /// <summary>Undo NTFS's torn-write protection. False when the record was half written (or is damaged).</summary>
        bool Fix(byte[] record)
        {
            if (record[0] != 'F' || record[1] != 'I' || record[2] != 'L' || record[3] != 'E') { return false; }
            int offset = BitConverter.ToUInt16(record, 4), count = BitConverter.ToUInt16(record, 6);
            if (count < 2 || offset + count * 2 > record.Length || (count - 1) * 512 > record.Length) { return false; }
            for (int i = 1; i < count; i++)
            {
                int end = i * 512 - 2;
                if (record[end] != record[offset] || record[end + 1] != record[offset + 1]) { return false; }
                record[end] = record[offset + i * 2];
                record[end + 1] = record[offset + i * 2 + 1];
            }
            return true;
        }

        List<Extent> DataRuns(byte[] record, uint wanted)
        {
            List<Extent> list = new List<Extent>();
            int at = BitConverter.ToUInt16(record, 0x14), used = Math.Min(record.Length, BitConverter.ToInt32(record, 0x18));
            while (at + 16 <= used)
            {
                uint type = BitConverter.ToUInt32(record, at);
                int length = BitConverter.ToInt32(record, at + 4);
                if (type == 0xFFFFFFFF || length <= 0 || at + length > used) { break; }
                if (type == wanted && record[at + 8] != 0 && record[at + 9] == 0)
                {
                    list.AddRange(RunList(record, at + BitConverter.ToUInt16(record, at + 0x20), at + length));
                }
                at += length;
            }
            return list;
        }

        long RealSize(byte[] record, uint wanted)
        {
            int at = BitConverter.ToUInt16(record, 0x14), used = Math.Min(record.Length, BitConverter.ToInt32(record, 0x18));
            while (at + 16 <= used)
            {
                uint type = BitConverter.ToUInt32(record, at);
                int length = BitConverter.ToInt32(record, at + 4);
                if (type == 0xFFFFFFFF || length <= 0 || at + length > used) { break; }
                if (type == wanted && record[at + 8] != 0 && record[at + 9] == 0 && BitConverter.ToInt64(record, at + 0x10) == 0) { return BitConverter.ToInt64(record, at + 0x30); }
                at += length;
            }
            return 0;
        }

        /// <summary>Decode a run list into real (not sparse) stretches of clusters. Stops quietly at anything that makes no sense.</summary>
        List<Extent> RunList(byte[] record, int at, int end)
        {
            List<Extent> list = new List<Extent>();
            long lcn = 0;
            while (at < end && record[at] != 0)
            {
                int lengthSize = record[at] & 0x0F, offsetSize = record[at] >> 4;
                at++;
                if (lengthSize == 0 || lengthSize > 8 || offsetSize > 8 || at + lengthSize + offsetSize > end) { break; }
                long length = 0;
                for (int i = lengthSize - 1; i >= 0; i--) { length = (length << 8) | record[at + i]; }
                at += lengthSize;
                if (offsetSize > 0)
                {
                    long delta = (sbyte)record[at + offsetSize - 1];
                    for (int i = offsetSize - 2; i >= 0; i--) { delta = (delta << 8) | record[at + i]; }
                    at += offsetSize;
                    lcn += delta;
                    if (length <= 0 || lcn < 0 || lcn + length > TotalClusters) { break; }
                    list.Add(new Extent(lcn, length));
                }
            }
            return list;
        }

        /// <summary>The full path of a file record, or "(lost) name" when its folders cannot be followed.</summary>
        public string PathOf(int record)
        {
            List<string> parts = new List<string>();
            int at = record;
            for (int depth = 0; depth < 256; depth++)
            {
                if (at == 5) { parts.Reverse(); return "\\" + string.Join("\\", parts.ToArray()); }
                if (at < 0 || at >= Records || name[at] == null) { break; }
                parts.Add(name[at]);
                long up = parent[at];
                if (up < 0 || up >= Records) { break; }
                at = (int)up;
            }
            parts.Reverse();
            return "(lost) " + string.Join("\\", parts.ToArray());
        }

        public bool IsFolder(int record) { return record >= 0 && record < Records && (flags[record] & IsDirectory) != 0; }

        /// <summary>
        /// How valuable a record's clusters are: the file system's own records and folders first, then
        /// people's files, then program settings, then Windows and programs, then files Windows rebuilds itself.
        /// </summary>
        public int GroupOf(int record)
        {
            if (record < 0 || record >= Records) { return GroupRest; }
            if (group[record] >= 0) { return group[record]; }
            int result;
            if (record < 24 || (flags[record] & IsDirectory) != 0) { result = GroupMeta; }
            else
            {
                // Walk up to the root collecting the folder names, nearest first.
                List<string> up = new List<string>();
                long at = parent[record];
                bool rooted = false;
                for (int depth = 0; depth < 256 && at >= 0 && at < Records; depth++)
                {
                    if (at == 5) { rooted = true; break; }
                    if (name[at] == null) { break; }
                    up.Add(name[at]);
                    at = parent[at];
                }
                up.Reverse();
                result = GroupRest;
                if (rooted && up.Count == 0)
                {
                    string file = (name[record] ?? "").ToLowerInvariant();
                    if (file == "pagefile.sys" || file == "hiberfil.sys" || file == "swapfile.sys") { result = GroupLast; }
                }
                else if (rooted && (Is(up[0], "Users") || Is(up[0], "Documents and Settings")))
                {
                    result = GroupUser;
                    if (up.Count >= 3 && (Is(up[2], "AppData") || Is(up[2], "Application Data") || Is(up[2], "Local Settings"))) { result = GroupAppData; }
                }
            }
            group[record] = (sbyte)result;
            return result;
        }

        static bool Is(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        /// <summary>
        /// The used clusters, from the volume's own map. Parts of the map that cannot be read count as used,
        /// so nothing is left behind because of them. Null when the map's place is not known.
        /// </summary>
        public List<Extent> UsedClusters(ReadAt read)
        {
            if (BitmapRuns.Count == 0) { return null; }
            List<Extent> used = new List<Extent>();
            long cluster = 0, runStart = -1;
            byte[] block = new byte[BytesPerCluster];
            foreach (Extent e in BitmapRuns)
            {
                for (long c = 0; c < e.Count && cluster < TotalClusters; c++)
                {
                    bool ok = read((e.Start + c) * BytesPerCluster, block, BytesPerCluster);
                    for (int i = 0; i < BytesPerCluster && cluster < TotalClusters; i++)
                    {
                        byte b = ok ? block[i] : (byte)0xFF;
                        if (b == 0xFF && runStart >= 0) { cluster += 8; continue; }
                        if (b == 0 && runStart < 0) { cluster += 8; continue; }
                        for (int bit = 0; bit < 8 && cluster < TotalClusters; bit++, cluster++)
                        {
                            bool set = (b & (1 << bit)) != 0;
                            if (set && runStart < 0) { runStart = cluster; }
                            else if (!set && runStart >= 0) { used.Add(new Extent(runStart, cluster - runStart)); runStart = -1; }
                        }
                    }
                }
            }
            if (cluster > TotalClusters) { cluster = TotalClusters; }
            if (runStart >= 0) { used.Add(new Extent(runStart, cluster - runStart)); }
            return used;
        }
    }

    /// <summary>Sums on sorted lists of stretches.</summary>
    public static class Extents
    {
        /// <summary>Sort by start and join stretches that touch or overlap.</summary>
        public static List<Extent> Tidy(List<Extent> list)
        {
            List<Extent> sorted = new List<Extent>(list);
            sorted.Sort(delegate(Extent a, Extent b) { return a.Start.CompareTo(b.Start); });
            List<Extent> result = new List<Extent>();
            foreach (Extent e in sorted)
            {
                if (e.Count <= 0) { continue; }
                if (result.Count > 0 && e.Start <= result[result.Count - 1].Start + result[result.Count - 1].Count)
                {
                    Extent last = result[result.Count - 1];
                    long end = Math.Max(last.Start + last.Count, e.Start + e.Count);
                    result[result.Count - 1] = new Extent(last.Start, end - last.Start);
                }
                else { result.Add(e); }
            }
            return result;
        }

        /// <summary>What is in a but not in b. Both must be tidy.</summary>
        public static List<Extent> Subtract(List<Extent> a, List<Extent> b)
        {
            List<Extent> result = new List<Extent>();
            int j = 0;
            foreach (Extent e in a)
            {
                long start = e.Start, end = e.Start + e.Count;
                while (j < b.Count && b[j].Start + b[j].Count <= start) { j++; }
                int k = j;
                while (k < b.Count && b[k].Start < end)
                {
                    if (b[k].Start > start) { result.Add(new Extent(start, b[k].Start - start)); }
                    start = Math.Max(start, b[k].Start + b[k].Count);
                    k++;
                }
                if (start < end) { result.Add(new Extent(start, end - start)); }
            }
            return result;
        }

        public static long Total(List<Extent> list)
        {
            long sum = 0;
            foreach (Extent e in list) { sum += e.Count; }
            return sum;
        }
    }
}
