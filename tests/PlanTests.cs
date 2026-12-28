using System;
using DiskTools;

/// <summary>Checks of the rules that decide which disk may be wiped. Run by tests/run.sh under Mono.</summary>
public static class PlanTests
{
    static int failed;

    static bool Throws(Action act) { try { act(); return false; } catch (Exception) { return true; } }
    static void Check(string name, bool ok) { Console.WriteLine((ok ? "ok   " : "FAIL ") + name); if (!ok) { failed++; } }

    static DiskInfo Disk(int n, long gb, long usedGb, bool windows)
    {
        DiskInfo d = new DiskInfo();
        d.Number = n; d.Model = "Test " + n; d.Serial = "SER00" + n + "F4B2"; d.Size = gb * 1000000000L; d.Style = "GPT"; d.Health = "Healthy";
        d.IsBoot = windows; d.IsSystem = windows;
        if (usedGb >= 0)
        {
            PartInfo p = new PartInfo();
            p.Type = "Data"; p.Letter = windows ? "C" : "E"; p.Size = d.Size; p.Used = usedGb * 1000000000L;
            d.Parts.Add(p);
        }
        return d;
    }

    public static int Main()
    {
        DiskInfo win = Disk(0, 1000, 186, true), ssd = Disk(1, 480, -1, false), small = Disk(2, 120, -1, false), full = Disk(3, 2000, 640, false);

        Check("clone to an empty bigger-than-data SSD is allowed", Plan.Clone(win, ssd).Allowed);
        Check("the Windows disk is never a target", !Plan.Clone(ssd, win).Allowed && Plan.WhyNotATarget(win) != "");
        Check("the same disk twice is refused", !Plan.Clone(win, win).Allowed);
        Check("a target too small for the data is refused", !Plan.Clone(win, small).Allowed);
        Check("a target holding files is allowed with a warning naming them", Plan.Clone(win, full).Allowed && Plan.Clone(win, full).Warnings.Count == 2);

        DiskInfo locked = Disk(0, 1000, 186, true); locked.Parts[0].BitLocker = "on";
        Check("BitLocker on (unlocked) is allowed with a warning that the copy is not encrypted", Plan.Clone(locked, ssd).Allowed && Plan.Clone(locked, ssd).Warnings.Exists(delegate(string w) { return w.Contains("NOT be encrypted"); }));
        DiskInfo shut = Disk(0, 1000, 186, true); shut.Parts[0].BitLocker = "locked";
        Check("BitLocker locked is refused", !Plan.Clone(shut, ssd).Allowed);
        DiskInfo midway = Disk(0, 1000, 186, true); midway.Parts[0].BitLocker = "encrypting";
        Check("BitLocker part way through encrypting is refused", !Plan.Clone(midway, ssd).Allowed);
        DiskInfo unlocked = Disk(0, 1000, 186, true); unlocked.Parts[0].BitLocker = "off";
        Check("BitLocker off is fine", Plan.Clone(unlocked, ssd).Allowed);
        DiskInfo held = Disk(0, 1000, 186, true); held.Parts[0].BitLocker = "suspended";
        Check("BitLocker suspended is allowed with the not-encrypted warning", Plan.Clone(held, ssd).Allowed && Plan.Clone(held, ssd).Warnings.Exists(delegate(string w) { return w.Contains("NOT be encrypted"); }));
        DiskInfo stuck = Disk(0, 1000, 186, true); stuck.Parts[0].BitLocker = "paused";
        Check("BitLocker paused part way is refused", !Plan.Clone(stuck, ssd).Allowed);
        System.Collections.Generic.List<WifiNetwork> nets = Wifi.Parse("Interface name : Wi-Fi\r\nThere are 3 networks currently visible.\r\n\r\nSSID 1 : Shop & Co\r\n    Network type            : Infrastructure\r\n    Authentication          : WPA2-Personal\r\n    Encryption              : CCMP\r\n    BSSID 1                 : aa:bb:cc:dd:ee:01\r\n         Signal             : 40%\r\n    BSSID 2                 : aa:bb:cc:dd:ee:02\r\n         Signal             : 82%\r\n\r\nSSID 2 : \r\n    Authentication          : WPA2-Personal\r\n         Signal             : 99%\r\n\r\nSSID 3 : Guest\r\n    Authentication          : Open\r\n    Encryption              : None\r\n         Signal             : 90%\r\n");
        Check("wifi: networks are read strongest first, hidden ones left out, best signal kept", nets.Count == 2 && nets[0].Name == "Guest" && nets[0].Open && nets[1].Name == "Shop & Co" && nets[1].Signal == 82 && !nets[1].Open);
        Check("wifi: the profile escapes the name and password and uses WPA2", Wifi.Profile(nets[1], "pass<word>&1").Contains("<name>Shop &amp; Co</name>") && Wifi.Profile(nets[1], "pass<word>&1").Contains("<keyMaterial>pass&lt;word&gt;&amp;1</keyMaterial>") && Wifi.Profile(nets[1], "x").Contains("WPA2PSK") && Wifi.Profile(nets[1], "x").Contains("<hex>53686F70202620436F</hex>"));
        Check("wifi: an open network's profile has no key", !Wifi.Profile(nets[0], "").Contains("sharedKey") && Wifi.Profile(nets[0], "").Contains("<authentication>open</authentication>"));
        Check("BitLocker state: locked wins over everything", BitLocker.StateOf(1, 2, false) == "locked" && BitLocker.StateOf(0, 0, true) == "locked");
        Check("BitLocker state: off, on, suspended, encrypting, decrypting, paused", BitLocker.StateOf(0, 0, false) == "off" && BitLocker.StateOf(1, 1, false) == "on" && BitLocker.StateOf(1, 0, false) == "suspended" && BitLocker.StateOf(2, 0, false) == "encrypting" && BitLocker.StateOf(3, 0, false) == "decrypting" && BitLocker.StateOf(4, 0, false) == "paused");
        Check("BitLocker recovery key: 48 digits typed any way become eight groups", BitLocker.AsRecoveryKey(" 111111 222222-333333444444 555555-666666-777777-888888 ") == "111111-222222-333333-444444-555555-666666-777777-888888");
        Check("BitLocker recovery key: a password is not a key", BitLocker.AsRecoveryKey("hunter2") == "" && BitLocker.AsRecoveryKey("12345") == "");
        Check("BitLocker drive letter: e, E: and E:\\ are E; anything else is refused", BitLocker.Clean("e") == "E" && BitLocker.Clean("E:") == "E" && BitLocker.Clean("E:\\") == "E" && Throws(delegate { BitLocker.Clean("E: -off"); }) && Throws(delegate { BitLocker.Clean(""); }));

        DiskInfo dual = Disk(0, 1000, 186, true); PartInfo linux = new PartInfo(); linux.Type = "Linux"; linux.Size = 50000000000L; dual.Parts.Add(linux);
        Check("dual boot with Linux is refused", !Plan.Clone(dual, Disk(1, 2000, -1, false)).Allowed);

        DiskInfo sick = Disk(0, 1000, 186, true); sick.Health = "Warning";
        Check("an unhealthy source is sent to Rescue", !Plan.Clone(sick, ssd).Allowed);

        DiskInfo ro = Disk(1, 480, -1, false); ro.IsReadOnly = true;
        Check("a read-only target is refused", !Plan.Clone(win, ro).Allowed);

        Check("serial tail confirms, any case", Plan.SerialConfirmed(ssd, "f4b2"));
        Check("wrong serial tail does not confirm", !Plan.SerialConfirmed(ssd, "F4B3"));
        DiskInfo noSerial = Disk(1, 480, -1, false); noSerial.Serial = "";
        Check("a disk with no serial can never be confirmed", !Plan.SerialConfirmed(noSerial, ""));

        long gb = 1000000000L;
        Check("an image to a roomy folder is allowed", Plan.Image(win, 500 * gb, false).Allowed);
        Check("an image into a folder on the same disk is refused", !Plan.Image(win, 500 * gb, true).Allowed);
        Check("an image into a folder with too little room is refused", !Plan.Image(win, 50 * gb, false).Allowed);
        Check("an image to a folder of unknown room is allowed with a warning", Plan.Image(win, -1, false).Allowed && Plan.Image(win, -1, false).Warnings.Count == 1);
        Check("an image of an unlocked BitLocker disk is allowed with the not-encrypted warning", Plan.Image(locked, 500 * gb, false).Allowed && Plan.Image(locked, 500 * gb, false).Warnings.Count >= 1);
        Check("an image of a locked BitLocker disk is refused", !Plan.Image(shut, 500 * gb, false).Allowed);
        ImageInfo saved = new ImageInfo(); saved.WindowsUsed = 186 * gb; saved.RecoverySize = 1 * gb;
        Check("a restore onto a big enough disk is allowed", Plan.Restore(saved, ssd, false).Allowed);
        Check("a restore onto the Windows disk is refused", !Plan.Restore(saved, win, false).Allowed);
        Check("a restore onto the disk holding the image is refused", !Plan.Restore(saved, ssd, true).Allowed);
        Check("a restore onto a disk too small is refused", !Plan.Restore(saved, small, false).Allowed);

        Console.WriteLine(failed == 0 ? "All passed" : failed + " failed");
        HealthFacts good = new HealthFacts(); good.WindowsHealth = "Healthy"; good.SmartRead = true; good.Reallocated = 0; good.Pending = 0; good.Uncorrectable = 0; good.SampleReads = 48; good.SampleSlowestMs = 12; good.EventsRead = true;
        Check("a clean disk is good", Plan.Health(good).Level == "good");
        HealthFacts f1 = new HealthFacts(); f1.Pending = 8;
        Check("sectors waiting to be replaced means failing", Plan.Health(f1).Failing);
        HealthFacts f2 = new HealthFacts(); f2.PredictFailure = true;
        Check("the drive's own failure flag means failing", Plan.Health(f2).Failing);
        HealthFacts f3 = new HealthFacts(); f3.Reallocated = 4;
        Check("a few replaced sectors is caution, not failing", Plan.Health(f3).Level == "caution");
        HealthFacts f4 = new HealthFacts(); f4.Reallocated = 400;
        Check("hundreds of replaced sectors is failing", Plan.Health(f4).Failing);
        HealthFacts f5 = new HealthFacts(); f5.SampleReads = 48; f5.SampleFailed = 1;
        Check("a failed test read means failing", Plan.Health(f5).Failing);
        HealthFacts f6 = new HealthFacts(); f6.SampleReads = 48; f6.SampleSlowestMs = 4200;
        Check("a very slow test read is caution", Plan.Health(f6).Level == "caution");
        HealthFacts f7 = new HealthFacts(); f7.BadBlockEvents = 2;
        Check("a bad block in Windows' log means failing", Plan.Health(f7).Failing);
        HealthFacts f8 = new HealthFacts(); f8.DirtyVolumes.Add("C"); f8.Temperature = 40;
        Check("a volume wanting a disk check is caution", Plan.Health(f8).Level == "caution");
        HealthFacts f9 = new HealthFacts(); f9.Media = "hard disk"; f9.Temperature = 58;
        Check("a hot hard disk is caution", Plan.Health(f9).Level == "caution");
        Verdict hv = new Verdict(); Plan.ApplyHealth(Plan.Health(f1), 0, hv, "Clone");
        Check("a failing disk refuses the job and names Rescue", !hv.Allowed && hv.Refusals[0].Contains("Rescue"));
        Verdict cv = new Verdict(); Plan.ApplyHealth(Plan.Health(f3), 0, cv, "Clone");
        Check("a caution disk is allowed with a warning", cv.Allowed && cv.Warnings.Count == 1);

        RescueMap map = new RescueMap(1000);
        map.Set(100, 200, RescueMap.Good);
        map.Set(300, 50, RescueMap.Untrimmed);
        Check("map: marks split the disk into stretches", map.Count == 4 && map.StateAt(99) == '?' && map.StateAt(100) == '+' && map.StateAt(299) == '+' && map.StateAt(300) == '*' && map.StateAt(350) == '?');
        map.Set(300, 50, RescueMap.Good);
        Check("map: neighbours in the same state join", map.Count == 3 && map.Total(RescueMap.Good) == 250);
        long ms, mz;
        Check("map: next untried from the start", map.Next('?', 0, 1000, 64, out ms, out mz) && ms == 0 && mz == 64);
        Check("map: next untried skips the copied part", map.Next('?', 150, 1000, 1000, out ms, out mz) && ms == 350 && mz == 650);
        Check("map: next respects the limit", map.Next('?', 150, 400, 1000, out ms, out mz) && ms == 350 && mz == 50 && !map.Next('?', 150, 350, 1000, out ms, out mz));
        Check("map: previous takes from the end", map.Previous('?', 0, 1000, 100, out ms, out mz) && ms == 900 && mz == 100);
        Check("map: previous within a limit", map.Previous('?', 0, 340, 1000, out ms, out mz) && ms == 0 && mz == 100);
        Check("map: totals inside a range", map.TotalIn('+', 0, 200) == 100 && map.TotalIn('?', 340, 100) == 90);
        map.Set(500, 8, RescueMap.Bad); map.Set(0, 1000, RescueMap.Good); 
        Check("map: one mark over everything leaves one stretch", map.Count == 1 && map.Total('+') == 1000);
        map.Set(10, 5, RescueMap.Bad); map.Set(15, 5, RescueMap.Unscraped); map.Set(900, 100, RescueMap.Untried);
        string mapFile = System.IO.Path.GetTempFileName();
        map.Position = 20; map.Pass = 3; map.Save(mapFile, "test");
        RescueMap back = RescueMap.Load(mapFile, 1000);
        Check("map: saved and read back the same", back.Count == map.Count && back.Total('-') == 5 && back.Total('/') == 5 && back.Total('?') == 100 && back.Position == 20 && back.Pass == 3);
        Check("map: what is not copied is listed joined up", map.NotGood(false).Count == 1 && map.NotGood(false)[0].Key == 10 && map.NotGood(false)[0].Value == 10 && map.NotGood(true).Count == 2);
        bool wrongSize = false; try { RescueMap.Load(mapFile, 2000); } catch (System.IO.InvalidDataException) { wrongSize = true; }
        Check("map: a map for another size of disk is refused", wrongSize);
        System.IO.File.Delete(mapFile);
        Random rnd = new Random(7); RescueMap fuzz = new RescueMap(4096); char[] model = new char[4096]; for (int k = 0; k < 4096; k++) { model[k] = '?'; }
        string kinds = "?+*/-"; bool fuzzOk = true;
        for (int k = 0; k < 3000 && fuzzOk; k++)
        {
            int a = rnd.Next(4096), n = 1 + rnd.Next(300); char st = kinds[rnd.Next(5)];
            fuzz.Set(a, n, st); for (int q = a; q < Math.Min(4096, a + n); q++) { model[q] = st; }
            if (k % 50 == 0)
            {
                int runs = 1; for (int q = 1; q < 4096; q++) { if (model[q] != model[q - 1]) { runs++; } }
                for (int q = 0; q < 4096; q += 7) { if (fuzz.StateAt(q) != model[q]) { fuzzOk = false; } }
                if (fuzz.Count != runs) { fuzzOk = false; }
            }
        }
        Check("map: 3000 random marks match a simple model", fuzzOk);

        System.Collections.Generic.List<Extent> ea = new System.Collections.Generic.List<Extent>(); ea.Add(new Extent(50, 10)); ea.Add(new Extent(0, 10)); ea.Add(new Extent(8, 5)); ea.Add(new Extent(60, 5));
        System.Collections.Generic.List<Extent> tidy = Extents.Tidy(ea);
        Check("stretches: sorted and joined", tidy.Count == 2 && tidy[0].Start == 0 && tidy[0].Count == 13 && tidy[1].Start == 50 && tidy[1].Count == 15);
        System.Collections.Generic.List<Extent> eb = new System.Collections.Generic.List<Extent>(); eb.Add(new Extent(5, 3)); eb.Add(new Extent(12, 40)); eb.Add(new Extent(64, 100));
        System.Collections.Generic.List<Extent> cut = Extents.Subtract(tidy, eb);
        Check("stretches: taking one list from another", cut.Count == 3 && cut[0].Start == 0 && cut[0].Count == 5 && cut[1].Start == 8 && cut[1].Count == 4 && cut[2].Start == 52 && cut[2].Count == 12 && Extents.Total(cut) == 21);
        Check("ntfs: a sector that is not NTFS is refused", NtfsScan.FromBoot(new byte[512]) == null);

        DiskInfo dying = Disk(2, 500, 120, false);
        Check("rescue: a second disk into a folder with room is allowed", Plan.Rescue(dying, 600000000000L, false).Allowed);
        Check("rescue: the disk Windows runs from is refused", !Plan.Rescue(win, 2000000000000L, false).Allowed);
        Check("rescue: a folder on the failing disk is refused", !Plan.Rescue(dying, 600000000000L, true).Allowed);
        Check("rescue: less room than the files is refused", !Plan.Rescue(dying, 100000000000L, false).Allowed);
        Check("rescue: room for what is in use with a quarter to spare is fine, no warning", Plan.Rescue(dying, 200000000000L, false).Allowed && Plan.Rescue(dying, 200000000000L, false).Warnings.Count == 0);
        Check("rescue: barely more room than what is in use is a warning", Plan.Rescue(dying, 125000000000L, false).Allowed && Plan.Rescue(dying, 125000000000L, false).Warnings.Count == 1);

        // The expandable VHD: write scattered pieces, read them back, reopen and read again. tests/run.sh then has
        // qemu-img check the file and compare it with a plain picture written alongside.
        string vhdPath = Environment.GetEnvironmentVariable("VHD_TEST_OUT");
        if (!string.IsNullOrEmpty(vhdPath))
        {
            long vsize = 300L * 1024 * 1024;
            byte[] plain = new byte[vsize];
            System.IO.File.Delete(vhdPath);
            Random vr = new Random(99); bool vok = true;
            using (VhdFile vhd = new VhdFile(vhdPath, vsize))
            {
                for (int k = 0; k < 300; k++)
                {
                    int count = 512 * (1 + vr.Next(3000));
                    long at = (long)vr.Next((int)((vsize - count) / 512)) * 512;
                    if (k < 3) { at = k == 0 ? 0 : k == 1 ? vsize - count : 512 * 1024 - 1024; }
                    byte[] piece = new byte[count]; vr.NextBytes(piece);
                    vhd.Write(at, piece, count); Buffer.BlockCopy(piece, 0, plain, (int)at, count);
                }
                byte[] back1 = new byte[1024 * 1024];
                for (long at = 0; at < vsize && vok; at += back1.Length)
                {
                    vok = vhd.Read(at, back1, back1.Length);
                    for (int q = 0; vok && q < back1.Length; q++) { if (back1[q] != plain[at + q]) { vok = false; } }
                }
            }
            Check("vhd: scattered writes read back the same", vok);
            using (VhdFile again = new VhdFile(vhdPath, vsize))
            {
                byte[] more = new byte[4096]; vr.NextBytes(more);
                again.Write(200L * 1024 * 1024, more, 4096); Buffer.BlockCopy(more, 0, plain, 200 * 1024 * 1024, 4096);
                byte[] back2 = new byte[1024 * 1024]; bool vok2 = true;
                for (long at = 0; at < vsize && vok2; at += back2.Length)
                {
                    vok2 = again.Read(at, back2, back2.Length);
                    for (int q = 0; vok2 && q < back2.Length; q++) { if (back2[q] != plain[at + q]) { vok2 = false; } }
                }
                Check("vhd: reopened, added to, and still the same", vok2);
            }
            System.IO.File.WriteAllBytes(vhdPath + ".raw", plain);
            bool wrong = false; try { new VhdFile(vhdPath, vsize + 512).Dispose(); } catch (System.IO.InvalidDataException) { wrong = true; }
            Check("vhd: a picture of another size of disk is refused", wrong);
        }

        Check("repair: the disk Windows runs from is refused", !Plan.Repair(win, "Fix boot").Allowed);
        Check("repair: a plugged-in disk is allowed with a warning", Plan.Repair(full, "Fix boot").Allowed && Plan.Repair(full, "Fix boot").Warnings.Count == 1);
        DiskInfo lockedData = Disk(2, 500, 120, false); lockedData.Parts[0].BitLocker = "locked";
        Check("repair: a BitLocker-locked disk is refused", !Plan.Repair(lockedData, "Fix boot").Allowed);

        DiskInfo old = Disk(1, 500, 120, false); old.Style = "MBR";
        Check("convert: an MBR disk is allowed with warnings", Plan.Convert(old).Allowed && Plan.Convert(old).Warnings.Count == 2);
        Check("convert: a GPT disk is refused as already GPT", !Plan.Convert(full).Allowed);
        DiskInfo logical = Disk(1, 500, 120, false); logical.Style = "MBR"; PartInfo ext = new PartInfo(); ext.Type = "Extended"; logical.Parts.Add(ext);
        Check("convert: a disk with logical drives is refused", !Plan.Convert(logical).Allowed);
        DiskInfo crowded = Disk(1, 500, 120, false); crowded.Style = "MBR"; for (int k = 0; k < 3; k++) { PartInfo extra = new PartInfo(); extra.Type = "Data"; crowded.Parts.Add(extra); }
        Check("convert: four partitions is refused", !Plan.Convert(crowded).Allowed);

        string inf = "; test driver\r\n[Version]\r\nSignature=\"$WINDOWS NT$\"\r\nClass=SCSIAdapter\r\nProvider=%Maker%\r\nDriverVer=05/01/2026,19.5.1.1040\r\n\r\n[Manufacturer]\r\n%Maker%=Models,NTamd64\r\n\r\n[Models.NTamd64]\r\n%Vmd.Desc% = Vmd_Inst, PCI\\VEN_8086&DEV_9A0B ; Tiger Lake\r\n%Raid.Desc% = Raid_Inst, PCI\\VEN_8086&DEV_2822&CC_0104, PCI\\VEN_8086&DEV_282A\r\n\r\n[Vmd_Inst]\r\nCopyFiles=a,b\r\nAddReg=x,y\r\n\r\n[Strings]\r\nMaker=\"Intel Corporation\"\r\nVmd.Desc=\"Intel VMD Controller\"\r\n";
        DriverInfo parsed = Drivers.Parse(inf, "iaStorVD.inf");
        Check("driver file: maker, class and version read", parsed.Provider == "Intel Corporation" && parsed.Class == "SCSIAdapter" && parsed.Version.StartsWith("05/01/2026") && parsed.File == "iaStorVD.inf");
        Check("driver file: its three hardware IDs read and nothing else", parsed.Ids.Count == 3 && parsed.Ids.Contains(@"PCI\VEN_8086&DEV_9A0B") && parsed.Ids.Contains(@"PCI\VEN_8086&DEV_282A"));
        System.Collections.Generic.List<ControllerInfo> pcs = new System.Collections.Generic.List<ControllerInfo>();
        ControllerInfo vmd = new ControllerInfo(); vmd.Name = "RAID Controller"; vmd.HardwareIds.Add(@"PCI\VEN_8086&DEV_9A0B&SUBSYS_0A6B1028&REV_01"); vmd.HardwareIds.Add(@"PCI\VEN_8086&DEV_9A0B"); vmd.CompatibleIds.Add(@"PCI\CC_0104"); pcs.Add(vmd);
        Drivers.Match(parsed, pcs);
        Check("driver file: matched to the controller by its own hardware ID", parsed.IsMatch && parsed.Matches == "RAID Controller" && !parsed.GeneralMatch && parsed.MatchedId == @"PCI\VEN_8086&DEV_9A0B");
        DriverInfo other = Drivers.Parse(inf.Replace("9A0B", "1111"), "x.inf"); Drivers.Match(other, pcs);
        Check("driver file: one for another controller does not match", !other.IsMatch);

        Check("image: with no compression it needs room for all the files in use", !Plan.Image(win, 170 * gb, false, "none").Allowed && Plan.Image(win, 170 * gb, false, "fast").Allowed && Plan.Image(win, 200 * gb, false, "none").Allowed);

        return failed;
    }
}
