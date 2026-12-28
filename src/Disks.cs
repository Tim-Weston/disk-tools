using System;
using System.Collections.Generic;
using System.Management;

namespace DiskTools
{
    /// <summary>One partition of a disk, with the volume Windows shows for it when there is one.</summary>
    public class PartInfo
    {
        public int Number;
        public long Offset;
        public long Size;
        public string Letter = "";
        public string Type = "";
        public string GptType = "";
        public int MbrType;
        public string FileSystem = "";
        public string Label = "";
        public long Used = -1;
        public bool IsBoot;
        public bool IsSystem;
        public bool IsActive;
        public string BitLocker = "";

        /// <summary>What a person would call this partition.</summary>
        public string Describe()
        {
            string name = Type;
            if (Letter != "") { name = (Label != "" ? Label + " " : "") + "(" + Letter + ":)"; }
            string size = Used >= 0 ? Text.Bytes(Used) + " used of " + Text.Bytes(Size) : Text.Bytes(Size);
            return name + " " + size + (BitLocker != "" ? ", BitLocker " + BitLocker : "");
        }
    }

    /// <summary>One physical disk as Windows reports it.</summary>
    public class DiskInfo
    {
        public int Number;
        public string Model = "";
        public string Serial = "";
        public long Size;
        public string Bus = "";
        public string Media = "";
        public string Style = "";
        public bool IsBoot;
        public bool IsSystem;
        public bool IsOffline;
        public bool IsReadOnly;
        /// <summary>The USB stick this Windows PE was started from: never a disk to wipe.</summary>
        public bool IsMedia;
        public string Health = "";
        public int Temperature = -1;
        public int LogicalSector = 512;
        public int PhysicalSector = 512;
        public long ReadErrors = -1;
        public long ReadErrorsUncorrected = -1;
        public int Wear = -1;
        public long PowerOnHours = -1;
        public List<PartInfo> Parts = new List<PartInfo>();

        /// <summary>True when this is the disk Windows is running from.</summary>
        public bool IsWindowsDisk { get { return IsBoot || IsSystem; } }

        /// <summary>Bytes in use on the volumes Windows can read; partitions it cannot read count in full.</summary>
        public long UsedBytes()
        {
            long total = 0;
            foreach (PartInfo p in Parts) { total += p.Used >= 0 ? p.Used : p.Size; }
            return total;
        }

        /// <summary>True when any partition holds files or cannot be read (so may hold files).</summary>
        public bool HoldsData()
        {
            foreach (PartInfo p in Parts)
            {
                if (p.Type == "Reserved" || p.Type == "EFI system") { continue; }
                if (p.Used < 0 || p.Used > 200L * 1024 * 1024) { return true; }
            }
            return false;
        }

        public bool AnyBitLocker()
        {
            foreach (PartInfo p in Parts) { if (p.BitLocker != "" && p.BitLocker != "off") { return true; } }
            return false;
        }

        public string Title()
        {
            string kind = Media == "" || Media == "Unspecified" ? "" : " " + Media;
            return "Disk " + Number + " · " + (Model == "" ? "Unknown disk" : Model) + " " + Text.Bytes(Size) + kind + (Bus != "" ? " · " + Bus : "");
        }

        public string Contents()
        {
            if (Parts.Count == 0) { return "empty"; }
            List<string> bits = new List<string>();
            foreach (PartInfo p in Parts) { if (p.Type != "Reserved") { bits.Add(p.Describe()); } }
            return string.Join(" · ", bits.ToArray());
        }

        /// <summary>The last four characters of the serial number, which a person types to confirm a wipe.</summary>
        public string SerialTail()
        {
            string s = Serial.Trim();
            return s.Length <= 4 ? s : s.Substring(s.Length - 4);
        }
    }

    /// <summary>Reads the disks, partitions, volumes, health counters and BitLocker state. Reads only; changes nothing.</summary>
    public static class Disks
    {
        const string Storage = @"root\Microsoft\Windows\Storage";

        public static List<DiskInfo> List() { return List(true); }

        /// <summary>Just which disks are there (number, model, serial, size, offline), without partitions or health. Quick, for finding a disk again.</summary>
        public static List<DiskInfo> ListBare() { return List(false); }

        /// <summary>True in Windows PE (the workshop boot disk), where nothing is running from the PC's own disks.</summary>
        public static bool InWinPe
        {
            get { try { using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT")) { return k != null; } } catch (Exception) { return false; } }
        }

        static List<DiskInfo> List(bool full)
        {
            List<DiskInfo> disks = Read(full);
            if (!full || !InWinPe) { return disks; }
            // Windows PE gives no drive letters to the partitions of a fixed disk, and everything here finds Windows and
            // BitLocker by letter. A letter lives in PE's own memory only: nothing is written to the disk for it.
            System.Text.StringBuilder script = new System.Text.StringBuilder();
            foreach (DiskInfo d in disks)
            {
                if (d.IsOffline) { continue; }
                foreach (PartInfo p in d.Parts)
                {
                    if (p.Letter != "" || p.Size < 1024L * 1024 * 1024 || p.Type == "EFI system" || p.Type == "Reserved" || p.Type == "Recovery" || p.Type == "Extended" || p.Type == "System Reserved") { continue; }
                    script.Append("select disk ").Append(d.Number).Append("\r\nselect partition ").Append(p.Number).Append("\r\nassign noerr\r\n");
                }
            }
            if (script.Length > 0)
            {
                try { Run.Diskpart(script.ToString(), null); disks = Read(true); } catch (Exception) { }
            }
            foreach (DiskInfo d in disks)
            {
                foreach (PartInfo p in d.Parts)
                {
                    try { if (p.Letter != "" && System.IO.File.Exists(p.Letter + @":\sources\boot.wim") && System.IO.Directory.Exists(p.Letter + @":\Drivers")) { d.IsMedia = true; } } catch (Exception) { }
                }
            }
            return disks;
        }

        static List<DiskInfo> Read(bool full)
        {
            List<DiskInfo> disks = new List<DiskInfo>();
            foreach (ManagementObject d in Query(Storage, "SELECT * FROM MSFT_Disk"))
            {
                DiskInfo disk = new DiskInfo();
                disk.Number = (int)Num(d, "Number");
                disk.Model = Str(d, "FriendlyName");
                disk.Serial = Str(d, "SerialNumber");
                disk.Size = Num(d, "Size");
                disk.Bus = BusName((int)Num(d, "BusType"));
                disk.Style = StyleName((int)Num(d, "PartitionStyle"));
                disk.IsBoot = Flag(d, "IsBoot");
                disk.IsSystem = Flag(d, "IsSystem");
                disk.IsOffline = Flag(d, "IsOffline");
                disk.IsReadOnly = Flag(d, "IsReadOnly");
                disk.Health = HealthName((int)Num(d, "HealthStatus"));
                int logical = (int)Num(d, "LogicalSectorSize"), physical = (int)Num(d, "PhysicalSectorSize");
                if (logical >= 512) { disk.LogicalSector = logical; }
                disk.PhysicalSector = Math.Max(disk.LogicalSector, physical);
                disks.Add(disk);
            }
            disks.Sort(delegate(DiskInfo a, DiskInfo b) { return a.Number.CompareTo(b.Number); });
            if (!full) { return disks; }

            Dictionary<string, ManagementObject> volumes = new Dictionary<string, ManagementObject>();
            foreach (ManagementObject v in Query(Storage, "SELECT * FROM MSFT_Volume"))
            {
                string letter = Letter(v["DriveLetter"]);
                if (letter != "") { volumes[letter] = v; }
            }
            Dictionary<string, string> locked = BitLocker();

            foreach (ManagementObject p in Query(Storage, "SELECT * FROM MSFT_Partition"))
            {
                DiskInfo disk = disks.Find(delegate(DiskInfo x) { return x.Number == (int)Num(p, "DiskNumber"); });
                if (disk == null) { continue; }
                PartInfo part = new PartInfo();
                part.Number = (int)Num(p, "PartitionNumber");
                part.Offset = Num(p, "Offset");
                part.Size = Num(p, "Size");
                part.Letter = Letter(p["DriveLetter"]);
                part.GptType = Str(p, "GptType").Trim('{', '}').ToLowerInvariant();
                part.MbrType = (int)Num(p, "MbrType");
                part.IsBoot = Flag(p, "IsBoot");
                part.IsActive = Flag(p, "IsActive");
                part.IsSystem = Flag(p, "IsSystem");
                part.Type = TypeName(part);
                ManagementObject vol;
                if (part.Letter != "" && volumes.TryGetValue(part.Letter, out vol))
                {
                    part.FileSystem = Str(vol, "FileSystem");
                    part.Label = Str(vol, "FileSystemLabel");
                    long size = Num(vol, "Size");
                    if (size > 0) { part.Used = size - Num(vol, "SizeRemaining"); }
                }
                string state;
                if (part.Letter != "" && locked.TryGetValue(part.Letter, out state)) { part.BitLocker = state; }
                disk.Parts.Add(part);
            }
            foreach (DiskInfo disk in disks)
            {
                disk.Parts.Sort(delegate(PartInfo a, PartInfo b) { return a.Offset.CompareTo(b.Offset); });
            }
            Reliability(disks);
            return disks;
        }

        /// <summary>Media type and the drive's own counters, matched to the disk by its number.</summary>
        static void Reliability(List<DiskInfo> disks)
        {
            foreach (ManagementObject pd in Query(Storage, "SELECT * FROM MSFT_PhysicalDisk"))
            {
                int number;
                if (!int.TryParse(Str(pd, "DeviceId"), out number)) { continue; }
                DiskInfo disk = disks.Find(delegate(DiskInfo x) { return x.Number == number; });
                if (disk == null) { continue; }
                int media = (int)Num(pd, "MediaType");
                disk.Media = media == 3 ? "hard disk" : media == 4 ? "SSD" : media == 5 ? "SCM" : "";
                string physical = HealthName((int)Num(pd, "HealthStatus"));
                if (physical != "Healthy" && physical != "") { disk.Health = physical; }
                try
                {
                    foreach (ManagementObject rc in pd.GetRelated("MSFT_StorageReliabilityCounter"))
                    {
                        disk.Temperature = rc["Temperature"] == null ? -1 : (int)Num(rc, "Temperature");
                        disk.ReadErrors = rc["ReadErrorsTotal"] == null ? -1 : Num(rc, "ReadErrorsTotal");
                        disk.ReadErrorsUncorrected = rc["ReadErrorsUncorrected"] == null ? -1 : Num(rc, "ReadErrorsUncorrected");
                        disk.Wear = rc["Wear"] == null ? -1 : (int)Num(rc, "Wear");
                        disk.PowerOnHours = rc["PowerOnHours"] == null ? -1 : Num(rc, "PowerOnHours");
                    }
                }
                catch (Exception) { }
            }
        }

        /// <summary>Drive letter to "on", "off", "locked", "encrypting" or "decrypting". Empty when BitLocker is not on this Windows.</summary>
        static Dictionary<string, string> BitLocker()
        {
            Dictionary<string, string> result = new Dictionary<string, string>();
            try
            {
                foreach (ManagementObject v in Query(@"root\CIMV2\Security\MicrosoftVolumeEncryption", "SELECT * FROM Win32_EncryptableVolume"))
                {
                    string letter = Str(v, "DriveLetter").TrimEnd(':');
                    if (letter == "") { continue; }
                    int conversion = (int)Num(v, "ConversionStatus");
                    int protection = (int)Num(v, "ProtectionStatus");
                    string state = DiskTools.BitLocker.StateOf(conversion, protection, false);
                    result[letter] = state;
                }
            }
            catch (Exception) { }
            return result;
        }

        public static List<ManagementObject> Query(string scope, string wql)
        {
            List<ManagementObject> rows = new List<ManagementObject>();
            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, wql))
            {
                foreach (ManagementObject row in searcher.Get()) { rows.Add(row); }
            }
            return rows;
        }

        static string Str(ManagementBaseObject o, string name)
        {
            try { object v = o[name]; return v == null ? "" : v.ToString().Trim(); }
            catch (Exception) { return ""; }
        }

        static long Num(ManagementBaseObject o, string name)
        {
            try { object v = o[name]; return v == null ? 0 : Convert.ToInt64(v); }
            catch (Exception) { return 0; }
        }

        static bool Flag(ManagementBaseObject o, string name)
        {
            try { object v = o[name]; return v != null && Convert.ToBoolean(v); }
            catch (Exception) { return false; }
        }

        static string Letter(object value)
        {
            if (value == null) { return ""; }
            char c = Convert.ToChar(value);
            return char.IsLetter(c) ? c.ToString().ToUpperInvariant() : "";
        }

        static string BusName(int bus)
        {
            switch (bus)
            {
                case 7: return "USB";
                case 11: return "SATA";
                case 17: return "NVMe";
                case 3: return "ATA";
                case 8: return "RAID";
                case 10: return "SAS";
                case 12: return "SD card";
                case 14: return "Virtual";
                case 15: return "File-backed virtual";
                case 16: return "Storage Spaces";
                default: return "";
            }
        }

        static string StyleName(int style) { return style == 1 ? "MBR" : style == 2 ? "GPT" : "RAW"; }

        static string HealthName(int health) { return health == 0 ? "Healthy" : health == 1 ? "Warning" : health == 2 ? "Unhealthy" : ""; }

        static string TypeName(PartInfo p)
        {
            switch (p.GptType)
            {
                case "c12a7328-f81f-11d2-ba4b-00a0c93ec93b": return "EFI system";
                case "e3c9e316-0b5c-4db8-817d-f92df00215ae": return "Reserved";
                case "de94bba4-06d1-4d40-a16a-bfd50179d6ac": return "Recovery";
                case "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7": return "Data";
                case "5808c8aa-7e8f-42e0-85d2-e1e90434cfb3": return "Dynamic disk";
                case "af9b60a0-1431-4f62-bc68-3311714a69ad": return "Dynamic disk";
                case "e75caf8f-f680-4cee-afa3-b001e56efc2d": return "Storage Spaces";
                case "0fc63daf-8483-4772-8e79-3d69d8477de4": return "Linux";
                case "0657fd6d-a4ab-43c4-84e5-0933c84b4f4f": return "Linux swap";
            }
            if (p.GptType != "") { return "Other"; }
            switch (p.MbrType)
            {
                case 7: return p.IsSystem && p.Size < 1024L * 1024 * 1024 ? "System Reserved" : "Data";
                case 0x27: return "Recovery";
                case 0x0b: case 0x0c: case 0x06: case 0x0e: return "FAT";
                case 0x42: return "Dynamic disk";
                case 0x83: return "Linux";
                case 0x82: return "Linux swap";
                case 0x05: case 0x0f: return "Extended";
                default: return "Other";
            }
        }
    }

    /// <summary>Wording helpers shared by the window and the command line.</summary>
    public static class Text
    {
        public static string Bytes(long bytes)
        {
            if (bytes < 0) { return "?"; }
            double gb = bytes / 1000000000.0;
            if (gb >= 1000) { return (gb / 1000).ToString("0.#") + " TB"; }
            if (gb >= 10) { return gb.ToString("0") + " GB"; }
            if (gb >= 1) { return gb.ToString("0.#") + " GB"; }
            if (bytes >= 1000000) { return (bytes / 1000000.0).ToString("0") + " MB"; }
            if (bytes >= 1000) { return (bytes / 1000.0).ToString("0") + " KB"; }
            return bytes + " bytes";
        }
    }
}
