using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace DiskTools
{
    /// <summary>
    /// Disk Tools: one program with two faces. With no arguments it opens the window; with a command
    /// (list, check-clone) it prints JSON for a script or a remote page to read.
    /// </summary>
    public static class Program
    {
        public const string Version = "0.1";

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length == 0)
            {
                if (!IsAdministrator()) { return RelaunchAsAdministrator(); }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                if (Brand.Notice) { MessageBox.Show(Brand.NoticeText, "Disk Tools " + Version + ": please read", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                Application.Run(new MainForm());
                return 0;
            }
            try { return Command(args); }
            catch (Exception e)
            {
                Console.Error.WriteLine(e.Message);
                return 2;
            }
        }

        static int Command(string[] args)
        {
            string command = args[0].ToLowerInvariant();
            switch (command)
            {
                case "version":
                    Console.WriteLine(Version);
                    return 0;
                case "list":
                    Console.WriteLine(Json(Disks.List()));
                    return 0;
                case "look":
                {
                    // Everything a remote page needs to draw its dialog, in one answer.
                    List<DiskInfo> seen = Disks.List();
                    Dictionary<string, object> healths = new Dictionary<string, object>();
                    foreach (DiskInfo d in seen)
                    {
                        try { healths[d.Number.ToString()] = Health.Check(d, true); } catch (Exception) { }
                    }
                    Dictionary<string, object> look = new Dictionary<string, object>();
                    look["Version"] = Version;
                    look["Computer"] = Environment.MachineName;
                    look["Disks"] = seen;
                    look["Health"] = healths;
                    look["RestartPending"] = Vss.RestartPending();
                    Console.WriteLine(Json(look));
                    return 0;
                }
                case "health":
                {
                    if (args.Length < 2) { throw new ArgumentException("health needs the disk number."); }
                    HealthFacts facts = Health.Gather(Find(Disks.List(), args[1]), true);
                    Dictionary<string, object> answer = new Dictionary<string, object>();
                    answer["Verdict"] = Plan.Health(facts);
                    answer["Facts"] = facts;
                    Console.WriteLine(Json(answer));
                    return 0;
                }
                case "ntfs-scan":
                {
                    // A read-only test of our NTFS reader against a live volume: ntfs-scan <disk> <partition number>
                    if (args.Length < 3) { throw new ArgumentException("ntfs-scan needs the disk number and the partition number."); }
                    Dictionary<string, object> found = new Dictionary<string, object>();
                    Stopwatch clock = Stopwatch.StartNew();
                    using (Raw volume = Raw.OpenRead(Raw.PartitionPath(int.Parse(args[1]), int.Parse(args[2]))))
                    {
                        ReadAt read = delegate(long offset, byte[] buffer, int count)
                        {
                            try { volume.Read(offset, buffer, count); return true; } catch (Exception) { return false; }
                        };
                        NtfsScan scan = NtfsScan.Open(read);
                        if (scan == null) { throw new InvalidOperationException("That partition is not NTFS."); }
                        if (!scan.FindTable(read)) { throw new InvalidOperationException("The file table's first record could not be read."); }
                        scan.ReadTable(read, null);
                        long[] clusters = new long[5];
                        List<string>[] samples = new List<string>[5];
                        for (int g = 0; g < 5; g++) { samples[g] = new List<string>(); }
                        long biggest = 0; int biggestRecord = -1;
                        Dictionary<int, long> size = new Dictionary<int, long>();
                        foreach (NtfsRun run in scan.Runs)
                        {
                            int g = scan.GroupOf(run.Record);
                            clusters[g] += run.Clusters;
                            if (samples[g].Count < 6 && run.Record % 97 == 0) { string path = scan.PathOf(run.Record); if (!samples[g].Contains(path)) { samples[g].Add(path); } }
                            long sum; size.TryGetValue(run.Record, out sum); sum += run.Clusters; size[run.Record] = sum;
                            if (sum > biggest) { biggest = sum; biggestRecord = run.Record; }
                        }
                        List<Extent> used = scan.UsedClusters(read);
                        List<Extent> owned = new List<Extent>();
                        foreach (NtfsRun run in scan.Runs) { owned.Add(new Extent(run.Lcn, run.Clusters)); }
                        owned = Extents.Tidy(owned);
                        found["Seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1);
                        found["BytesPerCluster"] = scan.BytesPerCluster;
                        found["RecordSize"] = scan.RecordSize;
                        found["Records"] = scan.Records;
                        found["RecordsRead"] = scan.RecordsRead;
                        found["RecordsUnreadable"] = scan.RecordsUnreadable;
                        found["TableRuns"] = scan.MftRuns.Count;
                        found["Runs"] = scan.Runs.Count;
                        found["UsedByMap"] = used == null ? -1 : Extents.Total(used) * scan.BytesPerCluster;
                        found["OwnedByFiles"] = Extents.Total(owned) * scan.BytesPerCluster;
                        found["OwnedButMarkedFree"] = used == null ? -1 : Extents.Total(Extents.Subtract(owned, used)) * scan.BytesPerCluster;
                        found["UsedButNotOwned"] = used == null ? -1 : Extents.Total(Extents.Subtract(used, owned)) * scan.BytesPerCluster;
                        string[] names = { "file system and folders", "people's files", "program settings (AppData)", "Windows and programs", "page and hibernation files" };
                        for (int g = 0; g < 5; g++) { found["Group " + g + " " + names[g]] = Text.Bytes(clusters[g] * scan.BytesPerCluster) + " e.g. " + string.Join(" | ", samples[g].ToArray()); }
                        found["Biggest"] = biggestRecord < 0 ? "" : scan.PathOf(biggestRecord) + " " + Text.Bytes(biggest * scan.BytesPerCluster);
                    }
                    Console.WriteLine(Json(found));
                    return 0;
                }
                case "check-clone":
                    if (args.Length < 3) { throw new ArgumentException("check-clone needs the source and target disk numbers."); }
                    List<DiskInfo> disks = Disks.List();
                    DiskInfo source = Find(disks, args[1]);
                    DiskInfo target = Find(disks, args[2]);
                    Verdict verdict = Clone.Check(source, target);
                    Console.WriteLine(Json(verdict));
                    return verdict.Allowed ? 0 : 1;
                case "clone":
                    if (args.Length < 5 || args[3] != "--confirm") { throw new ArgumentException("clone needs: <source> <target> --confirm <last 4 of the target's serial> [--status <file>]"); }
                    if (!IsAdministrator()) { throw new InvalidOperationException("clone needs administrator rights."); }
                    Status status = new Status();
                    Clone clone = new Clone(status);
                    for (int i = 5; i + 1 < args.Length; i += 2)
                    {
                        if (args[i] == "--status") { status.SaveTo(args[i + 1]); }
                        else if (args[i] == "--engine") { clone.Engine = args[i + 1]; }
                        else if (args[i] == "--layout") { clone.Layout = args[i + 1]; }
                        else { throw new ArgumentException("Unknown option " + args[i]); }
                    }
                    bool ok = clone.Start(int.Parse(args[1]), int.Parse(args[2]), args[4]);
                    Console.WriteLine(Json(status));
                    return ok ? 0 : 1;
                case "check-image":
                    if (args.Length < 3) { throw new ArgumentException("check-image needs the disk number and the folder."); }
                    List<DiskInfo> all = Disks.List();
                    Verdict imageVerdict = Clone.CheckImage(Find(all, args[1]), args[2], all);
                    Console.WriteLine(Json(imageVerdict));
                    return imageVerdict.Allowed ? 0 : 1;
                case "image":
                {
                    if (args.Length < 3) { throw new ArgumentException("image needs: <disk> <folder> [--status <file>]"); }
                    if (!IsAdministrator()) { throw new InvalidOperationException("image needs administrator rights."); }
                    Status s = new Status();
                    Clone saver = new Clone(s);
                    for (int i = 3; i + 1 < args.Length; i += 2)
                    {
                        if (args[i] == "--status") { s.SaveTo(args[i + 1]); }
                        else if (args[i] == "--compress") { saver.Compression = args[i + 1]; }
                        else { throw new ArgumentException("Unknown option " + args[i]); }
                    }
                    bool saved = saver.StartSave(int.Parse(args[1]), args[2]);
                    Console.WriteLine(Json(s));
                    return saved ? 0 : 1;
                }
                case "check-rescue":
                {
                    if (args.Length < 3) { throw new ArgumentException("check-rescue needs the disk number and the folder."); }
                    List<DiskInfo> listed = Disks.List();
                    Verdict rescueVerdict = Clone.CheckRescue(Find(listed, args[1]), args[2], listed);
                    Console.WriteLine(Json(rescueVerdict));
                    return rescueVerdict.Allowed ? 0 : 1;
                }
                case "rescue":
                {
                    if (args.Length < 3) { throw new ArgumentException("rescue needs: <disk> <folder> [--status <file>]"); }
                    if (!IsAdministrator()) { throw new InvalidOperationException("rescue needs administrator rights."); }
                    Status s = new Status();
                    if (args.Length >= 5 && args[3] == "--status") { s.SaveTo(args[4]); }
                    TestFaults();
                    bool rescued = new Clone(s).StartRescue(int.Parse(args[1]), args[2]);
                    Console.WriteLine(Json(s));
                    return rescued ? 0 : 1;
                }
                case "rescue-compare":
                {
                    // Test only, for a HEALTHY disk: does the rescued picture hold the same bytes as the disk wherever the
                    // map says "copied"? rescue-compare <disk> <rescue folder> [how many places]
                    if (args.Length < 3) { throw new ArgumentException("rescue-compare needs the disk number and the rescue folder."); }
                    DiskInfo original = Find(Disks.List(), args[1]);
                    int places = args.Length > 3 ? int.Parse(args[3]) : 400;
                    long length = original.Size - original.Size % original.LogicalSector;
                    RescueMap map = RescueMap.Load(System.IO.Path.Combine(args[2], Clone.RescueMapFile), length);
                    List<KeyValuePair<long, long>> good = map.All(RescueMap.Good);
                    long compared = 0; int different = 0, checkedPlaces = 0; string firstDifference = "";
                    Random random = new Random(12345);
                    byte[] a = new byte[1024 * 1024], b = new byte[1024 * 1024];
                    using (Raw disk = Raw.OpenRead(@"\\.\PhysicalDrive" + original.Number))
                    using (RescueTarget picture = new RescueTarget(System.IO.Path.Combine(args[2], RescueTarget.FileNameFor(length)), length))
                    {
                        for (int i = 0; i < places && good.Count > 0; i++)
                        {
                            KeyValuePair<long, long> stretch = good[random.Next(good.Count)];
                            int count = (int)Math.Min(a.Length, stretch.Value);
                            long room = stretch.Value - count;
                            long at = stretch.Key + (room > 0 ? (long)(random.NextDouble() * room) / 512 * 512 : 0);
                            disk.Read(at, a, count);
                            bool same = picture.Read(at, b, count);
                            for (int k = 0; same && k < count; k++) { if (a[k] != b[k]) { same = false; } }
                            if (!same) { different++; if (firstDifference == "") { firstDifference = "at byte " + at + " for " + count; } }
                            compared += count; checkedPlaces++;
                        }
                    }
                    Dictionary<string, object> result = new Dictionary<string, object>();
                    result["GoodStretches"] = good.Count;
                    result["GoodBytes"] = map.Total(RescueMap.Good);
                    result["BadBytes"] = map.Total(RescueMap.Bad);
                    result["UntrimmedBytes"] = map.Total(RescueMap.Untrimmed);
                    result["UnscrapedBytes"] = map.Total(RescueMap.Unscraped);
                    result["Bad"] = map.All(RescueMap.Bad);
                    result["PlacesCompared"] = checkedPlaces;
                    result["BytesCompared"] = compared;
                    result["PlacesDifferent"] = different;
                    result["FirstDifference"] = firstDifference;
                    Console.WriteLine(Json(result));
                    return different == 0 ? 0 : 1;
                }
                case "check-convert":
                {
                    if (args.Length < 2) { throw new ArgumentException("check-convert needs the disk number."); }
                    Verdict convertVerdict = Clone.CheckConvert(Find(Disks.List(), args[1]));
                    Console.WriteLine(Json(convertVerdict));
                    return convertVerdict.Allowed ? 0 : 1;
                }
                case "convert-gpt":
                {
                    if (args.Length < 2) { throw new ArgumentException("convert-gpt needs the disk number."); }
                    if (!IsAdministrator()) { throw new InvalidOperationException("convert-gpt needs administrator rights."); }
                    Status s = new Status();
                    if (args.Length >= 4 && args[2] == "--status") { s.SaveTo(args[3]); }
                    bool converted = new Clone(s).StartConvert(int.Parse(args[1]));
                    Console.WriteLine(Json(s));
                    return converted ? 0 : 1;
                }
                case "controllers":
                case "match-drivers":
                {
                    // controllers: this PC's disk controllers and their hardware IDs.
                    // match-drivers <folder> [--this-pc]: every driver file in the folder and the controller it is for.
                    List<ControllerInfo> found; List<DriverInfo> files;
                    string where = args.Length > 1 ? args[1] : "";
                    bool here = Array.IndexOf(args, "--this-pc") >= 0;
                    Verdict dv = Clone.CheckDrivers(where, here, null, out found, out files);
                    Dictionary<string, object> answer = new Dictionary<string, object>();
                    answer["Controllers"] = found;
                    answer["Drivers"] = files;
                    answer["Verdict"] = dv;
                    Console.WriteLine(Json(answer));
                    return dv.Allowed ? 0 : 1;
                }
                case "check-repair":
                {
                    if (args.Length < 2) { throw new ArgumentException("check-repair needs the disk number."); }
                    Verdict repairVerdict = Clone.CheckRepair(Find(Disks.List(), args[1]), "This repair");
                    Console.WriteLine(Json(repairVerdict));
                    return repairVerdict.Allowed ? 0 : 1;
                }
                case "fixboot":
                case "newpc":
                {
                    // fixboot <disk> [--status f]      newpc <disk> [--drivers <folder>] [--this-pc] [--status f]
                    if (args.Length < 2) { throw new ArgumentException(args[0] + " needs the disk number."); }
                    if (!IsAdministrator()) { throw new InvalidOperationException(args[0] + " needs administrator rights."); }
                    Status s = new Status();
                    string drivers = ""; bool thisPc = false; List<string> infs = null;
                    for (int i = 2; i < args.Length; i++)
                    {
                        if (args[i] == "--status" && i + 1 < args.Length) { s.SaveTo(args[++i]); }
                        else if (args[i] == "--drivers" && i + 1 < args.Length) { drivers = args[++i]; }
                        else if (args[i] == "--this-pc") { thisPc = true; }
                        else if (args[i] == "--inf" && i + 1 < args.Length) { if (infs == null) { infs = new List<string>(); } infs.Add(args[++i]); }
                        else { throw new ArgumentException("Unknown option " + args[i]); }
                    }
                    bool repaired = args[0].ToLowerInvariant() == "fixboot" ? new Clone(s).StartFixBoot(int.Parse(args[1])) : new Clone(s).StartNewPc(int.Parse(args[1]), drivers, thisPc, infs);
                    Console.WriteLine(Json(s));
                    return repaired ? 0 : 1;
                }
                case "check-restore":
                    if (args.Length < 3) { throw new ArgumentException("check-restore needs the image folder and the disk number."); }
                    List<DiskInfo> every = Disks.List();
                    Verdict restoreVerdict = Clone.CheckRestore(args[1], Find(every, args[2]), every);
                    Console.WriteLine(Json(restoreVerdict));
                    return restoreVerdict.Allowed ? 0 : 1;
                case "restore":
                {
                    if (args.Length < 5 || args[3] != "--confirm") { throw new ArgumentException("restore needs: <image folder> <disk> --confirm <last 4 of the disk's serial> [--status <file>]"); }
                    if (!IsAdministrator()) { throw new InvalidOperationException("restore needs administrator rights."); }
                    Status s = new Status();
                    Clone restorer = new Clone(s);
                    for (int i = 5; i + 1 < args.Length; i += 2)
                    {
                        if (args[i] == "--status") { s.SaveTo(args[i + 1]); }
                        else if (args[i] == "--layout") { restorer.Layout = args[i + 1]; }
                        else { throw new ArgumentException("Unknown option " + args[i]); }
                    }
                    bool restored = restorer.StartRestore(args[1], int.Parse(args[2]), args[4]);
                    Console.WriteLine(Json(s));
                    return restored ? 0 : 1;
                }
                case "bitlocker":
                    Console.WriteLine(Json(BitLocker.List()));
                    return 0;
                case "bitlocker-keys":
                case "bitlocker-unlock":
                case "bitlocker-suspend":
                case "bitlocker-resume":
                case "bitlocker-off":
                case "bitlocker-on":
                case "bitlocker-lock":
                {
                    if (args.Length < 2) { throw new ArgumentException(command + " needs the drive letter, like E:"); }
                    if (!IsAdministrator()) { throw new InvalidOperationException(command + " needs administrator rights."); }
                    BitLockerResult done;
                    if (command == "bitlocker-unlock")
                    {
                        // The key never goes on the command line: it is read from a file that is deleted at once, or from standard input.
                        string secret;
                        if (args.Length >= 4 && args[2] == "--secret-file") { secret = System.IO.File.ReadAllText(args[3]).Trim(); try { System.IO.File.Delete(args[3]); } catch (Exception) { } }
                        else { secret = (Console.In.ReadLine() ?? "").Trim(); }
                        done = BitLocker.Unlock(args[1], secret);
                    }
                    else if (command == "bitlocker-keys") { done = BitLocker.Keys(args[1]); }
                    else if (command == "bitlocker-suspend") { done = BitLocker.Suspend(args[1]); }
                    else if (command == "bitlocker-resume") { done = BitLocker.Resume(args[1]); }
                    else if (command == "bitlocker-off") { done = BitLocker.TurnOff(args[1]); }
                    else if (command == "bitlocker-on") { done = BitLocker.TurnOn(args[1]); }
                    else { done = BitLocker.Lock(args[1]); }
                    Console.WriteLine(Json(done));
                    return done.Ok ? 0 : 1;
                }
                default:
                    Console.Error.WriteLine("Disk Tools " + Version + ". Commands: version, list, health <disk>, check-clone <source> <target>, clone <source> <target> --confirm <serial end> [--status <file>], check-image <disk> <folder>, image <disk> <folder> [--compress none|fast|max] [--status <file>], check-restore <folder> <disk>, restore <folder> <disk> --confirm <serial end> [--status <file>], check-rescue <disk> <folder>, rescue <disk> <folder> [--status <file>], check-repair <disk>, fixboot <disk> [--status <file>], newpc <disk> [--drivers <folder>] [--this-pc] [--status <file>], check-convert <disk>, convert-gpt <disk> [--status <file>]. clone and restore also take --layout auto|uefi|bios. bitlocker (list), bitlocker-keys|unlock|suspend|resume|off|on|lock <letter> (unlock reads the key from --secret-file <file> or standard input). No command opens the window.");
                    return 2;
            }
        }

        /// <summary>
        /// For testing the rescue copier on a healthy disk: DISKTOOLS_TEST_BAD="start-end,start-end" (byte positions
        /// on the disk) makes every read touching those stretches fail as a bad patch would.
        /// </summary>
        static void TestFaults()
        {
            string spec = Environment.GetEnvironmentVariable("DISKTOOLS_TEST_BAD");
            if (string.IsNullOrEmpty(spec)) { return; }
            List<long[]> bad = new List<long[]>();
            foreach (string piece in spec.Split(','))
            {
                string[] ends = piece.Split('-');
                if (ends.Length == 2) { bad.Add(new long[] { long.Parse(ends[0]), long.Parse(ends[1]) }); }
            }
            RescueReader.Fault = delegate(long offset, int count)
            {
                foreach (long[] b in bad) { if (offset < b[1] && offset + count > b[0]) { return ReadResult.Failed; } }
                return null;
            };
        }

        static DiskInfo Find(List<DiskInfo> disks, string number)
        {
            int n;
            if (!int.TryParse(number, out n)) { throw new ArgumentException("\"" + number + "\" is not a disk number."); }
            DiskInfo disk = disks.Find(delegate(DiskInfo d) { return d.Number == n; });
            if (disk == null) { throw new ArgumentException("There is no disk " + n + "."); }
            return disk;
        }

        static string Json(object value)
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = int.MaxValue;
            return Status.Ascii(serializer.Serialize(value));
        }

        public static bool IsAdministrator()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        /// <summary>Start again through Windows' own "allow this app" prompt. Returns 1 when the person says No.</summary>
        static int RelaunchAsAdministrator()
        {
            try
            {
                ProcessStartInfo start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location);
                start.UseShellExecute = true;
                start.Verb = "runas";
                Process.Start(start);
                return 0;
            }
            catch (Exception)
            {
                MessageBox.Show("Disk Tools needs administrator rights on this PC to read and write disks. It was not allowed, so it has closed.", "Disk Tools", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 1;
            }
        }
    }
}
