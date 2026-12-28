using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DiskTools
{
    /// <summary>Colours and small drawing helpers shared by the window's own controls.</summary>
    static class Theme
    {
        /// <summary>
        /// How much bigger than designed everything is drawn: 1 on an ordinary screen, more on a high-resolution one
        /// (worked out once from the screen's dots per inch; DISKTOOLS_ZOOM overrides it). Layout code is written in
        /// design pixels and each window or screenful is scaled once with Up(); code that runs later, on real pixels,
        /// uses S() for its constants and D() to turn a real measure back into design pixels.
        /// </summary>
        public static readonly float Zoom = FindZoom();

        static float FindZoom()
        {
            float z = 1f;
            try
            {
                string forced = Environment.GetEnvironmentVariable("DISKTOOLS_ZOOM");
                if (!string.IsNullOrEmpty(forced)) { z = float.Parse(forced, System.Globalization.CultureInfo.InvariantCulture); }
                else { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) { z = g.DpiX / 96f; } }
                z = (float)Math.Round(z * 4) / 4f;                                  // quarter steps
                Rectangle screen = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
                float most = Math.Min(screen.Width / 800f, screen.Height / 600f);   // never so big that the smallest layout no longer fits
                most = (float)Math.Floor(most * 4) / 4f;
                if (z > most) { z = most; }
            }
            catch (Exception) { z = 1f; }
            return z < 1f || float.IsNaN(z) ? 1f : Math.Min(z, 3f);
        }

        /// <summary>Design pixels to real pixels.</summary>
        public static int S(int design) { return Zoom == 1f ? design : (int)Math.Round(design * Zoom); }

        /// <summary>Real pixels to design pixels (rounded down, so what is laid out never overflows).</summary>
        public static int D(int real) { return Zoom == 1f ? real : (int)Math.Floor(real / Zoom); }

        /// <summary>Scale a control laid out in design pixels, and everything in it, to this screen. Once only per control.</summary>
        public static void Up(System.Windows.Forms.Control c) { if (Zoom != 1f) { c.Scale(new SizeF(Zoom, Zoom)); } }

        /// <summary>The height in design pixels of a label's text wrapped at a design width.</summary>
        public static int TextHeight(System.Windows.Forms.Control label, int designWidth)
        {
            int real = label.GetPreferredSize(new Size(S(designWidth), 0)).Height;
            return Zoom == 1f ? real : (int)Math.Ceiling(real / Zoom);
        }

        static readonly Dictionary<string, string> faces = new Dictionary<string, string>();

        /// <summary>
        /// Every font in the window. Sizes are given in points as designed at 96 dpi but made in PIXELS, so the text is
        /// the size the fixed layout was drawn for on any screen (on the boot disk a high-dpi laptop made point fonts
        /// half as big again and the lines ran into each other, 26/12/2026). A face Windows PE lacks falls back to one it has.
        /// </summary>
        public static Font F(string face, float points, FontStyle style)
        {
            string use;
            lock (faces)
            {
                if (!faces.TryGetValue(face, out use))
                {
                    use = face;
                    // Windows PE carries Segoe UI's italic and bold files but not the plain one, and then draws everything slanted.
                    bool plainMissing = face == "Segoe UI" && !System.IO.File.Exists(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Fonts\segoeui.ttf"));
                    foreach (string candidate in new string[] { plainMissing ? "Tahoma" : face, face.Replace(" Semibold", ""), face == "Consolas" ? "Lucida Console" : "Tahoma", "Microsoft Sans Serif" })
                    {
                        try { using (FontFamily family = new FontFamily(candidate)) { if (family.Name == candidate && family.IsStyleAvailable(FontStyle.Regular)) { use = candidate; break; } } }
                        catch (ArgumentException) { }
                    }
                    faces[face] = use;
                }
            }
            if (use != face && face.EndsWith(" Semibold")) { style |= FontStyle.Bold; }
            return new Font(use, (float)Math.Round(points * 96f / 72f * Zoom), style, GraphicsUnit.Pixel);
        }

        public static readonly Color Ink = Color.FromArgb(27, 36, 48);
        public static readonly Color Muted = Color.FromArgb(91, 100, 114);
        public static readonly Color Line = Color.FromArgb(208, 214, 222);
        public static readonly Color Page = Color.FromArgb(243, 245, 248);
        public static readonly Color Side = Color.FromArgb(232, 236, 242);
        public static readonly Color Navy = Color.FromArgb(24, 34, 52);
        public static readonly Color Blue = Color.FromArgb(29, 111, 216);
        public static readonly Color BlueTint = Color.FromArgb(236, 244, 255);
        public static readonly Color Wipe = Color.FromArgb(194, 65, 12);
        public static readonly Color WipeTint = Color.FromArgb(255, 243, 236);
        public static readonly Color Good = Color.FromArgb(22, 128, 70);
        public static readonly Color Amber = Color.FromArgb(170, 90, 0);
        public static readonly Color Bad = Color.FromArgb(180, 35, 24);

        public static GraphicsPath Round(Rectangle r, int radius)
        {
            int d = radius * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static Color Mix(Color a, Color b, double share)
        {
            return Color.FromArgb((int)(a.R * (1 - share) + b.R * share), (int)(a.G * (1 - share) + b.G * share), (int)(a.B * (1 - share) + b.B * share));
        }
    }

    /// <summary>
    /// One disk drawn as a card: name, size, serial, health, and a bar showing its partitions to scale with the
    /// space in use. Click to pick it. A disk that cannot be picked is greyed with the reason underneath.
    /// </summary>
    class DiskCard : Control
    {
        public readonly DiskInfo Disk;
        public readonly bool AsTarget;
        public readonly bool Compact;
        public bool Picked;
        public string Blocked = "";
        public HealthVerdict Health;
        public event EventHandler Chosen;
        bool hover;
        static readonly ToolTip tips = new ToolTip();
        static readonly Font bold = Theme.F("Segoe UI Semibold", 10f, FontStyle.Regular);
        static readonly Font small = Theme.F("Segoe UI", 8.25f, FontStyle.Regular);
        static readonly Font tiny = Theme.F("Segoe UI", 7.5f, FontStyle.Regular);
        static readonly Font pill = Theme.F("Segoe UI Semibold", 7.5f, FontStyle.Regular);

        public DiskCard(DiskInfo disk, bool asTarget, bool compact)
        {
            Disk = disk;
            AsTarget = asTarget;
            Compact = compact;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Height = compact ? 92 : 112;
            tips.SetToolTip(this, About());
        }

        string About()
        {
            List<string> lines = new List<string>();
            lines.Add(Disk.Title());
            lines.Add("Serial " + (Disk.Serial == "" ? "not reported" : Disk.Serial) + " · " + (Disk.Style == "" ? "no partition table" : Disk.Style));
            foreach (PartInfo p in Disk.Parts) { lines.Add("  " + p.Describe()); }
            if (Disk.Parts.Count == 0) { lines.Add("  empty"); }
            return string.Join("\n", lines.ToArray());
        }

        public void Sync(bool picked, string blocked, HealthVerdict health)
        {
            if (picked == Picked && blocked == Blocked && health == Health) { return; }
            Picked = picked; Blocked = blocked; Health = health;
            Cursor = blocked == "" ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (Blocked == "" && Chosen != null) { Chosen(this, EventArgs.Empty); }
        }

        class Seg { public string Name; public long Size; public long Used = -1; public Color Colour; public bool Empty; public int Width; }

        List<Seg> Segments()
        {
            List<Seg> list = new List<Seg>();
            List<PartInfo> parts = new List<PartInfo>(Disk.Parts);
            parts.Sort(delegate(PartInfo a, PartInfo b) { return a.Offset.CompareTo(b.Offset); });
            long gapWorthShowing = Math.Max(64L * 1024 * 1024, Disk.Size / 200);
            long at = 0;
            foreach (PartInfo p in parts)
            {
                if (p.Offset - at > gapWorthShowing) { list.Add(Gap(p.Offset - at)); }
                Seg s = new Seg();
                s.Size = p.Size;
                s.Used = p.Used;
                string type = p.Type ?? "";
                if (type.IndexOf("EFI", StringComparison.OrdinalIgnoreCase) >= 0 || (p.IsActive && p.Size <= 1024L * 1024 * 1024)) { s.Colour = Color.FromArgb(124, 92, 178); s.Name = p.IsActive ? "Start-up" : "EFI"; }
                else if (type == "Reserved") { s.Colour = Color.FromArgb(140, 148, 160); s.Name = "MSR"; }
                else if (type == "Recovery" || p.MbrType == 0x27) { s.Colour = Color.FromArgb(32, 148, 140); s.Name = "Recovery"; }
                else if (p.IsBoot) { s.Colour = Theme.Blue; s.Name = "Windows"; }
                else if (p.Letter != "" || p.FileSystem != "") { s.Colour = Color.FromArgb(52, 142, 84); s.Name = p.Label != "" ? p.Label : "Data"; }
                else { s.Colour = Color.FromArgb(160, 120, 50); s.Name = type == "" ? "Other" : type; }
                if (p.Letter != "") { s.Name = p.Letter + ": " + (s.Name == "Data" ? "" : s.Name); }
                s.Name = s.Name.Trim() + "  " + DiskTools.Text.Bytes(p.Size);
                list.Add(s);
                at = Math.Max(at, p.Offset + p.Size);
            }
            if (Disk.Size - at > gapWorthShowing || list.Count == 0) { list.Add(Gap(Math.Max(1, Disk.Size - at))); }
            return list;
        }

        Seg Gap(long size)
        {
            Seg s = new Seg();
            s.Size = size;
            s.Empty = true;
            s.Colour = Color.FromArgb(205, 210, 218);
            s.Name = (Disk.Parts.Count == 0 ? "Empty  " : "Not used  ") + DiskTools.Text.Bytes(size);
            return s;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent == null ? Theme.Page : Parent.BackColor);
            bool blocked = Blocked != "";
            Color accent = AsTarget ? Theme.Wipe : Theme.Blue;
            Color back = blocked ? Color.FromArgb(248, 249, 251) : Picked ? (AsTarget ? Theme.WipeTint : Theme.BlueTint) : Color.White;
            Rectangle box = new Rectangle(1, 1, Width - 3, Height - 3);
            using (GraphicsPath path = Theme.Round(box, Theme.S(7)))
            {
                using (SolidBrush b = new SolidBrush(back)) { g.FillPath(b, path); }
                using (Pen pen = new Pen(Picked ? accent : hover && !blocked ? Theme.Muted : Theme.Line, Picked ? 2f : 1f)) { g.DrawPath(pen, path); }
            }
            Color ink = blocked ? Color.FromArgb(138, 146, 158) : Theme.Ink;
            Color muted = blocked ? Color.FromArgb(160, 167, 178) : Theme.Muted;
            int pad = Theme.S(12), right = Width - pad;

            // The pick mark, like a radio button.
            Rectangle dot = new Rectangle(pad, Theme.S(12), Theme.S(14), Theme.S(14));
            using (Pen pen = new Pen(Picked ? accent : blocked ? Theme.Line : Theme.Muted, 1.5f * Theme.Zoom)) { g.DrawEllipse(pen, dot); }
            if (Picked) { using (SolidBrush b = new SolidBrush(accent)) { g.FillEllipse(b, new Rectangle(dot.X + Theme.S(4), dot.Y + Theme.S(4), Theme.S(6), Theme.S(6))); } }

            // Name on the left, size on the right, a tag saying what it is picked as.
            string size = DiskTools.Text.Bytes(Disk.Size);
            Size sizeSize = TextRenderer.MeasureText(g, size, bold, Size.Empty, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, size, bold, new Point(right - sizeSize.Width, Theme.S(8)), ink, TextFormatFlags.NoPadding);
            int tagLeft = right - sizeSize.Width - Theme.S(8);
            if (Picked)
            {
                string tag = AsTarget ? "DESTINATION · WIPED" : "SOURCE";
                Size t = TextRenderer.MeasureText(g, tag, pill, Size.Empty, TextFormatFlags.NoPadding);
                Rectangle tr = new Rectangle(tagLeft - t.Width - Theme.S(12), Theme.S(9), t.Width + Theme.S(12), Theme.S(17));
                using (GraphicsPath p = Theme.Round(tr, Theme.S(8))) using (SolidBrush b = new SolidBrush(accent)) { g.FillPath(b, p); }
                TextRenderer.DrawText(g, tag, pill, new Point(tr.X + Theme.S(6), tr.Y + Theme.S(2)), Color.White, TextFormatFlags.NoPadding);
                tagLeft = tr.X - Theme.S(6);
            }
            string name = "Disk " + Disk.Number + "  " + (Disk.Model == "" ? "Unknown disk" : Disk.Model);
            TextRenderer.DrawText(g, name, bold, new Rectangle(Theme.S(34), Theme.S(8), Math.Max(40, tagLeft - Theme.S(34)), Theme.S(20)), ink, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

            // Second line: what it is, and the health verdict on the right.
            string word = Health == null ? "CHECKING" : Health.Level == "failing" ? "FAILING" : Health.Level == "caution" ? "CAUTION" : "GOOD";
            Color wordColour = Health == null ? Theme.Muted : Health.Level == "failing" ? Theme.Bad : Health.Level == "caution" ? Theme.Amber : Theme.Good;
            Size ws = TextRenderer.MeasureText(g, word, pill, Size.Empty, TextFormatFlags.NoPadding);
            Rectangle wr = new Rectangle(right - ws.Width - Theme.S(14), Theme.S(31), ws.Width + Theme.S(14), Theme.S(17));
            using (GraphicsPath p = Theme.Round(wr, Theme.S(8))) using (SolidBrush b = new SolidBrush(Theme.Mix(wordColour, Color.White, 0.86))) { g.FillPath(b, p); }
            TextRenderer.DrawText(g, word, pill, new Point(wr.X + Theme.S(7), wr.Y + Theme.S(2)), wordColour, TextFormatFlags.NoPadding);
            List<string> bits = new List<string>();
            if (Disk.IsWindowsDisk) { bits.Add("Running Windows"); }
            if (Disk.Bus != "") { bits.Add(Disk.Bus); }
            if (Disk.Media != "" && Disk.Media != "Unspecified") { bits.Add(Disk.Media); }
            bits.Add(Disk.Style == "" || Disk.Style == "RAW" ? "not set up" : Disk.Style);
            bits.Add("Serial " + (Disk.Serial == "" ? "not reported" : Disk.Serial));
            TextRenderer.DrawText(g, string.Join("  ·  ", bits.ToArray()), small, new Rectangle(Theme.S(34), Theme.S(32), Math.Max(40, wr.X - Theme.S(40)), Theme.S(16)), muted, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

            // The partitions, to scale (small ones are given a width that can still be seen), darker where in use.
            List<Seg> segs = Segments();
            int barLeft = pad, barWidth = Width - pad * 2, barTop = Theme.S(54), barHeight = Theme.S(Compact ? 12 : 14), least = Theme.S(Compact ? 16 : 26), gap = Theme.S(2);
            int room = barWidth - gap * (segs.Count - 1), total = 0;
            Seg biggest = segs[0];
            foreach (Seg s in segs)
            {
                s.Width = Math.Max(least, (int)(room * (double)s.Size / Math.Max(1, Disk.Size)));
                total += s.Width;
                if (s.Width > biggest.Width) { biggest = s; }
            }
            biggest.Width = Math.Max(least, biggest.Width - (total - room));
            int x = barLeft;
            g.SmoothingMode = SmoothingMode.None;
            foreach (Seg s in segs)
            {
                Rectangle r = new Rectangle(x, barTop, s.Width, barHeight);
                Color colour = blocked ? Theme.Mix(s.Colour, Color.White, 0.55) : s.Colour;
                if (s.Empty)
                {
                    using (HatchBrush b = new HatchBrush(HatchStyle.LightUpwardDiagonal, Theme.Mix(colour, Color.Gray, 0.3), Color.FromArgb(238, 241, 245))) { g.FillRectangle(b, r); }
                }
                else
                {
                    using (SolidBrush b = new SolidBrush(Theme.Mix(colour, Color.White, 0.68))) { g.FillRectangle(b, r); }
                    double share = s.Used < 0 ? 1.0 : Math.Min(1.0, (double)s.Used / Math.Max(1, s.Size));
                    int usedWidth = s.Used < 0 ? s.Width : Math.Max(2, (int)(s.Width * share));
                    using (SolidBrush b = new SolidBrush(colour)) { g.FillRectangle(b, new Rectangle(x, barTop, usedWidth, barHeight)); }
                }
                if (!Compact)
                {
                    Size ns = TextRenderer.MeasureText(g, s.Name, tiny, Size.Empty, TextFormatFlags.NoPadding);
                    if (ns.Width <= s.Width) { TextRenderer.DrawText(g, s.Name, tiny, new Point(x, barTop + barHeight + Theme.S(2)), muted, TextFormatFlags.NoPadding); }
                }
                x += s.Width + gap;
            }

            // Last line: why it cannot be picked, or what the health check found.
            string last = Blocked;
            Color lastColour = Theme.Bad;
            if (last == "" && Health != null)
            {
                if (Health.Level != "good") { last = string.Join(" ", Health.Reasons.ToArray()); lastColour = Health.Level == "failing" ? Theme.Bad : Theme.Amber; }
                else { last = string.Join("  ·  ", Health.Facts.ToArray()); lastColour = Theme.Muted; }
            }
            if (Compact && last == "") { last = Disk.Contents(); lastColour = Theme.Muted; }
            if (last != "") { TextRenderer.DrawText(g, last, small, new Rectangle(pad, Height - Theme.S(23), Width - pad * 2, Theme.S(16)), lastColour, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix); }
        }
    }

    /// <summary>A job in the left-hand list.</summary>
    class NavButton : Control
    {
        public bool Selected;
        bool hover;
        static readonly Font plain = Theme.F("Segoe UI", 9.25f, FontStyle.Regular);
        static readonly Font strong = Theme.F("Segoe UI Semibold", 9.25f, FontStyle.Regular);

        public NavButton(string text)
        {
            Text = text;
            Height = 32;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Selected ? Color.White : hover && Enabled ? Color.FromArgb(222, 228, 236) : Theme.Side);
            if (Selected) { using (SolidBrush b = new SolidBrush(Theme.Blue)) { g.FillRectangle(b, 0, 0, Theme.S(4), Height); } }
            TextRenderer.DrawText(g, Text, Selected ? strong : plain, new Rectangle(Theme.S(14), 0, Width - Theme.S(18), Height), !Enabled ? Color.FromArgb(150, 158, 170) : Selected ? Theme.Ink : Color.FromArgb(52, 62, 78),
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>What the rules say about the picks: a boxed list, refusals in red, warnings in amber, notes in grey.</summary>
    class VerdictPanel : Panel
    {
        Color stripe = Theme.Line;
        string title = "";
        string about = "";
        readonly List<KeyValuePair<string, Color>> rows = new List<KeyValuePair<string, Color>>();
        static readonly Font strong = Theme.F("Segoe UI Semibold", 9.5f, FontStyle.Regular);

        public VerdictPanel()
        {
            BackColor = Color.White;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            Resize += delegate { Build(); };
        }

        public void Waiting(string text)
        {
            stripe = Theme.Line; title = text; about = "";
            rows.Clear();
            Build();
        }

        public void Set(string aboutText, Verdict v)
        {
            about = aboutText.Trim();
            rows.Clear();
            foreach (string s in v.Refusals) { rows.Add(new KeyValuePair<string, Color>("✕  " + s, Theme.Bad)); }
            if (v.Allowed)
            {
                foreach (string s in v.Warnings) { rows.Add(new KeyValuePair<string, Color>("!   " + s, Theme.Amber)); }
                foreach (string s in v.Notes) { rows.Add(new KeyValuePair<string, Color>("•   " + s, Theme.Muted)); }
            }
            stripe = !v.Allowed ? Theme.Bad : v.Warnings.Count > 0 ? Theme.Amber : Theme.Good;
            title = !v.Allowed ? "This cannot run" : v.Warnings.Count > 0 ? "Ready, with warnings. Read them first" : "Ready to start";
            Build();
        }

        /// <summary>Its rows are laid out on real pixels each time its width changes, so a scale from outside must not touch them.</summary>
        protected override bool ScaleChildren { get { return false; } }

        int builtFor = -1;
        string builtKey = "";

        void Build()
        {
            string key = title + "|" + about + "|" + rows.Count + "|" + (rows.Count > 0 ? rows[0].Key : "") + "|" + (rows.Count > 0 ? rows[rows.Count - 1].Key : "");
            if (builtFor == Width && builtKey == key) { return; }
            builtFor = Width; builtKey = key;
            SuspendLayout();
            Controls.Clear();
            int y = Theme.S(10), w = Math.Max(120, Width - Theme.S(30));
            y = Row(title, strong, stripe == Theme.Line ? Theme.Muted : stripe, y, w) + Theme.S(2);
            if (about != "") { y = Row(about, Font, Theme.Ink, y, w); }
            foreach (KeyValuePair<string, Color> row in rows) { y = Row(row.Key, Font, row.Value, y, w); }
            Height = y + Theme.S(8);
            ResumeLayout();
            Invalidate();
        }

        int Row(string text, Font font, Color colour, int y, int w)
        {
            Label l = new Label();
            l.UseMnemonic = false;
            l.Font = font;
            l.Text = text;
            l.ForeColor = colour;
            l.BackColor = Color.White;
            int h = Math.Max(Theme.S(17), l.GetPreferredSize(new Size(w, 0)).Height);
            l.SetBounds(Theme.S(18), y, w, h);
            Controls.Add(l);
            return y + h + Theme.S(3);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (Pen pen = new Pen(Theme.Line)) { e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1); }
            using (SolidBrush b = new SolidBrush(stripe)) { e.Graphics.FillRectangle(b, 0, 0, Theme.S(5), Height); }
        }
    }

    /// <summary>The last question before a disk is wiped or changed for good: the person types yes, then presses OK.</summary>
    class ConfirmForm : Form
    {
        public ConfirmForm(string title, string message)
        {
            Text = title;
            Font = Theme.F("Segoe UI", 9f, FontStyle.Regular);
            BackColor = Color.White;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
            int w = Math.Min(500, Theme.D(Screen.PrimaryScreen.WorkingArea.Width) - 40);

            Label head = new Label();
            head.Text = "Are you sure?";
            head.Font = Theme.F("Segoe UI Semibold", 12f, FontStyle.Regular);
            head.ForeColor = Theme.Wipe;
            head.SetBounds(18, 14, w - 36, 26);
            Label body = new Label();
            body.UseMnemonic = false;
            body.Font = Font;
            body.Text = message;
            body.ForeColor = Theme.Ink;
            int height = Theme.TextHeight(body, w - 36);
            body.SetBounds(18, 46, w - 36, height);
            int y = 46 + height + 14;
            Label ask = new Label();
            ask.Text = "Type yes to go ahead:";
            ask.SetBounds(18, y + 4, 150, 20);
            TextBox box = new TextBox();
            box.MaxLength = 5;
            box.SetBounds(170, y, 90, 24);
            y += 40;
            Button ok = new Button();
            ok.Text = "OK";
            ok.Enabled = false;
            ok.FlatStyle = FlatStyle.System;
            ok.SetBounds(w - 18 - 90 - 8 - 90, y, 90, 30);
            ok.DialogResult = DialogResult.OK;
            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.FlatStyle = FlatStyle.System;
            cancel.SetBounds(w - 18 - 90, y, 90, 30);
            cancel.DialogResult = DialogResult.Cancel;
            box.TextChanged += delegate { ok.Enabled = box.Text.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase); };
            AcceptButton = ok;
            CancelButton = cancel;
            ClientSize = new Size(w, y + 46);
            Controls.Add(head); Controls.Add(body); Controls.Add(ask); Controls.Add(box); Controls.Add(ok); Controls.Add(cancel);
            ActiveControl = box;
            Theme.Up(this);
        }
    }
}
