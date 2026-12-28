using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;

namespace DiskTools
{
    /// <summary>
    /// Room for the snapshot a clone reads from. Windows keeps changes made during the copy in "shadow storage";
    /// when that fills, Windows deletes the snapshot and the copy dies. So the cap is raised for the job and put back after.
    /// </summary>
    public static class Vss
    {
        /// <summary>Raise the cap on a drive's shadow storage. Returns what to hand to Restore.</summary>
        public static Dictionary<string, ulong> Raise(string letter, Status status)
        {
            Dictionary<string, ulong> before = new Dictionary<string, ulong>();
            try
            {
                DriveInfo drive = new DriveInfo(letter);
                ulong want = (ulong)Math.Min(drive.TotalFreeSpace / 2, drive.TotalSize / 5);
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"root\CIMV2", "SELECT * FROM Win32_ShadowStorage"))
                {
                    foreach (ManagementObject storage in s.Get())
                    {
                        string volume = Convert.ToString(storage["Volume"]);
                        using (ManagementObject v = new ManagementObject(volume))
                        {
                            if (!string.Equals(Convert.ToString(v["DriveLetter"]), letter + ":", StringComparison.OrdinalIgnoreCase)) { continue; }
                        }
                        ulong max = Convert.ToUInt64(storage["MaxSpace"]);
                        if (max >= want) { continue; }
                        before[storage.Path.Path] = max;
                        storage["MaxSpace"] = want;
                        storage.Put();
                        status.Note("Snapshot room on " + letter + ": raised from " + Text.Bytes((long)max) + " to " + Text.Bytes((long)want) + " for this job");
                    }
                }
            }
            catch (Exception e) { status.Note("Snapshot room could not be raised: " + e.Message); }
            return before;
        }

        public static void Restore(Dictionary<string, ulong> before, Status status)
        {
            foreach (KeyValuePair<string, ulong> entry in before)
            {
                try
                {
                    using (ManagementObject storage = new ManagementObject(entry.Key))
                    {
                        storage["MaxSpace"] = entry.Value;
                        storage.Put();
                    }
                    status.Note("Snapshot room put back to " + Text.Bytes((long)entry.Value));
                }
                catch (Exception e) { status.Note("Snapshot room could not be put back (" + Text.Bytes((long)entry.Value) + "): " + e.Message); }
            }
        }

        /// <summary>"Windows 11 Home 24H2 (build 26100)", read from the registry because the version call lies to old-style programs.</summary>
        public static string WindowsName()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    string name = Convert.ToString(key.GetValue("ProductName", "Windows"));
                    string build = Convert.ToString(key.GetValue("CurrentBuild", ""));
                    string release = Convert.ToString(key.GetValue("DisplayVersion", ""));
                    int number;
                    if (int.TryParse(build, out number) && number >= 22000) { name = name.Replace("Windows 10", "Windows 11"); }
                    return (name + " " + release).Trim() + (build != "" ? " (build " + build + ")" : "");
                }
            }
            catch (Exception) { return "Windows"; }
        }

        /// <summary>True while Windows is installing updates, which writes heavily and can outrun the snapshot.</summary>
        public static bool WindowsIsServicing()
        {
            return Process.GetProcessesByName("TiWorker").Length > 0;
        }

        /// <summary>True when Windows has updates half installed and is waiting for a restart to finish them.</summary>
        public static bool RestartPending()
        {
            using (Microsoft.Win32.RegistryKey lm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64))
            {
                foreach (string name in new string[] {
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending",
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired" })
                {
                    using (Microsoft.Win32.RegistryKey key = lm.OpenSubKey(name)) { if (key != null) { return true; } }
                }
            }
            return false;
        }
    }

    /// <summary>A frozen view of a drive that can be read while Windows carries on using the real one.</summary>
    public sealed class Snapshot : IDisposable
    {
        public string Id = "";
        public string Device = "";
        readonly Status status;

        Snapshot(Status status) { this.status = status; }

        /// <summary>Freeze a drive ("C"). Programs are not told first, so the view is what a sudden power cut would leave.</summary>
        public static Snapshot Create(string letter, Status status)
        {
            Snapshot snap = new Snapshot(status);
            using (ManagementClass shadow = new ManagementClass(@"root\CIMV2:Win32_ShadowCopy"))
            {
                ManagementBaseObject input = shadow.GetMethodParameters("Create");
                input["Volume"] = letter + @":\";
                input["Context"] = "ClientAccessible";
                ManagementBaseObject output = shadow.InvokeMethod("Create", input, null);
                uint code = Convert.ToUInt32(output["ReturnValue"]);
                if (code != 0) { throw new InvalidOperationException("Windows would not take a snapshot of " + letter + ": (code " + code + ")."); }
                snap.Id = Convert.ToString(output["ShadowID"]);
            }
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"root\CIMV2", "SELECT * FROM Win32_ShadowCopy WHERE ID='" + snap.Id + "'"))
            {
                foreach (ManagementObject copy in s.Get()) { snap.Device = Convert.ToString(copy["DeviceObject"]); }
            }
            if (snap.Device == "") { snap.Dispose(); throw new InvalidOperationException("The snapshot of " + letter + ": was taken but Windows did not say where it is."); }
            status.Note("Snapshot " + snap.Id + " at " + snap.Device);
            return snap;
        }

        /// <summary>True while Windows still holds the snapshot (it throws it away when its room fills).</summary>
        public bool Alive()
        {
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"root\CIMV2", "SELECT ID FROM Win32_ShadowCopy WHERE ID='" + Id + "'"))
                {
                    return s.Get().Count > 0;
                }
            }
            catch (Exception) { return true; }
        }

        public void Dispose()
        {
            if (Id == "") { return; }
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"root\CIMV2", "SELECT * FROM Win32_ShadowCopy WHERE ID='" + Id + "'"))
                {
                    foreach (ManagementObject copy in s.Get()) { copy.Delete(); }
                }
                status.Note("Snapshot removed");
            }
            catch (Exception e) { status.Note("The snapshot could not be removed (" + e.Message + "). Windows will clear it itself."); }
            Id = "";
        }
    }
}
