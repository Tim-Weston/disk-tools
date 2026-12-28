using System;
using System.Collections.Generic;
using System.IO;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;

namespace DiskTools
{
    /// <summary>One drive as BitLocker sees it.</summary>
    public class BitLockerVolume
    {
        public string Letter = "";
        /// <summary>off, on, suspended, locked, encrypting, decrypting or paused (a conversion that was stopped part way).</summary>
        public string State = "off";
        public int Percent = -1;
        public bool Locked;
        public bool HasRecoveryKey;
        /// <summary>How it can be opened: TPM, Recovery password, Password, Key file ...</summary>
        public List<string> Protectors = new List<string>();
        public string Label = "";
        public long Size;
        public int Disk = -1;

        public string Words()
        {
            switch (State)
            {
                case "on": return "On (encrypted, protected)";
                case "suspended": return "Suspended (encrypted, but not protected)";
                case "locked": return "Locked";
                case "encrypting": return "Encrypting" + (Percent >= 0 ? ", " + Percent + "% done" : "");
                case "decrypting": return "Turning off" + (Percent >= 0 ? ", " + Percent + "% still encrypted" : "");
                case "paused": return "Paused part way" + (Percent >= 0 ? ", " + Percent + "% encrypted" : "");
                default: return "Off";
            }
        }
    }

    public class RecoveryKey
    {
        public string Id = "";
        public string Password = "";
    }

    /// <summary>What a BitLocker action did. Text is for the person; Keys is filled when a recovery key was made or read.</summary>
    public class BitLockerResult
    {
        public bool Ok;
        public string Text = "";
        public List<RecoveryKey> Keys = new List<RecoveryKey>();
    }

    /// <summary>
    /// BitLocker management: status, unlock,
    /// recovery keys, suspend and resume, turn off, turn on, lock. Everything except turning on goes through Windows'
    /// own Win32_EncryptableVolume, so a password or recovery key is never put on a command line. Turning on uses
    /// manage-bde, which makes the key itself.
    /// </summary>
    public static class BitLocker
    {
        const string Scope = @"root\CIMV2\Security\MicrosoftVolumeEncryption";

        /// <summary>The state word from the three numbers Windows gives. Locked is asked first: a locked drive's other numbers mean nothing.</summary>
        public static string StateOf(int conversion, int protection, bool locked)
        {
            if (locked || protection == 2) { return "locked"; }
            if (conversion == 0) { return "off"; }
            if (conversion == 2) { return "encrypting"; }
            if (conversion == 3) { return "decrypting"; }
            if (conversion == 4 || conversion == 5) { return "paused"; }
            return protection == 1 ? "on" : "suspended";
        }

        /// <summary>48 digits in eight groups of six, however it was typed; empty when the text is not a recovery key.</summary>
        public static string AsRecoveryKey(string typed)
        {
            string digits = Regex.Replace(typed ?? "", @"[\s-]", "");
            if (!Regex.IsMatch(digits, @"^\d{48}$")) { return ""; }
            StringBuilder b = new StringBuilder();
            for (int i = 0; i < 48; i += 6) { if (i > 0) { b.Append('-'); } b.Append(digits, i, 6); }
            return b.ToString();
        }

        /// <summary>Windows' answer as words a person can act on.</summary>
        public static string Explain(uint code)
        {
            switch (code)
            {
                case 0: return "";
                case 0x80310000: return "The drive is locked. Unlock it first.";
                case 0x80310001: return "The drive is not encrypted.";
                case 0x80310008: return "BitLocker is not turned on for this drive.";
                case 0x80310027: return "That password or recovery key is not right for this drive.";
                case 0x80310033: return "This drive has no key of that kind.";
                case 0x80310035: return "That is not a valid recovery key: a digit is wrong. Check it against the key ID shown on the recovery screen.";
                case 0x80310028: return "That only works on the Windows drive.";
                case 0x80310021: return "The drive is in use and could not be locked. Close what is using it and try again.";
                case 0x80310030: return "The Windows drive cannot be locked while Windows is running from it.";
                case 0x8031002D: return "This is the Windows drive: it cannot be locked or unlocked here.";
                case 0x80310019: return "Another BitLocker change is still running on this drive. Let it finish.";
                case 0x80310060: return "A group policy on this PC does not allow that.";
                case 0x80070005: return "Windows refused (access denied). Run Disk Tools as administrator.";
                case 0x80070057: return "Windows did not accept that key. A recovery key is 48 digits.";
                default: return "Windows answered 0x" + code.ToString("X8") + ".";
            }
        }

        static ManagementObject Find(string letter)
        {
            letter = Clean(letter);
            foreach (ManagementObject v in Disks.Query(Scope, "SELECT * FROM Win32_EncryptableVolume"))
            {
                if (string.Equals(Convert.ToString(v["DriveLetter"]), letter + ":", StringComparison.OrdinalIgnoreCase)) { return v; }
            }
            throw new InvalidOperationException("Windows has no drive " + letter + ": that BitLocker can work on.");
        }

        /// <summary>"e", "E:" or "E:\" to "E". Anything else is refused, so a letter can go on a command line safely.</summary>
        public static string Clean(string letter)
        {
            string l = (letter ?? "").Trim().TrimEnd('\\').TrimEnd(':').ToUpperInvariant();
            if (l.Length != 1 || l[0] < 'A' || l[0] > 'Z') { throw new ArgumentException("Give the drive as a letter, like E:"); }
            return l;
        }

        static uint Call(ManagementObject volume, string method, ManagementBaseObject input, out ManagementBaseObject output)
        {
            output = volume.InvokeMethod(method, input, null);
            return Convert.ToUInt32(output["ReturnValue"]);
        }

        static uint Call(ManagementObject volume, string method, string name, object value, out ManagementBaseObject output)
        {
            ManagementBaseObject input = volume.GetMethodParameters(method);
            if (name != null) { input[name] = value; }
            return Call(volume, method, input, out output);
        }

        static string KindOf(int type)
        {
            switch (type)
            {
                case 1: return "TPM";
                case 2: return "Key file";
                case 3: return "Recovery password";
                case 4: return "TPM and PIN";
                case 5: return "TPM and key file";
                case 6: return "TPM, PIN and key file";
                case 7: return "Certificate";
                case 8: return "Password";
                case 9: return "TPM certificate";
                case 10: return "Account";
                default: return "Other";
            }
        }

        /// <summary>Every lettered drive BitLocker can work on. Reads only. Empty when this Windows has no BitLocker.</summary>
        public static List<BitLockerVolume> List()
        {
            List<BitLockerVolume> list = new List<BitLockerVolume>();
            List<ManagementObject> rows;
            try { rows = Disks.Query(Scope, "SELECT * FROM Win32_EncryptableVolume"); } catch (Exception) { return list; }
            Dictionary<string, PartInfo> parts = new Dictionary<string, PartInfo>();
            Dictionary<string, int> diskOf = new Dictionary<string, int>();
            try
            {
                foreach (DiskInfo d in Disks.List()) { foreach (PartInfo p in d.Parts) { if (p.Letter != "") { parts[p.Letter] = p; diskOf[p.Letter] = d.Number; } } }
            }
            catch (Exception) { }
            foreach (ManagementObject v in rows)
            {
                string letter = Convert.ToString(v["DriveLetter"]).TrimEnd(':').ToUpperInvariant();
                if (letter == "") { continue; }
                BitLockerVolume b = new BitLockerVolume();
                b.Letter = letter;
                ManagementBaseObject o;
                try { if (Call(v, "GetLockStatus", null, null, out o) == 0) { b.Locked = Convert.ToInt32(o["LockStatus"]) == 1; } } catch (Exception) { }
                int conversion = 0, protection = 0;
                try { protection = Convert.ToInt32(v["ProtectionStatus"]); } catch (Exception) { }
                try
                {
                    if (Call(v, "GetConversionStatus", "PrecisionFactor", (uint)0, out o) == 0)
                    {
                        conversion = Convert.ToInt32(o["ConversionStatus"]);
                        b.Percent = Convert.ToInt32(o["EncryptionPercentage"]);
                    }
                }
                catch (Exception) { }
                b.State = StateOf(conversion, protection, b.Locked);
                try
                {
                    if (Call(v, "GetKeyProtectors", "KeyProtectorType", (uint)0, out o) == 0 && o["VolumeKeyProtectorID"] != null)
                    {
                        foreach (string id in (string[])o["VolumeKeyProtectorID"])
                        {
                            ManagementBaseObject t;
                            if (Call(v, "GetKeyProtectorType", "VolumeKeyProtectorID", id, out t) != 0) { continue; }
                            int type = Convert.ToInt32(t["KeyProtectorType"]);
                            string kind = KindOf(type);
                            if (!b.Protectors.Contains(kind)) { b.Protectors.Add(kind); }
                            if (type == 3) { b.HasRecoveryKey = true; }
                        }
                    }
                }
                catch (Exception) { }
                PartInfo part;
                if (parts.TryGetValue(letter, out part)) { b.Label = part.Label; b.Size = part.Size; b.Disk = diskOf[letter]; }
                list.Add(b);
            }
            list.Sort(delegate(BitLockerVolume x, BitLockerVolume y) { return string.CompareOrdinal(x.Letter, y.Letter); });
            return list;
        }

        /// <summary>The drive's recovery passwords with their key IDs (the recovery screen asks for a key by its ID). The drive must be unlocked.</summary>
        public static BitLockerResult Keys(string letter)
        {
            BitLockerResult r = new BitLockerResult();
            try
            {
                ManagementObject v = Find(letter);
                ManagementBaseObject o;
                uint code = Call(v, "GetKeyProtectors", "KeyProtectorType", (uint)3, out o);
                if (code != 0) { r.Text = Explain(code); return r; }
                string[] ids = o["VolumeKeyProtectorID"] as string[] ?? new string[0];
                foreach (string id in ids)
                {
                    ManagementBaseObject k;
                    code = Call(v, "GetKeyProtectorNumericalPassword", "VolumeKeyProtectorID", id, out k);
                    if (code != 0) { r.Text = Explain(code); return r; }
                    RecoveryKey key = new RecoveryKey();
                    key.Id = id;
                    key.Password = Convert.ToString(k["NumericalPassword"]);
                    r.Keys.Add(key);
                }
                r.Ok = r.Keys.Count > 0;
                r.Text = r.Ok ? r.Keys.Count + (r.Keys.Count == 1 ? " recovery key" : " recovery keys") + " on " + Clean(letter) + ":." : Clean(letter) + ": has no recovery password.";
            }
            catch (Exception e) { r.Text = e.Message; }
            return r;
        }

        /// <summary>The text that goes in a saved key file, the same shape the BitLocker Manager script writes.</summary>
        public static string KeyFileText(string letter, List<RecoveryKey> keys)
        {
            StringBuilder b = new StringBuilder();
            b.Append("BitLocker Recovery Key\r\nPC: ").Append(Environment.MachineName).Append("\r\nDrive: ").Append(Clean(letter)).Append(":\r\nDate: ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).Append("\r\n");
            foreach (RecoveryKey k in keys) { b.Append("\r\nKey ID: ").Append(k.Id).Append("\r\nRecovery password: ").Append(k.Password).Append("\r\n"); }
            return b.ToString();
        }

        /// <summary>Unlock with a 48-digit recovery key (typed any way) or, for a data drive, its password.</summary>
        public static BitLockerResult Unlock(string letter, string secret)
        {
            BitLockerResult r = new BitLockerResult();
            try
            {
                if (string.IsNullOrWhiteSpace(secret)) { r.Text = "Type the recovery key or the password."; return r; }
                ManagementObject v = Find(letter);
                ManagementBaseObject o;
                string key = AsRecoveryKey(secret);
                uint code = key != "" ? Call(v, "UnlockWithNumericalPassword", "NumericalPassword", key, out o) : Call(v, "UnlockWithPassphrase", "Passphrase", secret, out o);
                r.Ok = code == 0;
                r.Text = r.Ok ? Clean(letter) + ": is unlocked."
                    : key == "" && code == 0x80310033 ? "This drive has no password. It needs its 48-digit recovery key."
                    : Explain(code);
            }
            catch (Exception e) { r.Text = e.Message; }
            return r;
        }

        static BitLockerResult Simple(string letter, string method, string name, object value, string done)
        {
            BitLockerResult r = new BitLockerResult();
            try
            {
                string l = Clean(letter);
                BitLockerVolume now = List().Find(delegate(BitLockerVolume x) { return x.Letter == l; });
                if (now != null && now.State == "off") { r.Text = "BitLocker is not on for " + l + ":."; return r; }
                if (now != null && now.Locked && method != "Lock") { r.Text = l + ": is locked. Unlock it first."; return r; }
                ManagementBaseObject o;
                uint code = Call(Find(letter), method, name, value, out o);
                r.Ok = code == 0;
                r.Text = r.Ok ? Clean(letter) + ": " + done : Explain(code);
            }
            catch (Exception e) { r.Text = e.Message; }
            return r;
        }

        /// <summary>Protection off, files still encrypted. Stays off until Resume (the Windows drive too: no automatic return).</summary>
        public static BitLockerResult Suspend(string letter)
        {
            const string done = "protection is suspended. The files are still encrypted but anyone can open the drive until it is resumed.";
            // The count (0 = until resumed, never back by itself) is only taken for the Windows drive; a data drive is asked without it.
            BitLockerResult r = Simple(letter, "DisableKeyProtectors", "DisableCount", (uint)0, done);
            return r.Ok || r.Text != Explain(0x80310028) ? r : Simple(letter, "DisableKeyProtectors", null, null, done);
        }

        public static BitLockerResult Resume(string letter) { return Simple(letter, "EnableKeyProtectors", null, null, "protection is back on."); }

        /// <summary>Decrypts in the background; the files stay.</summary>
        public static BitLockerResult TurnOff(string letter) { return Simple(letter, "Decrypt", null, null, "BitLocker is turning off. Decrypting runs in the background and carries on after a restart."); }

        public static BitLockerResult Lock(string letter) { return Simple(letter, "Lock", "ForceDismount", false, "is locked."); }

        /// <summary>
        /// Turns BitLocker on with a new recovery password, encrypting only the space in use. Windows' manage-bde does it
        /// (on the Windows drive it adds the TPM itself). The new key comes back in Keys: it must be saved off this drive.
        /// </summary>
        public static BitLockerResult TurnOn(string letter)
        {
            BitLockerResult r = new BitLockerResult();
            try
            {
                string l = Clean(letter);
                BitLockerVolume now = List().Find(delegate(BitLockerVolume x) { return x.Letter == l; });
                if (now != null && now.State != "off") { r.Text = "BitLocker is already on for " + l + ": (" + now.Words() + ")."; return r; }
                string tool = Path.Combine(Environment.SystemDirectory, "manage-bde.exe");
                if (!File.Exists(tool)) { r.Text = "This Windows has no BitLocker (manage-bde is missing). Windows Home cannot turn BitLocker on."; return r; }
                Ran ran = Run.Tool(tool, "-on " + l + ": -RecoveryPassword -UsedSpaceOnly -SkipHardwareTest", null);
                BitLockerResult keys = Keys(l);
                r.Keys = keys.Keys;
                r.Ok = ran.Code == 0;
                r.Text = r.Ok ? l + ": BitLocker is turning on. Encrypting runs in the background. Save the recovery key somewhere other than this drive."
                    : ran.Output.Contains("0x8031005a") ? "This edition of Windows (Home) cannot turn BitLocker on. It can still unlock, suspend and turn off."
                    : "Windows would not turn BitLocker on: " + Run.Tail(ran.Output, 400);
                // A failed start can still have added the recovery password; it is reported so it is not lost.
            }
            catch (Exception e) { r.Text = e.Message; }
            return r;
        }
    }
}
