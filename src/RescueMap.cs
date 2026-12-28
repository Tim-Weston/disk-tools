using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DiskTools
{
    /// <summary>
    /// Which parts of a failing disk have been copied, which failed, and which have not been tried.
    /// Kept as a list of stretches that covers the whole disk with no gaps. Saved in the same text layout
    /// GNU ddrescue uses for its map file, so a rescue started here can be carried on with ddrescue.
    /// </summary>
    public class RescueMap
    {
        /// <summary>Not tried yet.</summary>
        public const char Untried = '?';
        /// <summary>Copied.</summary>
        public const char Good = '+';
        /// <summary>A big read failed here; the edges have not been found yet.</summary>
        public const char Untrimmed = '*';
        /// <summary>The middle of a failed stretch, waiting to be read one sector at a time.</summary>
        public const char Unscraped = '/';
        /// <summary>Read one sector at a time and it failed.</summary>
        public const char Bad = '-';

        class Region
        {
            public long Start, Size;
            public char State;
            public long End { get { return Start + Size; } }
        }

        readonly List<Region> regions = new List<Region>();
        public readonly long Length;
        public long Position;
        public int Pass = 1;

        public RescueMap(long length)
        {
            Length = length;
            Region all = new Region();
            all.Start = 0; all.Size = length; all.State = Untried;
            regions.Add(all);
        }

        public int Count { get { return regions.Count; } }

        /// <summary>The index of the stretch holding this position.</summary>
        int IndexOf(long position)
        {
            int low = 0, high = regions.Count - 1;
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                if (regions[mid].Start <= position) { low = mid; } else { high = mid - 1; }
            }
            return low;
        }

        public char StateAt(long position)
        {
            if (position < 0 || position >= Length) { return Good; }
            return regions[IndexOf(position)].State;
        }

        /// <summary>Mark start..start+size with one state, splitting and joining stretches as needed.</summary>
        public void Set(long start, long size, char state)
        {
            if (start < 0) { size += start; start = 0; }
            if (start + size > Length) { size = Length - start; }
            if (size <= 0) { return; }
            long end = start + size;
            int i = IndexOf(start);
            Region first = regions[i];
            if (first.Start < start)
            {
                Region tail = new Region();
                tail.Start = start; tail.Size = first.End - start; tail.State = first.State;
                first.Size = start - first.Start;
                regions.Insert(++i, tail);
            }
            while (i < regions.Count && regions[i].Start < end)
            {
                Region r = regions[i];
                if (r.End > end)
                {
                    Region rest = new Region();
                    rest.Start = end; rest.Size = r.End - end; rest.State = r.State;
                    r.Size = end - r.Start;
                    regions.Insert(i + 1, rest);
                }
                r.State = state;
                i++;
            }
            int from = Math.Max(0, IndexOf(start) - 1);
            while (from + 1 < regions.Count && regions[from].Start < end + 1)
            {
                if (regions[from].State == regions[from + 1].State)
                {
                    regions[from].Size += regions[from + 1].Size;
                    regions.RemoveAt(from + 1);
                }
                else { from++; }
            }
        }

        /// <summary>
        /// The first stretch in from..limit that is in this state, cut to at most max bytes. False when there is none.
        /// </summary>
        public bool Next(char state, long from, long limit, long max, out long start, out long size)
        {
            start = 0; size = 0;
            if (from < 0) { from = 0; }
            if (limit > Length) { limit = Length; }
            if (from >= limit) { return false; }
            for (int i = IndexOf(from); i < regions.Count && regions[i].Start < limit; i++)
            {
                Region r = regions[i];
                if (r.State != state) { continue; }
                start = Math.Max(r.Start, from);
                size = Math.Min(Math.Min(r.End, limit) - start, max);
                if (size > 0) { return true; }
            }
            return false;
        }

        /// <summary>The last stretch in from..limit that is in this state, cut to at most max bytes taken from its end.</summary>
        public bool Previous(char state, long from, long limit, long max, out long start, out long size)
        {
            start = 0; size = 0;
            if (from < 0) { from = 0; }
            if (limit > Length) { limit = Length; }
            if (from >= limit) { return false; }
            for (int i = IndexOf(limit - 1); i >= 0 && regions[i].End > from; i--)
            {
                Region r = regions[i];
                if (r.State != state) { continue; }
                long end = Math.Min(r.End, limit);
                long begin = Math.Max(r.Start, from);
                size = Math.Min(end - begin, max);
                start = end - size;
                if (size > 0) { return true; }
            }
            return false;
        }

        /// <summary>How many bytes are in this state, in the whole disk.</summary>
        public long Total(char state)
        {
            long sum = 0;
            foreach (Region r in regions) { if (r.State == state) { sum += r.Size; } }
            return sum;
        }

        /// <summary>How many bytes of from..from+size are in this state.</summary>
        public long TotalIn(char state, long from, long size)
        {
            long limit = Math.Min(Length, from + size), sum = 0;
            if (from < 0) { from = 0; }
            if (from >= limit) { return 0; }
            for (int i = IndexOf(from); i < regions.Count && regions[i].Start < limit; i++)
            {
                Region r = regions[i];
                if (r.State == state) { sum += Math.Min(r.End, limit) - Math.Max(r.Start, from); }
            }
            return sum;
        }

        /// <summary>Every stretch that is not copied, as start and size pairs. For the damaged-file list.</summary>
        public List<KeyValuePair<long, long>> NotGood(bool countUntried)
        {
            List<KeyValuePair<long, long>> list = new List<KeyValuePair<long, long>>();
            foreach (Region r in regions)
            {
                if (r.State == Good || (r.State == Untried && !countUntried)) { continue; }
                if (list.Count > 0 && list[list.Count - 1].Key + list[list.Count - 1].Value == r.Start)
                {
                    list[list.Count - 1] = new KeyValuePair<long, long>(list[list.Count - 1].Key, list[list.Count - 1].Value + r.Size);
                }
                else { list.Add(new KeyValuePair<long, long>(r.Start, r.Size)); }
            }
            return list;
        }

        /// <summary>Every stretch in one state, as start and size pairs.</summary>
        public List<KeyValuePair<long, long>> All(char state)
        {
            List<KeyValuePair<long, long>> list = new List<KeyValuePair<long, long>>();
            foreach (Region r in regions) { if (r.State == state) { list.Add(new KeyValuePair<long, long>(r.Start, r.Size)); } }
            return list;
        }

        public void Save(string path, string comment)
        {
            StringBuilder text = new StringBuilder();
            text.Append("# Mapfile. Created by Disk Tools (ddrescue layout)\n");
            if (!string.IsNullOrEmpty(comment)) { text.Append("# ").Append(comment.Replace("\n", " ")).Append('\n'); }
            text.Append("# current_pos  current_status  current_pass\n");
            text.Append("0x").Append(Position.ToString("X8")).Append("     ?               ").Append(Pass).Append('\n');
            text.Append("#      pos        size  status\n");
            foreach (Region r in regions)
            {
                text.Append("0x").Append(r.Start.ToString("X8")).Append("  0x").Append(r.Size.ToString("X8")).Append("  ").Append(r.State).Append('\n');
            }
            string temp = path + ".tmp";
            File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
            if (File.Exists(path)) { File.Replace(temp, path, path + ".bak"); } else { File.Move(temp, path); }
        }

        /// <summary>Read a saved map. Throws when the file is damaged or is for a disk of another size.</summary>
        public static RescueMap Load(string path, long length)
        {
            RescueMap map = new RescueMap(length);
            map.regions.Clear();
            bool gotStatus = false;
            long expect = 0;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line == "" || line[0] == '#') { continue; }
                string[] parts = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (!gotStatus)
                {
                    gotStatus = true;
                    map.Position = Hex(parts[0]);
                    int pass;
                    if (parts.Length > 2 && int.TryParse(parts[2], out pass)) { map.Pass = pass; }
                    continue;
                }
                if (parts.Length < 3 || parts[2].Length != 1 || "?+*/-".IndexOf(parts[2][0]) < 0) { throw new InvalidDataException("The rescue map has a line that cannot be read: " + line); }
                Region r = new Region();
                r.Start = Hex(parts[0]); r.Size = Hex(parts[1]); r.State = parts[2][0];
                if (r.Start != expect || r.Size <= 0) { throw new InvalidDataException("The rescue map has a gap or overlap at " + parts[0] + "."); }
                expect = r.End;
                map.regions.Add(r);
            }
            if (expect != length) { throw new InvalidDataException("The rescue map is for a disk of " + expect + " bytes, and this disk is " + length + " bytes."); }
            return map;
        }

        static long Hex(string text)
        {
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) { return long.Parse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture); }
            return long.Parse(text, CultureInfo.InvariantCulture);
        }
    }
}
