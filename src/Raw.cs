using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskTools
{
    /// <summary>A stretch of clusters in use on a volume: where it starts and how many.</summary>
    public struct Extent
    {
        public long Start;
        public long Count;
        public Extent(long start, long count) { Start = start; Count = count; }
    }

    /// <summary>What NTFS says about a volume.</summary>
    public class NtfsShape
    {
        public long Sectors;
        public long Clusters;
        public long FreeClusters;
        public int BytesPerSector;
        public int BytesPerCluster;
        public long Bytes { get { return Clusters * BytesPerCluster; } }
    }

    /// <summary>
    /// A volume or disk opened for sector-level reading or writing. Offsets and lengths must be whole sectors.
    /// </summary>
    public sealed class Raw : IDisposable
    {
        const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
        const uint ShareRead = 1, ShareWrite = 2, OpenExisting = 3;
        const uint FsctlLockVolume = 0x00090018, FsctlUnlockVolume = 0x0009001C, FsctlDismountVolume = 0x00090020;
        const uint FsctlGetNtfsVolumeData = 0x00090064, FsctlGetVolumeBitmap = 0x0009006F, FsctlAllowExtendedDasdIo = 0x00090083;
        const uint IoctlDiskGetLengthInfo = 0x0007405C;
        const int ErrorMoreData = 234;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(SafeFileHandle handle, byte[] buffer, int count, out int read, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, int count, out int written, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFilePointerEx(SafeFileHandle handle, long distance, out long position, uint method);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FlushFileBuffers(SafeFileHandle handle);

        readonly SafeFileHandle handle;
        readonly string name;
        bool locked;

        Raw(SafeFileHandle handle, string name) { this.handle = handle; this.name = name; }

        /// <summary>The device name of one partition, whether or not it has a drive letter.</summary>
        public static string PartitionPath(int disk, int partition) { return @"\\.\Harddisk" + disk + "Partition" + partition; }

        public static Raw OpenRead(string path)
        {
            return Open(path, GenericRead);
        }

        public static Raw OpenWrite(string path)
        {
            return Open(path, GenericRead | GenericWrite);
        }

        static Raw Open(string path, uint access)
        {
            string device = path.TrimEnd('\\');
            SafeFileHandle h = CreateFile(device, access, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (h.IsInvalid) { throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open " + device + ": " + new Win32Exception(Marshal.GetLastWin32Error()).Message); }
            Raw raw = new Raw(h, device);
            int ignored;
            DeviceIoControl(h, FsctlAllowExtendedDasdIo, null, 0, null, 0, out ignored, IntPtr.Zero);
            return raw;
        }

        /// <summary>Take the volume away from Windows so nothing else can read, write or mount it while we write.</summary>
        public void LockAndDismount()
        {
            int ignored;
            bool got = false;
            for (int attempt = 0; attempt < 20 && !got; attempt++)
            {
                got = DeviceIoControl(handle, FsctlLockVolume, null, 0, null, 0, out ignored, IntPtr.Zero);
                if (!got) { System.Threading.Thread.Sleep(500); }
            }
            if (!got) { throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows would not give up " + name + " (something else has it open)."); }
            locked = true;
            DeviceIoControl(handle, FsctlDismountVolume, null, 0, null, 0, out ignored, IntPtr.Zero);
        }

        /// <summary>
        /// Tell Windows to stop using a disk (or to start again) until the next restart or replug. Nothing is written
        /// to the disk: the setting is kept in memory only. While a disk is offline its drive letters disappear and
        /// Explorer, antivirus and indexing leave it alone, but it can still be read sector by sector.
        /// Returns false when Windows refuses (memory cards and some USB sticks cannot be taken offline).
        /// </summary>
        public static bool SetOffline(int disk, bool offline)
        {
            try
            {
                using (Raw d = OpenWrite(@"\\.\PhysicalDrive" + disk))
                {
                    byte[] ask = new byte[40];
                    BitConverter.GetBytes(40).CopyTo(ask, 0);                       // Version = size of the structure
                    ask[4] = 0;                                                     // Persist = no
                    BitConverter.GetBytes(offline ? 1L : 0L).CopyTo(ask, 8);        // Attributes: bit 0 = offline
                    BitConverter.GetBytes(1L).CopyTo(ask, 16);                      // AttributesMask: change bit 0 only
                    int returned;
                    if (!DeviceIoControl(d.handle, 0x0007C0F4, ask, ask.Length, null, 0, out returned, IntPtr.Zero)) { return false; }
                    DeviceIoControl(d.handle, 0x00070140, null, 0, null, 0, out returned, IntPtr.Zero);
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>Has Windows marked this volume as needing a disk check?</summary>
        public bool IsDirty()
        {
            byte[] output = new byte[4];
            int returned;
            if (!DeviceIoControl(handle, 0x00090078, null, 0, output, 4, out returned, IntPtr.Zero)) { return false; }
            return (BitConverter.ToInt32(output, 0) & 1) != 0;
        }

        /// <summary>
        /// Hold a volume still for reading: Windows refuses the lock while anything has a file open on it, and while
        /// we hold it nothing else can change the volume. Returns false when the lock was refused.
        /// </summary>
        public bool TryLock()
        {
            int ignored;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                if (DeviceIoControl(handle, FsctlLockVolume, null, 0, null, 0, out ignored, IntPtr.Zero)) { locked = true; return true; }
                System.Threading.Thread.Sleep(500);
            }
            return false;
        }

        public long Length()
        {
            byte[] output = new byte[8];
            int returned;
            if (!DeviceIoControl(handle, IoctlDiskGetLengthInfo, null, 0, output, 8, out returned, IntPtr.Zero)) { throw Failure("get the size of"); }
            return BitConverter.ToInt64(output, 0);
        }

        public NtfsShape Ntfs()
        {
            byte[] output = new byte[128];
            int returned;
            if (!DeviceIoControl(handle, FsctlGetNtfsVolumeData, null, 0, output, output.Length, out returned, IntPtr.Zero)) { throw Failure("get the NTFS details of"); }
            NtfsShape shape = new NtfsShape();
            shape.Sectors = BitConverter.ToInt64(output, 8);
            shape.Clusters = BitConverter.ToInt64(output, 16);
            shape.FreeClusters = BitConverter.ToInt64(output, 24);
            shape.BytesPerSector = BitConverter.ToInt32(output, 40);
            shape.BytesPerCluster = BitConverter.ToInt32(output, 44);
            return shape;
        }

        /// <summary>The volume's map of clusters in use, one bit per cluster.</summary>
        public byte[] Bitmap(long clusters)
        {
            byte[] map = new byte[(clusters + 7) / 8];
            byte[] output = new byte[16 + 1024 * 1024];
            long lcn = 0;
            while (lcn < clusters)
            {
                int returned;
                bool ok = DeviceIoControl(handle, FsctlGetVolumeBitmap, BitConverter.GetBytes(lcn), 8, output, output.Length, out returned, IntPtr.Zero);
                if (!ok && Marshal.GetLastWin32Error() != ErrorMoreData) { throw Failure("get the in-use map of"); }
                long start = BitConverter.ToInt64(output, 0);
                int bytes = returned - 16;
                if (bytes <= 0 || start % 8 != 0) { throw new InvalidOperationException("Windows returned an in-use map that makes no sense for " + name + "."); }
                long room = map.Length - start / 8;
                Buffer.BlockCopy(output, 16, map, (int)(start / 8), (int)Math.Min(bytes, room));
                lcn = start + (long)bytes * 8;
                if (ok) { break; }
            }
            return map;
        }

        /// <summary>Turn the in-use map into stretches to copy. Stretches separated by a small gap are joined to save seeks.</summary>
        public static List<Extent> Extents(byte[] map, long clusters, int joinGap)
        {
            List<Extent> list = new List<Extent>();
            long runStart = -1, lastUsed = -1;
            for (long i = 0; i < clusters; i++)
            {
                byte b = map[i >> 3];
                if (b == 0 && (i & 7) == 0) { i += 7; continue; }
                if ((b & (1 << (int)(i & 7))) == 0) { continue; }
                if (runStart >= 0 && i - lastUsed - 1 > joinGap)
                {
                    list.Add(new Extent(runStart, lastUsed - runStart + 1));
                    runStart = -1;
                }
                if (runStart < 0) { runStart = i; }
                lastUsed = i;
            }
            if (runStart >= 0) { list.Add(new Extent(runStart, lastUsed - runStart + 1)); }
            return list;
        }

        public void Read(long offset, byte[] buffer, int count)
        {
            Seek(offset);
            int done = 0;
            while (done < count)
            {
                int n;
                if (done == 0)
                {
                    if (!ReadFile(handle, buffer, count, out n, IntPtr.Zero)) { throw Failure("read at " + offset + " from"); }
                }
                else
                {
                    byte[] rest = new byte[count - done];
                    if (!ReadFile(handle, rest, rest.Length, out n, IntPtr.Zero)) { throw Failure("read at " + (offset + done) + " from"); }
                    Buffer.BlockCopy(rest, 0, buffer, done, n);
                }
                if (n == 0) { throw new InvalidOperationException("Read past the end of " + name + " at " + (offset + done) + "."); }
                done += n;
            }
        }

        public void Write(long offset, byte[] buffer, int count)
        {
            Seek(offset);
            int n;
            if (!WriteFile(handle, buffer, count, out n, IntPtr.Zero)) { throw Failure("write at " + offset + " to"); }
            if (n != count) { throw new InvalidOperationException("Only " + n + " of " + count + " bytes were written to " + name + " at " + offset + "."); }
        }

        public void Flush() { FlushFileBuffers(handle); }

        void Seek(long offset)
        {
            long at;
            if (!SetFilePointerEx(handle, offset, out at, 0)) { throw Failure("seek in"); }
        }

        Exception Failure(string what)
        {
            int code = Marshal.GetLastWin32Error();
            return new Win32Exception(code, "Could not " + what + " " + name + ": " + new Win32Exception(code).Message + " (" + code + ")");
        }

        public void Dispose()
        {
            if (locked)
            {
                int ignored;
                DeviceIoControl(handle, FsctlUnlockVolume, null, 0, null, 0, out ignored, IntPtr.Zero);
                locked = false;
            }
            handle.Dispose();
        }
    }
}
