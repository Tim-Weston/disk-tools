namespace DiskTools
{
    /// <summary>Whose copy this is. The public source leaves Owner empty and shows the "new, lightly tested" notice at start.</summary>
    public static class Brand
    {
        public static readonly string Owner = "";
        public static readonly bool Notice = true;
        public const string NoticeText =
            "Disk Tools is new and has not been heavily tested.\n\n"
            + "It can wipe a whole disk. Most of its testing so far was on virtual machines, with very little on real PCs. "
            + "Before you use it on a disk that matters, have a backup you have checked, unplug any disk that is not part of the job, "
            + "and read what each screen says it will do.\n\n"
            + "It comes with no warranty of any kind: you use it at your own risk.";
    }
}
