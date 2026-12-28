using System;
using System.Collections.Generic;
using System.IO;
using System.Management;
using System.Text.RegularExpressions;

namespace DiskTools
{
    /// <summary>A disk controller in the PC this is running on, with the IDs Windows uses to pick its driver.</summary>
    public class ControllerInfo
    {
        public string Name = "";
        public List<string> HardwareIds = new List<string>();
        public List<string> CompatibleIds = new List<string>();
        /// <summary>The driver file it uses now: "oemNN.inf" for an added one, another name for one that came with Windows, empty for none.</summary>
        public string Inf = "";
        public bool HasDriver;
        /// <summary>The most exact ID, for showing to the person.</summary>
        public string Id { get { return HardwareIds.Count > 0 ? HardwareIds[0] : CompatibleIds.Count > 0 ? CompatibleIds[0] : ""; } }
    }

    /// <summary>One driver file (.inf) found in a folder, and which controller in this PC it is for.</summary>
    public class DriverInfo
    {
        public string Path = "";
        public string File = "";
        public string Provider = "";
        public string Class = "";
        public string Version = "";
        public List<string> Ids = new List<string>();
        /// <summary>The controller's name when one of this driver's IDs is that controller's own hardware ID.</summary>
        public string Matches = "";
        /// <summary>The ID that matched.</summary>
        public string MatchedId = "";
        /// <summary>True when it only matched a general "any controller of this kind" ID, not the controller's own.</summary>
        public bool GeneralMatch;
        public bool IsMatch { get { return Matches != ""; } }
    }

    /// <summary>
    /// Finds this PC's disk controllers and checks driver files against them, so only a driver that is really for
    /// one of the controllers gets added to a Windows being moved to this PC.
    /// </summary>
    public static class Drivers
    {
        /// <summary>The disk controllers Windows can see in this PC, with or without a driver.</summary>
        public static List<ControllerInfo> Controllers()
        {
            Dictionary<string, string> infs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (ManagementObject d in Disks.Query(@"root\CIMV2", "SELECT DeviceID, InfName FROM Win32_PnPSignedDriver"))
                {
                    string id = Convert.ToString(d["DeviceID"]);
                    if (id != "") { infs[id] = Convert.ToString(d["InfName"]); }
                }
            }
            catch (Exception) { }
            List<ControllerInfo> list = new List<ControllerInfo>();
            foreach (ManagementObject e in Disks.Query(@"root\CIMV2", "SELECT Name, DeviceID, PNPClass, HardwareID, CompatibleID, ConfigManagerErrorCode FROM Win32_PnPEntity"))
            {
                string kind = Convert.ToString(e["PNPClass"]);
                List<string> hardware = Strings(e["HardwareID"]), compatible = Strings(e["CompatibleID"]);
                // A controller with no driver yet has no class; it is known by its PCI class code 01 (mass storage).
                bool storage = string.Equals(kind, "SCSIAdapter", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "HDC", StringComparison.OrdinalIgnoreCase)
                    || compatible.Exists(delegate(string c) { return c.StartsWith(@"PCI\CC_01", StringComparison.OrdinalIgnoreCase); })
                    || hardware.Exists(delegate(string c) { return c.IndexOf("&CC_01", StringComparison.OrdinalIgnoreCase) >= 0; });
                if (!storage) { continue; }
                ControllerInfo c2 = new ControllerInfo();
                c2.Name = Convert.ToString(e["Name"]);
                c2.HardwareIds = hardware;
                c2.CompatibleIds = compatible;
                string inf;
                if (infs.TryGetValue(Convert.ToString(e["DeviceID"]), out inf)) { c2.Inf = inf ?? ""; }
                int problem = e["ConfigManagerErrorCode"] == null ? 0 : Convert.ToInt32(e["ConfigManagerErrorCode"]);
                c2.HasDriver = c2.Inf != "" && problem != 28 && problem != 1;
                // Windows' own pretend controllers (Storage Spaces, the VHD mounter) are not hardware and need no driver.
                if (c2.Id.StartsWith(@"Root\", StringComparison.OrdinalIgnoreCase) || c2.Id.StartsWith("{") || c2.Id.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase)) { continue; }
                if (c2.Name == "") { c2.Name = "Disk controller"; }
                list.Add(c2);
            }
            return list;
        }

        static List<string> Strings(object value)
        {
            List<string> list = new List<string>();
            string[] many = value as string[];
            if (many != null) { foreach (string one in many) { if (!string.IsNullOrEmpty(one)) { list.Add(one); } } }
            return list;
        }

        static readonly Regex IdLike = new Regex(@"^[A-Za-z0-9_\*]+\\[^\s,;""]+$|^\*[A-Za-z0-9]+$", RegexOptions.Compiled);

        /// <summary>Read what a driver file says about itself: who made it, its class and version, and every hardware ID it is for.</summary>
        public static DriverInfo Parse(string text, string path)
        {
            DriverInfo d = new DriverInfo();
            d.Path = path;
            d.File = System.IO.Path.GetFileName(path);
            Dictionary<string, string> strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string section = "";
            List<string[]> models = new List<string[]>();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw;
                int comment = CommentAt(line);
                if (comment >= 0) { line = line.Substring(0, comment); }
                line = line.Trim();
                if (line == "") { continue; }
                if (line[0] == '[' && line.EndsWith("]")) { section = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant(); continue; }
                int equals = line.IndexOf('=');
                if (equals <= 0) { continue; }
                string key = line.Substring(0, equals).Trim(), value = line.Substring(equals + 1).Trim();
                if (section == "strings" || section.StartsWith("strings.")) { if (!strings.ContainsKey(key)) { strings[key] = value.Trim('"'); } continue; }
                if (section == "version")
                {
                    if (key.Equals("Provider", StringComparison.OrdinalIgnoreCase)) { d.Provider = value; }
                    else if (key.Equals("Class", StringComparison.OrdinalIgnoreCase)) { d.Class = value; }
                    else if (key.Equals("DriverVer", StringComparison.OrdinalIgnoreCase)) { d.Version = value; }
                    continue;
                }
                // A models line: "description" = install-section, hardware-id [, more ids]
                string[] parts = value.Split(',');
                if (parts.Length >= 2) { models.Add(parts); }
            }
            foreach (string[] parts in models)
            {
                for (int i = 1; i < parts.Length; i++)
                {
                    string id = parts[i].Trim().Trim('"');
                    if (IdLike.IsMatch(id) && !d.Ids.Exists(delegate(string have) { return have.Equals(id, StringComparison.OrdinalIgnoreCase); })) { d.Ids.Add(id); }
                }
            }
            d.Provider = Expand(d.Provider, strings);
            d.Class = Expand(d.Class, strings);
            return d;
        }

        static int CommentAt(string line)
        {
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                if (line[i] == '"') { quoted = !quoted; }
                else if (line[i] == ';' && !quoted) { return i; }
            }
            return -1;
        }

        static string Expand(string value, Dictionary<string, string> strings)
        {
            value = value.Trim().Trim('"');
            if (value.Length > 2 && value[0] == '%' && value[value.Length - 1] == '%')
            {
                string found;
                if (strings.TryGetValue(value.Substring(1, value.Length - 2), out found)) { return found; }
            }
            return value;
        }

        /// <summary>Every driver file under a folder (at most 2,000), each checked against the controllers given.</summary>
        public static List<DriverInfo> Scan(string folder, List<ControllerInfo> controllers)
        {
            List<DriverInfo> list = new List<DriverInfo>();
            string[] files;
            try { files = Directory.GetFiles(folder, "*.inf", SearchOption.AllDirectories); }
            catch (Exception) { return list; }
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                if (list.Count >= 2000) { break; }
                try
                {
                    if (new FileInfo(file).Length > 8 * 1024 * 1024) { continue; }
                    DriverInfo d = Parse(File.ReadAllText(file), file);
                    Match(d, controllers);
                    list.Add(d);
                }
                catch (Exception) { }
            }
            // The ones that are for this PC first: the controller's own ID, then a general match, then the rest by name.
            list.Sort(delegate(DriverInfo x, DriverInfo y)
            {
                int rx = !x.IsMatch ? 2 : x.GeneralMatch ? 1 : 0, ry = !y.IsMatch ? 2 : y.GeneralMatch ? 1 : 0;
                return rx != ry ? rx.CompareTo(ry) : string.Compare(x.File, y.File, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        /// <summary>Is this driver for one of these controllers? The controller's own ID counts first, a general one second.</summary>
        public static void Match(DriverInfo d, List<ControllerInfo> controllers)
        {
            foreach (ControllerInfo c in controllers)
            {
                foreach (string id in c.HardwareIds)
                {
                    if (d.Ids.Exists(delegate(string have) { return have.Equals(id, StringComparison.OrdinalIgnoreCase); })) { d.Matches = c.Name; d.MatchedId = id; d.GeneralMatch = false; return; }
                }
            }
            foreach (ControllerInfo c in controllers)
            {
                foreach (string id in c.CompatibleIds)
                {
                    if (d.Ids.Exists(delegate(string have) { return have.Equals(id, StringComparison.OrdinalIgnoreCase); })) { d.Matches = c.Name; d.MatchedId = id; d.GeneralMatch = true; return; }
                }
            }
        }
    }
}
