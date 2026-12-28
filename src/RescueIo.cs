using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DiskTools
{
    public enum ReadResult
    {
        /// <summary>All of it was read.</summary>
        Ok,
        /// <summary>The drive answered with an error (a bad patch).</summary>
        Failed,
        /// <summary>The drive did not answer in time; the read was called off.</summary>
        TimedOut,
        /// <summary>The drive did not answer and the read could not even be called off. This handle is finished.</summary>
        Hung,
        /// <summary>The drive is no longer there.</summary>
        Gone
    }

    /// <summary>
    /// Reads a failing disk with a time limit on every read, so one bad patch cannot hold the job for minutes,
    /// and tells a bad patch apart from the whole drive dropping out.
    /// </summary>
    public sealed class RescueReader : IDisposable
    {
        const uint GenericRead = 0x80000000, ShareRead = 1, ShareWrite = 2, OpenExisting = 3, FlagOverlapped = 0x40000000;
        const int ErrorIoPending = 997, ErrorOperationAborted = 995;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(SafeFileHandle handle, IntPtr buffer, int count, IntPtr read, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetOverlappedResult(SafeFileHandle handle, IntPtr overlapped, out int transferred, bool wait);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CancelIoEx(SafeFileHandle handle, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

        readonly SafeFileHandle handle;
        public readonly string Name;
        /// <summary>The Windows error number of the last read that did not work.</summary>
        public int LastError;
        /// <summary>How long the last read took.</summary>
        public int LastMs;
        /// <summary>For tests: return a canned result instead of reading. Null in real use.</summary>
        public static Func<long, int, ReadResult?> Fault;

        RescueReader(SafeFileHandle handle, string name) { this.handle = handle; Name = name; }

        public static RescueReader Open(int diskNumber)
        {
            string name = @"\\.\PhysicalDrive" + diskNumber;
            SafeFileHandle h = CreateFile(name, GenericRead, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, FlagOverlapped, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int code = Marshal.GetLastWin32Error();
                throw new Win32Exception(code, "Could not open " + name + ": " + new Win32Exception(code).Message);
            }
            return new RescueReader(h, name);
        }

        /// <summary>Is this Windows error "the drive is not there" rather than "that patch is bad"?</summary>
        public static bool MeansGone(int code)
        {
            switch (code)
            {
                case 2: case 3: case 6: case 15: case 20: case 21: case 55: case 433: case 1110: case 1167: case 1617: case 1006:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Read count bytes at offset, waiting at most timeoutMs. Offsets and counts must be whole sectors.</summary>
        public ReadResult Read(long offset, byte[] buffer, int count, int timeoutMs)
        {
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (Fault != null)
                {
                    ReadResult? canned = Fault(offset, count);
                    if (canned.HasValue && canned.Value != ReadResult.Ok) { LastError = canned.Value == ReadResult.Gone ? 1167 : 23; return canned.Value; }
                }
                return ReadOnce(offset, buffer, count, timeoutMs);
            }
            finally { LastMs = (int)clock.ElapsedMilliseconds; }
        }

        ReadResult ReadOnce(long offset, byte[] buffer, int count, int timeoutMs)
        {
            GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            ManualResetEvent done = new ManualResetEvent(false);
            IntPtr overlapped = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
            bool release = true;
            try
            {
                NativeOverlapped o = new NativeOverlapped();
                o.OffsetLow = unchecked((int)(offset & 0xFFFFFFFF));
                o.OffsetHigh = (int)(offset >> 32);
                o.EventHandle = done.SafeWaitHandle.DangerousGetHandle();
                Marshal.StructureToPtr(o, overlapped, false);

                if (!ReadFile(handle, pin.AddrOfPinnedObject(), count, IntPtr.Zero, overlapped))
                {
                    int code = Marshal.GetLastWin32Error();
                    if (code != ErrorIoPending) { LastError = code; return MeansGone(code) ? ReadResult.Gone : ReadResult.Failed; }
                }
                bool timedOut = false;
                if (!done.WaitOne(timeoutMs))
                {
                    timedOut = true;
                    CancelIoEx(handle, overlapped);
                    // A drive in trouble can sit on a read for minutes. Give the call-off three minutes, then give the handle up.
                    if (!done.WaitOne(180000))
                    {
                        release = false;
                        LastError = 1460;
                        return ReadResult.Hung;
                    }
                }
                int got;
                if (!GetOverlappedResult(handle, overlapped, out got, false))
                {
                    int code = Marshal.GetLastWin32Error();
                    LastError = code;
                    if (code == ErrorOperationAborted) { return ReadResult.TimedOut; }
                    return MeansGone(code) ? ReadResult.Gone : ReadResult.Failed;
                }
                if (got != count) { LastError = 38; return timedOut ? ReadResult.TimedOut : ReadResult.Failed; }
                return ReadResult.Ok;
            }
            finally
            {
                // After a hang Windows may still write into the buffer one day, so nothing it points at is freed.
                if (release)
                {
                    Marshal.FreeHGlobal(overlapped);
                    done.Close();
                    pin.Free();
                }
            }
        }

        public void Dispose()
        {
            try { CancelIoEx(handle, IntPtr.Zero); } catch (Exception) { }
            handle.Dispose();
        }
    }

    /// <summary>
    /// Where the rescued copy goes: a picture file (an expandable VHD Windows can mount; for disks too big for that
    /// format, a plain picture kept small as a sparse file), or another disk.
    /// </summary>
    public sealed class RescueTarget : IDisposable
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

        readonly VhdFile vhd;
        readonly FileStream file;
        readonly Raw disk;
        public readonly long Length;
        /// <summary>True when writing far into the picture costs no room for the gap before it.</summary>
        public readonly bool Sparse;
        public readonly string Path;

        /// <summary>The file name a picture of a disk this size gets.</summary>
        public static string FileNameFor(long length) { return VhdFile.Fits(length) ? "disk.vhd" : "disk.img"; }

        /// <summary>Open (or make) the picture file for a disk of this size.</summary>
        public RescueTarget(string path, long length)
        {
            Path = path;
            Length = length;
            if (VhdFile.Fits(length))
            {
                vhd = new VhdFile(path, length);
                Sparse = true;
                return;
            }
            bool fresh = !File.Exists(path);
            file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1024 * 1024);
            if (fresh)
            {
                int ignored;
                Sparse = DeviceIoControl(file.SafeFileHandle, 0x000900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out ignored, IntPtr.Zero);
            }
            else { Sparse = (File.GetAttributes(path) & FileAttributes.SparseFile) != 0; }
            if (file.Length < length && (Sparse || !fresh)) { file.SetLength(length); }
        }

        /// <summary>Write straight onto another disk, which must already be wiped and offline.</summary>
        public RescueTarget(int diskNumber, long length)
        {
            Path = @"\\.\PhysicalDrive" + diskNumber;
            Length = length;
            disk = Raw.OpenWrite(Path);
            Sparse = true;
        }

        public bool IsFile { get { return disk == null; } }
        /// <summary>True when Windows can mount the picture by itself.</summary>
        public bool Mountable { get { return vhd != null; } }

        public void Write(long offset, byte[] buffer, int count)
        {
            if (vhd != null) { vhd.Write(offset, buffer, count); return; }
            if (disk != null) { disk.Write(offset, buffer, count); return; }
            file.Position = offset;
            file.Write(buffer, 0, count);
        }

        public bool Read(long offset, byte[] buffer, int count)
        {
            try
            {
                if (vhd != null) { return vhd.Read(offset, buffer, count); }
                if (disk != null) { disk.Read(offset, buffer, count); return true; }
                if (offset + count > file.Length) { return false; }
                file.Position = offset;
                int done = 0;
                while (done < count)
                {
                    int n = file.Read(buffer, done, count - done);
                    if (n <= 0) { return false; }
                    done += n;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        public void Flush()
        {
            if (vhd != null) { vhd.Flush(); } else if (disk != null) { disk.Flush(); } else { file.Flush(true); }
        }

        public void Dispose()
        {
            if (vhd != null) { vhd.Dispose(); }
            if (file != null) { file.Dispose(); }
            if (disk != null) { disk.Dispose(); }
        }
    }
}
