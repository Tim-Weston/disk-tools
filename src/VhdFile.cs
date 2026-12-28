using System;
using System.IO;
using System.Text;

namespace DiskTools
{
    /// <summary>
    /// A picture of a disk in Microsoft's expandable ("dynamic") VHD layout: the file grows as parts of the disk are
    /// written and parts never written read back as zeros. Windows mounts it by itself (double-click, or Disk
    /// Management, Attach VHD). An ordinary file: no sparse-file support is needed, so it also works on exFAT and on
    /// a network share. Windows will not mount a plain picture kept small as a sparse file, which is why this is used.
    /// Limits of the format: disks up to 2,040 GB, 512-byte sectors.
    ///
    /// Layout: footer copy (512 bytes), header (1,024), block table (4 bytes a block), then the blocks as they are
    /// first written (each a 512-byte sector map followed by the block's data), then the footer again at the end.
    /// </summary>
    public sealed class VhdFile : IDisposable
    {
        public const long Largest = 2040L * 1024 * 1024 * 1024;
        const int BlockSize = 512 * 1024, MapSize = 512;
        const uint Unused = 0xFFFFFFFF;

        readonly FileStream file;
        readonly uint[] table;
        readonly long tableAt = 1536;
        readonly byte[] footer;
        long end;           // where the next block goes, and where the closing footer sits
        bool footerStale = true;

        public readonly long Length;

        /// <summary>Does this size of disk fit the format?</summary>
        public static bool Fits(long length) { return length > 0 && length <= Largest && length % 512 == 0; }

        /// <summary>Is this file already one of ours (or any expandable VHD)?</summary>
        public static bool IsVhd(string path)
        {
            try
            {
                using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] head = new byte[8];
                    return f.Read(head, 0, 8) == 8 && Encoding.ASCII.GetString(head) == "conectix";
                }
            }
            catch (IOException) { return false; }
        }

        public VhdFile(string path, long length)
        {
            if (!Fits(length)) { throw new ArgumentException("A VHD cannot hold a disk of " + length + " bytes."); }
            Length = length;
            int blocks = (int)((length + BlockSize - 1) / BlockSize);
            table = new uint[blocks];
            long tableBytes = ((long)blocks * 4 + 511) / 512 * 512;
            bool fresh = !File.Exists(path) || new FileInfo(path).Length == 0;
            file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1024 * 1024);
            if (fresh)
            {
                footer = MakeFooter(length);
                for (int i = 0; i < blocks; i++) { table[i] = Unused; }
                file.Position = 0;
                file.Write(footer, 0, 512);
                byte[] header = MakeHeader(blocks);
                file.Write(header, 0, header.Length);
                byte[] raw = new byte[tableBytes];
                for (int i = 0; i < raw.Length; i++) { raw[i] = 0xFF; }
                file.Write(raw, 0, raw.Length);
                end = tableAt + tableBytes;
                WriteFooter();
            }
            else
            {
                footer = new byte[512];
                file.Position = 0;
                ReadAll(footer, 512);
                if (Encoding.ASCII.GetString(footer, 0, 8) != "conectix" || Big(footer, 60, 4) != 3) { throw new InvalidDataException("\"" + path + "\" is not an expandable VHD made by Disk Tools. If it was made by an older build, start the rescue in a new folder."); }
                if (Big(footer, 48, 8) != length) { throw new InvalidDataException("\"" + path + "\" is a picture of a disk of another size."); }
                byte[] header = new byte[1024];
                ReadAll(header, 1024);
                if (Encoding.ASCII.GetString(header, 0, 8) != "cxsparse" || Big(header, 32, 4) != BlockSize || Big(header, 28, 4) != blocks || Big(header, 16, 8) != tableAt)
                {
                    throw new InvalidDataException("\"" + path + "\" has a VHD layout Disk Tools did not make.");
                }
                byte[] raw = new byte[tableBytes];
                file.Position = tableAt;
                ReadAll(raw, raw.Length);
                long last = tableAt + tableBytes;
                for (int i = 0; i < blocks; i++)
                {
                    table[i] = (uint)Big(raw, i * 4, 4);
                    if (table[i] != Unused) { last = Math.Max(last, (long)table[i] * 512 + MapSize + BlockSize); }
                }
                end = last;
                // A run that was cut off may have left the file short of its last block or without its closing footer.
                if (file.Length < end + 512) { file.SetLength(end + 512); }
                WriteFooter();
            }
        }

        void ReadAll(byte[] into, int count)
        {
            int done = 0;
            while (done < count)
            {
                int n = file.Read(into, done, count - done);
                if (n <= 0) { throw new InvalidDataException("The VHD file is cut short."); }
                done += n;
            }
        }

        public void Write(long offset, byte[] buffer, int count)
        {
            if (offset < 0 || offset + count > Length) { throw new ArgumentOutOfRangeException("offset"); }
            int done = 0;
            while (done < count)
            {
                long at = offset + done;
                int block = (int)(at / BlockSize), inside = (int)(at % BlockSize);
                int n = Math.Min(count - done, BlockSize - inside);
                if (table[block] == Unused) { Allocate(block); }
                file.Position = (long)table[block] * 512 + MapSize + inside;
                file.Write(buffer, done, n);
                done += n;
            }
        }

        void Allocate(int block)
        {
            long at = end;
            // Growing the file gives zeros, which is what the unwritten rest of a block must read as.
            file.SetLength(at + MapSize + BlockSize + 512);
            byte[] map = new byte[MapSize];
            for (int i = 0; i < MapSize; i++) { map[i] = 0xFF; }
            file.Position = at;
            file.Write(map, 0, MapSize);
            table[block] = (uint)(at / 512);
            byte[] entry = new byte[4];
            Put(entry, 0, table[block], 4);
            file.Position = tableAt + (long)block * 4;
            file.Write(entry, 0, 4);
            end = at + MapSize + BlockSize;
            footerStale = true;
        }

        /// <summary>Read back what was written; parts never written come back as zeros.</summary>
        public bool Read(long offset, byte[] buffer, int count)
        {
            if (offset < 0 || offset + count > Length) { return false; }
            int done = 0;
            while (done < count)
            {
                long at = offset + done;
                int block = (int)(at / BlockSize), inside = (int)(at % BlockSize);
                int n = Math.Min(count - done, BlockSize - inside);
                if (table[block] == Unused) { Array.Clear(buffer, done, n); }
                else
                {
                    file.Position = (long)table[block] * 512 + MapSize + inside;
                    int got = 0;
                    while (got < n)
                    {
                        int r = file.Read(buffer, done + got, n - got);
                        if (r <= 0) { return false; }
                        got += r;
                    }
                }
                done += n;
            }
            return true;
        }

        void WriteFooter()
        {
            if (file.Length < end + 512) { file.SetLength(end + 512); }
            file.Position = end;
            file.Write(footer, 0, 512);
            footerStale = false;
        }

        /// <summary>Put everything on the disk. After this the file is a complete VHD that Windows can mount.</summary>
        public void Flush()
        {
            if (footerStale) { WriteFooter(); }
            file.Flush(true);
        }

        public void Dispose()
        {
            try { Flush(); } catch (IOException) { }
            file.Dispose();
        }

        static byte[] MakeFooter(long length)
        {
            byte[] f = new byte[512];
            Encoding.ASCII.GetBytes("conectix").CopyTo(f, 0);
            Put(f, 8, 0x00000002, 4);                       // features: reserved bit, always set
            Put(f, 12, 0x00010000, 4);                      // format version 1.0
            Put(f, 16, 512, 8);                             // where the header is
            Put(f, 24, (long)(DateTime.UtcNow - new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds, 4);
            // The creator field says "win " as Windows' own VHDs do: other readers (qemu among them) only trust the
            // exact size field for creators they know, and otherwise round the disk down to whole cylinders.
            Encoding.ASCII.GetBytes("win ").CopyTo(f, 28);
            Put(f, 32, 0x000A0000, 4);
            Encoding.ASCII.GetBytes("Wi2k").CopyTo(f, 36);  // made on Windows
            Put(f, 40, length, 8);
            Put(f, 48, length, 8);
            long sectors = Math.Min(length / 512, 65535L * 16 * 255);
            int heads, perTrack; long cylinderTimesHeads;
            if (sectors >= 65535L * 16 * 63) { perTrack = 255; heads = 16; cylinderTimesHeads = sectors / perTrack; }
            else
            {
                perTrack = 17; cylinderTimesHeads = sectors / perTrack;
                heads = (int)((cylinderTimesHeads + 1023) / 1024);
                if (heads < 4) { heads = 4; }
                if (cylinderTimesHeads >= heads * 1024 || heads > 16) { perTrack = 31; heads = 16; cylinderTimesHeads = sectors / perTrack; }
                if (cylinderTimesHeads >= heads * 1024) { perTrack = 63; heads = 16; cylinderTimesHeads = sectors / perTrack; }
            }
            Put(f, 56, cylinderTimesHeads / heads, 2);
            f[58] = (byte)heads;
            f[59] = (byte)perTrack;
            Put(f, 60, 3, 4);                               // disk type 3 = expandable
            Guid.NewGuid().ToByteArray().CopyTo(f, 68);
            Put(f, 64, Checksum(f), 4);
            return f;
        }

        static byte[] MakeHeader(int blocks)
        {
            byte[] h = new byte[1024];
            Encoding.ASCII.GetBytes("cxsparse").CopyTo(h, 0);
            Put(h, 8, -1, 8);                               // no further header
            Put(h, 16, 1536, 8);                            // where the block table is
            Put(h, 24, 0x00010000, 4);
            Put(h, 28, blocks, 4);
            Put(h, 32, BlockSize, 4);
            Put(h, 36, Checksum(h), 4);
            return h;
        }

        /// <summary>The format's check figure: every byte added up (with the figure's own place as zeros), then inverted.</summary>
        static long Checksum(byte[] bytes)
        {
            uint sum = 0;
            for (int i = 0; i < bytes.Length; i++) { sum += bytes[i]; }
            return (long)(~sum);
        }

        static void Put(byte[] into, int at, long value, int bytes)
        {
            for (int i = 0; i < bytes; i++) { into[at + i] = (byte)(value >> (8 * (bytes - 1 - i))); }
        }

        static long Big(byte[] from, int at, int bytes)
        {
            long value = 0;
            for (int i = 0; i < bytes; i++) { value = (value << 8) | from[at + i]; }
            return value;
        }
    }
}
