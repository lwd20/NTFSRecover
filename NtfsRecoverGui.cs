/*
 * NTFSRecover GUI - browse deleted files on an NTFS drive in a folder tree and recover them
 *
 * Copyright (c) 2026 Jylees. All rights reserved.
 *
 * Uses the same engine as the command-line tool (NtfsRecover.cs); build both files together.
 */
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace NtfsRecover
{
    static class GuiApp
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var form = new MainForm(args);
            Application.Run(form);
            return form.ExitCode;
        }
    }

    // One folder in the tree of deleted files
    class FolderNode
    {
        public string Name;
        public bool Deleted, Unknown, IsRoot;
        public FolderNode Parent;
        public readonly SortedDictionary<string, FolderNode> Children = new SortedDictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        public readonly List<Rec> Files = new List<Rec>();
        public int Total;
        public long TotalSize;
        string display;   // cached "Original folder" text for the list

        public string Display()
        {
            if (display != null) return display;
            if (IsRoot) return display = "\\";
            string clean = CleanPath();
            return display = clean ?? RelPath();
        }

        public FolderNode Child(string name, bool deleted)
        {
            FolderNode c;
            if (!Children.TryGetValue(name, out c)) Children[name] = c = new FolderNode { Name = name, Parent = this };
            if (deleted) c.Deleted = true;
            return c;
        }

        public void Count()
        {
            Total = Files.Count;
            TotalSize = 0;
            foreach (Rec r in Files) TotalSize += r.DataSize;
            foreach (FolderNode c in Children.Values) { c.Count(); Total += c.Total; TotalSize += c.TotalSize; }
        }

        public void CollectFiles(List<Rec> into)
        {
            into.AddRange(Files);
            foreach (FolderNode c in Children.Values) c.CollectFiles(into);
        }

        // Path below the root, for the output folder: Users\me\Desktop or Unknown location\...
        public string RelPath()
        {
            var parts = new List<string>();
            for (FolderNode f = this; f != null && !f.IsRoot; f = f.Parent) parts.Add(f.Name);
            parts.Reverse();
            return string.Join("\\", parts.ToArray());
        }

        // Original path on the volume (\Users\me\Desktop), or null under "Unknown location"
        public string CleanPath()
        {
            var parts = new List<string>();
            for (FolderNode f = this; f != null && !f.IsRoot; f = f.Parent)
            {
                if (f.Unknown) return null;
                parts.Add(f.Name);
            }
            parts.Reverse();
            return "\\" + string.Join("\\", parts.ToArray());
        }
    }

    class SourceItem
    {
        public string Label;
        public char Drive;          // '\0' for an image file
        public string ImagePath;
        public bool OpenImage;      // the "Open image file..." entry
        public override string ToString() { return Label; }
    }

    // Items still in the Windows Recycle Bin of a drive. Each deleted item is a pair:
    // $I... holds the original path and $R... holds the content (a file or a whole folder).
    static class RecycleBin
    {
        public static List<Rec> Load(char drive)
        {
            return LoadFrom(drive + @":\$Recycle.Bin");
        }

        public static List<Rec> LoadFrom(string bin)
        {
            var list = new List<Rec>();
            if (!Directory.Exists(bin)) return list;
            string[] users;
            try { users = Directory.GetDirectories(bin); } catch { return list; }
            long id = -1;
            foreach (string user in users)
            {
                string[] infos;
                try { infos = Directory.GetFiles(user, "$I*"); } catch { continue; }
                foreach (string info in infos)
                {
                    try
                    {
                        byte[] b = File.ReadAllBytes(info);
                        if (b.Length < 24) continue;
                        long ver = BitConverter.ToInt64(b, 0);
                        DateTime deleted = DateTime.FromFileTime(BitConverter.ToInt64(b, 16));
                        string orig = ver == 2 && b.Length >= 28
                            ? Encoding.Unicode.GetString(b, 28, Math.Min(BitConverter.ToInt32(b, 24) * 2, b.Length - 28))
                            : Encoding.Unicode.GetString(b, 24, Math.Min(520, b.Length - 24));
                        orig = orig.TrimEnd('\0');
                        int z = orig.IndexOf('\0');
                        if (z >= 0) orig = orig.Substring(0, z);
                        string data = Path.Combine(user, "$R" + Path.GetFileName(info).Substring(2));
                        if (File.Exists(data)) list.Add(Make(orig, data, deleted, id--));
                        else if (Directory.Exists(data))
                            foreach (string f in Directory.GetFiles(data, "*", SearchOption.AllDirectories))
                                list.Add(Make(Path.Combine(orig, f.Substring(data.Length + 1)), f, deleted, id--));
                    }
                    catch { }
                }
            }
            return list;
        }

        static Rec Make(string orig, string data, DateTime deleted, long id)
        {
            var fi = new FileInfo(data);
            return new Rec
            {
                No = id,
                Name = Path.GetFileName(orig),
                Path = orig,
                CleanPath = orig.Length > 2 && orig[1] == ':' ? orig.Substring(2) : null,
                DataSize = fi.Length,
                Modified = fi.LastWriteTime,
                HasData = true,
                RecycledFile = data
            };
        }
    }

    // Saves a scan to a file, so a large drive does not have to be read again.
    // The file is tied to the volume through a hash of its boot sector.
    static class ScanFile
    {
        const string Magic = "NtfsRecover scan 1";

        public static string BootHash(IRawSource s)
        {
            using (var sha = System.Security.Cryptography.SHA1.Create())
                return Convert.ToBase64String(sha.ComputeHash(s.Read(0, 512)));
        }

        public static void Save(string path, char drive, string image, string hash, List<Rec> recs)
        {
            using (var w = new BinaryWriter(File.Create(path), Encoding.UTF8))
            {
                w.Write(Magic); w.Write(drive == '\0' ? "" : drive.ToString()); w.Write(image ?? ""); w.Write(hash);
                w.Write(recs.Count);
                foreach (Rec r in recs)
                {
                    w.Write(r.No); w.Write(r.Seq); w.Write(r.Name ?? ""); w.Write(r.Path ?? ""); w.Write(r.CleanPath != null); w.Write(r.CleanPath ?? "");
                    w.Write(r.Modified.HasValue ? r.Modified.Value.Ticks : -1L); w.Write(r.DataSize);
                    int flags = (r.Resident ? 1 : 0) | (r.HasData ? 2 : 0) | (r.Compressed ? 4 : 0) | (r.Encrypted ? 8 : 0) | (r.HasAttrList ? 16 : 0);
                    w.Write(flags); w.Write(r.LostClusters);
                    w.Write(r.ResidentData == null ? -1 : r.ResidentData.Length);
                    if (r.ResidentData != null) w.Write(r.ResidentData);
                    w.Write(r.Runs == null ? -1 : r.Runs.Count);
                    if (r.Runs != null) foreach (Run run in r.Runs) { w.Write(run.Lcn); w.Write(run.Length); }
                }
            }
        }

        public static void ReadHeader(string path, out char drive, out string image)
        {
            using (var rd = new BinaryReader(File.OpenRead(path), Encoding.UTF8))
            {
                if (rd.ReadString() != Magic) throw new InvalidDataException("This is not a saved NTFSRecover scan.");
                string d = rd.ReadString();
                drive = d.Length > 0 ? d[0] : '\0';
                image = rd.ReadString();
            }
        }

        public static List<Rec> Load(string path, IRawSource s)
        {
            var list = new List<Rec>();
            using (var rd = new BinaryReader(File.OpenRead(path), Encoding.UTF8))
            {
                if (rd.ReadString() != Magic) throw new InvalidDataException("This is not a saved NTFSRecover scan.");
                rd.ReadString(); rd.ReadString();
                if (rd.ReadString() != BootHash(s)) throw new InvalidDataException("This saved scan belongs to a different drive or image.");
                int n = rd.ReadInt32();
                for (int i = 0; i < n; i++)
                {
                    var r = new Rec { No = rd.ReadInt64(), Seq = rd.ReadUInt16(), Name = rd.ReadString(), Path = rd.ReadString() };
                    bool hasClean = rd.ReadBoolean(); string clean = rd.ReadString(); r.CleanPath = hasClean ? clean : null;
                    long t = rd.ReadInt64(); if (t >= 0) r.Modified = new DateTime(t);
                    r.DataSize = rd.ReadInt64();
                    int f = rd.ReadInt32();
                    r.Resident = (f & 1) != 0; r.HasData = (f & 2) != 0; r.Compressed = (f & 4) != 0; r.Encrypted = (f & 8) != 0; r.HasAttrList = (f & 16) != 0;
                    r.LostClusters = rd.ReadInt64();
                    int rl = rd.ReadInt32(); if (rl >= 0) r.ResidentData = rd.ReadBytes(rl);
                    int rc = rd.ReadInt32();
                    if (rc >= 0) { r.Runs = new List<Run>(); for (int k = 0; k < rc; k++) r.Runs.Add(new Run { Lcn = rd.ReadInt64(), Length = rd.ReadInt64() }); }
                    list.Add(r);
                }
            }
            return list;
        }
    }

    // Draws the toolbars flat: rounded outlined buttons, a filled blue primary button,
    // and the same light background for both bars.
    class FlatToolRenderer : ToolStripProfessionalRenderer
    {
        public static readonly Color Back = Color.FromArgb(243, 243, 243);
        readonly Color accent;

        public FlatToolRenderer(Color accent) { this.accent = accent; RoundedEdges = false; }

        static bool Flat(ToolStripItem item) { return item.Owner != null && !(item.Owner is ToolStripDropDown); }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip is ToolStripDropDown) { base.OnRenderToolStripBackground(e); return; }
            using (var b = new SolidBrush(Back)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip is ToolStripDropDown) { base.OnRenderToolStripBorder(e); return; }
            if ("line".Equals(e.ToolStrip.Tag))
                using (var p = new Pen(Color.FromArgb(222, 222, 222)))
                    e.Graphics.DrawLine(p, 0, e.ToolStrip.Height - 1, e.ToolStrip.Width, e.ToolStrip.Height - 1);
        }

        static GraphicsPath Round(Rectangle r, int rad)
        {
            var p = new GraphicsPath();
            int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static Color Darker(Color c, int by) { return Color.FromArgb(Math.Max(0, c.R - by), Math.Max(0, c.G - by), Math.Max(0, c.B - by)); }

        protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
        {
            var b = e.Item as ToolStripButton;
            if (b == null || !Flat(b)) { base.OnRenderButtonBackground(e); return; }
            Color fill, border;
            if ("primary".Equals(b.Tag))
            {
                fill = !b.Enabled ? Color.FromArgb(196, 204, 214) : b.Pressed ? Darker(accent, 40) : b.Selected ? Darker(accent, 22) : accent;
                border = fill;
            }
            else if (b.Checked)
            {
                fill = b.Selected ? Color.FromArgb(212, 230, 251) : Color.FromArgb(226, 238, 252);
                border = Color.FromArgb(120, 168, 222);
            }
            else if (!b.Enabled)
            {
                fill = Color.FromArgb(248, 248, 248);
                border = Color.FromArgb(226, 226, 226);
            }
            else
            {
                fill = b.Pressed ? Color.FromArgb(226, 234, 244) : b.Selected ? Color.FromArgb(245, 249, 254) : Color.White;
                border = b.Selected ? Color.FromArgb(150, 186, 226) : Color.FromArgb(208, 208, 208);
            }
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, b.Width - 1, b.Height - 1);
            using (GraphicsPath path = Round(r, Math.Max(3, b.Height / 7)))
            using (var br = new SolidBrush(fill))
            using (var pen = new Pen(border))
            {
                g.FillPath(br, path);
                g.DrawPath(pen, path);
            }
            g.SmoothingMode = SmoothingMode.Default;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (!Flat(e.Item) || e.Item is ToolStripStatusLabel) { base.OnRenderItemText(e); return; }
            Color c = "primary".Equals(e.Item.Tag) ? Color.White
                : e.Item is ToolStripLabel ? Color.FromArgb(96, 96, 96)
                : !e.Item.Enabled ? Color.FromArgb(160, 160, 160)
                : Color.FromArgb(32, 32, 32);
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, c, e.TextFormat);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            if (!Flat(e.Item)) { base.OnRenderSeparator(e); return; }
            int x = e.Item.Width / 2, h = e.Item.Height;
            using (var p = new Pen(Color.FromArgb(214, 214, 214))) e.Graphics.DrawLine(p, x, h / 4, x, h - h / 4);
        }
    }

    partial class MainForm : Form
    {
        public int ExitCode = 0;

        const string DeletedMark = "(deleted folder)";
        const int MaxRows = 5000;
        static readonly Color Accent = Color.FromArgb(0, 103, 192);
        static readonly Color Good = Color.FromArgb(16, 124, 16);
        static readonly Color Warn = Color.FromArgb(157, 93, 0);
        static readonly Color Muted = Color.FromArgb(128, 128, 128);
        static readonly Color DeletedColor = Color.FromArgb(181, 82, 59);

        readonly float scale;
        readonly string[] startArgs;

        ToolStripComboBox sourceBox;
        ToolStripButton scanBtn, subBtn, deepBtn;
        ToolStripTextBox searchBox;
        ToolStripButton recoverBtn;
        FlatToolRenderer toolRenderer;
        Panel taskPanel;
        Label taskTitle, taskDetail, taskTime;
        ProgressBar taskBar;
        Button cancelBtn;
        System.Windows.Forms.Timer taskTimer;
        volatile bool cancelReq;
        volatile string taskUnit;
        string taskName, taskExtra;
        DateTime taskStartUtc;
        DateTime? finishAt;
        long lastTotal;
        bool nonLinear, finishing;
        readonly List<KeyValuePair<double, long>> samples = new List<KeyValuePair<double, long>>();
        TreeView tree;
        ListView list;
        Label emptyLabel;
        Panel adminBar;
        ToolStripStatusLabel countLabel, selLabel, outLabel;
        ImageList icons;
        readonly Dictionary<string, int> iconIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        ContextMenuStrip listMenu, treeMenu;
        System.Windows.Forms.Timer searchTimer;

        IRawSource src;
        Volume ntfs;
        char srcDrive;
        string srcName;
        List<Rec> found = new List<Rec>();
        FolderNode rootFolder;
        readonly Dictionary<Rec, string> chance = new Dictionary<Rec, string>();
        readonly Dictionary<Rec, FolderNode> owner = new Dictionary<Rec, FolderNode>();
        readonly HashSet<Rec> checkedSet = new HashSet<Rec>();
        List<Rec> shownRows = new List<Rec>();
        readonly object ioLock = new object();   // one volume read at a time across threads
        int probeGen, previewGen;
        readonly HashSet<Rec> probed = new HashSet<Rec>();
        readonly Dictionary<Rec, ListViewItem> itemOf = new Dictionary<Rec, ListViewItem>();
        List<Rec> recycled = new List<Rec>();
        FolderNode recycleFolder;
        ToolStripComboBox timeBox, typeBox, sizeBox;
        ToolStripButton okOnlyBtn;
        SplitContainer listSplit;
        Label previewTitle, previewInfo;
        PictureBox previewPic;
        TextBox previewText;
        System.Windows.Forms.Timer previewTimer;
        int sortCol = 2;
        bool sortDesc = true;
        string outChosen;
        bool busy, filling;

        // Hidden switches used by the test script
        string snapPath, selectName, selfRecoverDir, saveScanTo, openScanFile;
        int selectRow = -1;
        bool autoDeep;
        bool demo;
        string demoScript;
        partial void RunDemoScript(string captionFile);   // only in the demo build
        string etaLog;
        double cancelAfter;

        int S(int v) { return (int)Math.Round(v * scale); }

        public MainForm(string[] args)
        {
            startArgs = args;
            using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;
            Text = "NTFSRecover " + Program.Version + "  ·  by Jyle2.kr" + (Program.IsAdmin() ? "  —  Administrator" : "");
            Font = new Font("Segoe UI", 9f);
            Size = new Size(S(1280), S(760));
            MinimumSize = new Size(S(760), S(420));
            StartPosition = FormStartPosition.CenterScreen;
            Icon = MakeAppIcon();
            KeyPreview = true;
            Program.ProbeZeros = false;   // checked lazily for the rows on screen

            BuildIcons();
            BuildUi();
            ParseArgs(args);
            UpdateStatus();
        }

        // ---- UI -----------------------------------------------------------

        void BuildUi()
        {
            // Toolbar
            toolRenderer = new FlatToolRenderer(Accent);
            var bar = new ToolStrip
            {
                GripStyle = ToolStripGripStyle.Hidden,
                Renderer = toolRenderer,
                BackColor = FlatToolRenderer.Back,
                Padding = new Padding(S(10), S(7), S(10), S(4)),
                ImageScalingSize = new Size(S(16), S(16))
            };
            bar.Items.Add(MakeLabel("Source"));
            sourceBox = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = S(250), FlatStyle = FlatStyle.System, Margin = new Padding(0, S(1), S(4), S(1)) };
            sourceBox.ComboBox.DropDownWidth = S(280);
            sourceBox.SelectedIndexChanged += OnSourceChanged;
            bar.Items.Add(sourceBox);
            scanBtn = MakeButton("Scan", Glyph("scan", Color.FromArgb(40, 40, 40)), "Read the drive and list deleted files (F5)");
            scanBtn.Click += delegate { StartScan(); };
            bar.Items.Add(scanBtn);
            bar.Items.Add(new ToolStripSeparator { Margin = new Padding(S(6), 0, S(6), 0) });
            searchBox = new ToolStripTextBox { AutoSize = false, Width = S(220), BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, S(1), 0, S(1)) };
            searchBox.TextChanged += delegate { searchTimer.Stop(); searchTimer.Start(); };
            bar.Items.Add(searchBox);
            subBtn = Styled(new ToolStripButton("Include subfolders") { CheckOnClick = true, ToolTipText = "Also list the files inside subfolders of the selected folder" });
            subBtn.CheckedChanged += delegate { RefreshList(); };

            recoverBtn = MakeButton("Recover selected", Glyph("recover", Color.White), "Recover the checked files");
            recoverBtn.Tag = "primary";
            recoverBtn.Alignment = ToolStripItemAlignment.Right;
            recoverBtn.Padding = new Padding(S(14), S(3), S(14), S(3));
            recoverBtn.Margin = new Padding(S(4), S(1), 0, S(2));
            recoverBtn.Click += delegate { Recover(new List<Rec>(checkedSet)); };
            bar.Items.Add(recoverBtn);
            deepBtn = MakeButton("Deep scan", Glyph("deep", Color.FromArgb(40, 40, 40)), "Search free space for photos, videos and documents whose records are gone");
            deepBtn.Alignment = ToolStripItemAlignment.Right;
            deepBtn.Click += delegate { DeepScan(); };
            bar.Items.Add(deepBtn);

            BuildTaskPanel();

            // Administrator notice
            adminBar = new Panel { Dock = DockStyle.Top, Height = S(36), BackColor = Color.FromArgb(255, 244, 206), Visible = !Program.IsAdmin(), Padding = new Padding(S(12), 0, S(8), 0) };
            var adminText = new Label { Text = "Not running as administrator: drives can't be read, image files can.", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(99, 56, 6) };
            var adminBtn = new Button { Text = "Restart as administrator", AutoSize = true, Dock = DockStyle.Right, FlatStyle = FlatStyle.System };
            adminBtn.Click += delegate { RestartAsAdmin(SelectedDriveArg()); };
            var adminBtnWrap = new Panel { Dock = DockStyle.Right, Width = S(190), Padding = new Padding(0, S(5), 0, S(5)) };
            adminBtnWrap.Controls.Add(adminBtn);
            adminBar.Controls.Add(adminText);
            adminBar.Controls.Add(adminBtnWrap);

            // Tree and list
            var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, SplitterWidth = S(5) };
            tree = new TreeView
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                ImageList = icons,
                HideSelection = false,
                ShowLines = false,
                HotTracking = true,
                FullRowSelect = true,
                ItemHeight = S(24),
                Indent = S(16)
            };
            tree.HandleCreated += delegate { SetWindowTheme(tree.Handle, "Explorer", null); };
            tree.BeforeExpand += OnBeforeExpand;
            tree.AfterSelect += delegate { if (searchBox.Text.Length > 0) searchBox.Text = ""; else RefreshList(); };
            tree.NodeMouseClick += (s, e) => { if (e.Button == MouseButtons.Right) tree.SelectedNode = e.Node; };
            split.Panel1.Controls.Add(tree);
            split.Panel1.Padding = new Padding(S(4), S(4), 0, 0);

            list = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                CheckBoxes = true,
                FullRowSelect = true,
                BorderStyle = BorderStyle.None,
                SmallImageList = icons,
                HideSelection = false
            };
            list.HandleCreated += delegate { SetWindowTheme(list.Handle, "Explorer", null); };
            list.Columns.Add("Name", S(260));
            list.Columns.Add("Size", S(85), HorizontalAlignment.Right);
            list.Columns.Add("Modified", S(125));
            list.Columns.Add("Chance", S(120));
            list.Columns.Add("Original folder", S(330));
            list.ColumnClick += OnColumnClick;
            list.Resize += delegate { FitLastColumn(); };
            list.ItemChecked += OnItemChecked;
            list.KeyDown += (s, e) => { if (e.Control && e.KeyCode == Keys.A) { SetChecked(shownRows, true); e.Handled = true; } };
            emptyLabel = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Muted,
                BackColor = SystemColors.Window,
                Text = "Pick a drive and press Scan."
            };
            listSplit = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2, SplitterWidth = S(5) };
            listSplit.Panel1.Controls.Add(list);
            listSplit.Panel1.Controls.Add(emptyLabel);
            emptyLabel.BringToFront();
            BuildPreview(listSplit.Panel2);
            split.Panel2.Controls.Add(listSplit);
            list.SelectedIndexChanged += delegate { previewTimer.Stop(); previewTimer.Start(); };

            // Status bar
            var status = new StatusStrip { SizingGrip = true, LayoutStyle = ToolStripLayoutStyle.HorizontalStackWithOverflow, Padding = new Padding(S(8), 0, S(4), 0) };
            countLabel = new ToolStripStatusLabel();
            selLabel = new ToolStripStatusLabel { Margin = new Padding(S(16), 0, 0, 0) };
            outLabel = new ToolStripStatusLabel { Alignment = ToolStripItemAlignment.Right, IsLink = true, LinkBehavior = LinkBehavior.HoverUnderline, ToolTipText = "Click to choose where recovered files are saved" };
            outLabel.Click += delegate { ChooseOutput(); };
            status.Items.AddRange(new ToolStripItem[] { countLabel, selLabel, outLabel });

            // Filter bar
            var filterBar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Renderer = toolRenderer, BackColor = FlatToolRenderer.Back, Tag = "line", Padding = new Padding(S(10), S(1), S(10), S(7)) };
            filterBar.Items.Add(MakeLabel("Show"));
            timeBox = MakeFilterBox(S(120), "Any time", "Today", "Last 7 days", "Last 30 days", "Last year");
            typeBox = MakeFilterBox(S(120), "All types", "Photos", "Videos", "Audio", "Documents", "Archives", "Other");
            sizeBox = MakeFilterBox(S(120), "Any size", "Under 1 MB", "Over 1 MB", "Over 100 MB");
            okOnlyBtn = new ToolStripButton("Recoverable only") { CheckOnClick = true, ToolTipText = "Hide files that are already wiped, overwritten or have no data left" };
            Styled(okOnlyBtn);
            okOnlyBtn.CheckedChanged += delegate { RefreshList(); };
            var resetBtn = Styled(new ToolStripButton("Reset") { ToolTipText = "Show everything again" });
            resetBtn.Click += delegate
            {
                filling = true;
                timeBox.SelectedIndex = typeBox.SelectedIndex = sizeBox.SelectedIndex = 0;
                okOnlyBtn.Checked = subBtn.Checked = false;
                filling = false;
                RefreshList();
            };
            filterBar.Items.AddRange(new ToolStripItem[] { timeBox, typeBox, sizeBox, new ToolStripSeparator(), okOnlyBtn, subBtn, new ToolStripSeparator(), resetBtn });

            // Menu
            var menu = new MenuStrip { RenderMode = ToolStripRenderMode.System, BackColor = FlatToolRenderer.Back, Padding = new Padding(S(6), S(2), 0, S(2)) };
            var fileMenu = new ToolStripMenuItem("File");
            fileMenu.DropDownItems.Add("Open image file...", null, delegate { OpenImageDialog(); });
            fileMenu.DropDownItems.Add("Create disk image...", null, delegate { CreateImage(); });
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add("Save scan results...", null, delegate { SaveScan(); });
            fileMenu.DropDownItems.Add("Open scan results...", null, delegate { OpenScan(); });
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add("Exit", null, delegate { Close(); });
            var toolsMenu = new ToolStripMenuItem("Tools");
            toolsMenu.DropDownItems.Add("Scan", null, delegate { StartScan(); });
            toolsMenu.DropDownItems.Add("Recover checked files", null, delegate { Recover(new List<Rec>(checkedSet)); });
            toolsMenu.DropDownItems.Add("Deep scan for photos, videos and documents...", null, delegate { DeepScan(); });
            toolsMenu.DropDownItems.Add(new ToolStripSeparator());
            toolsMenu.DropDownItems.Add("Choose where to save...", null, delegate { ChooseOutput(); });
            var helpMenu = new ToolStripMenuItem("Help");
            helpMenu.DropDownItems.Add("About NTFSRecover", null, delegate
            {
                MessageBox.Show(this, "NTFSRecover " + Program.Version + "\nMade by Jyle2.kr\n\nRecovers deleted files from NTFS, FAT32 and exFAT.\n\ngithub.com/lwd20/NTFSRecover\n(c) 2026 Jylees",
                    "About NTFSRecover", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
            menu.Items.AddRange(new ToolStripItem[] { fileMenu, toolsMenu, helpMenu });
            MainMenuStrip = menu;

            Controls.Add(split);
            Controls.Add(taskPanel);
            Controls.Add(adminBar);
            Controls.Add(filterBar);
            Controls.Add(bar);
            Controls.Add(menu);
            Controls.Add(status);
            Load += delegate
            {
                split.SplitterDistance = S(270);
                listSplit.SplitterDistance = Math.Max(S(300), listSplit.Width - Math.Min(S(360), listSplit.Width * 3 / 10));
            };

            // Context menus
            listMenu = new ContextMenuStrip();
            listMenu.Items.Add("Recover", null, delegate { Recover(SelectedRows()); });
            listMenu.Items.Add("Check", null, delegate { SetChecked(SelectedRows(), true); });
            listMenu.Items.Add("Uncheck", null, delegate { SetChecked(SelectedRows(), false); });
            listMenu.Items.Add(new ToolStripSeparator());
            listMenu.Items.Add("Check all in this view", null, delegate { SetChecked(shownRows, true); });
            listMenu.Items.Add("Uncheck all", null, delegate { checkedSet.Clear(); RefreshChecks(); });
            listMenu.Items.Add(new ToolStripSeparator());
            var listPrev = listMenu.Items.Add("Find in previous versions", null, delegate
            {
                List<Rec> sel = SelectedRows();
                if (sel.Count > 0 && sel[0].CleanPath != null) FindPrevious(sel[0].CleanPath);
            });
            listMenu.Opening += (s, e) =>
            {
                List<Rec> sel = SelectedRows();
                if (sel.Count == 0) { e.Cancel = true; return; }
                listPrev.Enabled = srcDrive != '\0' && sel.Count == 1 && sel[0].CleanPath != null;
            };
            list.ContextMenuStrip = listMenu;

            treeMenu = new ContextMenuStrip();
            treeMenu.Items.Add("Recover this folder", null, delegate
            {
                FolderNode f = SelectedFolder();
                if (f == null) return;
                var all = new List<Rec>();
                f.CollectFiles(all);
                Recover(all);
            });
            treeMenu.Items.Add("Check all files in this folder", null, delegate
            {
                FolderNode f = SelectedFolder();
                if (f == null) return;
                var all = new List<Rec>();
                f.CollectFiles(all);
                SetChecked(all, true);
            });
            treeMenu.Items.Add(new ToolStripSeparator());
            var treePrev = treeMenu.Items.Add("Find in previous versions", null, delegate
            {
                FolderNode f = SelectedFolder();
                if (f != null && f.CleanPath() != null) FindPrevious(f.CleanPath());
            });
            treeMenu.Opening += (s, e) =>
            {
                FolderNode f = SelectedFolder();
                if (f == null) { e.Cancel = true; return; }
                treePrev.Enabled = srcDrive != '\0' && !f.IsRoot && f.CleanPath() != null;
            };
            tree.ContextMenuStrip = treeMenu;

            searchTimer = new System.Windows.Forms.Timer { Interval = 200 };
            searchTimer.Tick += delegate { searchTimer.Stop(); RefreshList(); };

            // Sources
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    string fs = d.DriveFormat;
                    if (fs != "NTFS" && fs != "FAT32" && fs != "exFAT" && fs != "FAT") continue;
                    string label = d.VolumeLabel.Length > 0 ? d.VolumeLabel : d.DriveType == DriveType.Removable ? "USB drive" : "Local disk";
                    sourceBox.Items.Add(new SourceItem { Label = string.Format("{0}  {1}  ({2}, {3})", d.Name.Substring(0, 2), label, fs, FormatSize(d.TotalSize)), Drive = char.ToUpperInvariant(d.Name[0]) });
                }
                catch { }
            }
            sourceBox.Items.Add(new SourceItem { Label = "Open image file...", OpenImage = true });
            string sys = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
            foreach (object o in sourceBox.Items)
                if (((SourceItem)o).Drive == char.ToUpperInvariant(sys[0])) { sourceBox.SelectedItem = o; break; }
            if (sourceBox.SelectedIndex < 0 && sourceBox.Items.Count > 1) sourceBox.SelectedIndex = 0;
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hWnd, string app, string idList);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wp, string lp);

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            SendMessage(searchBox.TextBox.Handle, 0x1501, (IntPtr)1, "Search by name");
            if (openScanFile != null) OpenScanFile(openScanFile);
            else if (demo)
            {
                // Recording mode: a clean, fixed-size window that stays on top; the scan is started by a click
                adminBar.Visible = false;
                TopMost = true;
                WindowState = FormWindowState.Normal;
                Size = new Size(S(1180), S(700));
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 2);
                listSplit.SplitterDistance = Math.Max(S(300), listSplit.Width - Math.Min(S(360), listSplit.Width * 3 / 10));
                if (demoScript != null) RunDemoScript(demoScript);
            }
            else if (sourceBox.SelectedItem != null && startArgs.Length > 0) StartScan();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.F5 && !busy) { StartScan(); e.Handled = true; }
            if (e.KeyCode == Keys.Escape && busy) { RequestCancel(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.F) { searchBox.Focus(); e.Handled = true; }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            CloseSource();
        }

        void ParseArgs(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                Func<string> next = () => i + 1 < args.Length ? args[++i] : null;
                if (a == "--snap") snapPath = next();
                else if (a == "--select") selectName = next();
                else if (a == "--self-recover") selfRecoverDir = next();
                else if (a == "--row") selectRow = int.Parse(next());
                else if (a == "--throttle") ImageSource.ThrottleMBps = double.Parse(next(), System.Globalization.CultureInfo.InvariantCulture);
                else if (a == "--deep") autoDeep = true;
                else if (a == "--demo") demo = true;
                else if (a == "--demo-script") demoScript = next();
                else if (a == "--eta-log") etaLog = next();
                else if (a == "--cancel-after") cancelAfter = double.Parse(next(), System.Globalization.CultureInfo.InvariantCulture);
                else if (a == "--save-scan") saveScanTo = next();
                else if (a == "--open-scan") openScanFile = next();
                else if (a == "--out") outChosen = next();
                else if (a.Length >= 2 && a[1] == ':' && (a.Length == 2 || a == a.Substring(0, 2) + "\\"))
                {
                    char drive = char.ToUpperInvariant(a[0]);
                    foreach (object o in sourceBox.Items)
                        if (((SourceItem)o).Drive == drive) { sourceBox.SelectedItem = o; break; }
                }
                else if (File.Exists(a)) AddImage(Path.GetFullPath(a));
            }
        }

        void AddImage(string path)
        {
            var item = new SourceItem { Label = "Image: " + Path.GetFileName(path), ImagePath = path };
            sourceBox.Items.Insert(sourceBox.Items.Count - 1, item);
            sourceBox.SelectedItem = item;
        }

        object lastSource;
        void OnSourceChanged(object sender, EventArgs e)
        {
            var item = sourceBox.SelectedItem as SourceItem;
            if (item == null) return;
            if (item.OpenImage)
            {
                using (var dlg = new OpenFileDialog { Title = "Open an NTFS volume image", Filter = "Disk images (*.img;*.dd;*.raw;*.bin)|*.img;*.dd;*.raw;*.bin|All files (*.*)|*.*" })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        if (!Program.LooksLikeVolumeImage(dlg.FileName))
                        {
                            MessageBox.Show(this, "Not an NTFS, FAT32 or exFAT image.", "NTFSRecover", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            sourceBox.SelectedItem = lastSource;
                        }
                        else AddImage(dlg.FileName);
                    }
                    else sourceBox.SelectedItem = lastSource;
                }
                return;
            }
            lastSource = item;
            UpdateStatus();
        }

        string SelectedDriveArg()
        {
            var item = sourceBox.SelectedItem as SourceItem;
            return item != null && item.Drive != '\0' ? item.Drive + ":" : "";
        }

        void RestartAsAdmin(string arg)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, arg) { Verb = "runas", UseShellExecute = true });
                Close();
            }
            catch (Win32Exception) { }   // the user said no to the UAC prompt
        }

        // ---- Icons --------------------------------------------------------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SHGetFileInfo(string path, uint attr, ref SHFILEINFO info, uint size, uint flags);
        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr h);

        const uint SHGFI_ICON = 0x100, SHGFI_SMALLICON = 0x1, SHGFI_OPENICON = 0x2, SHGFI_USEFILEATTRIBUTES = 0x10;
        const int IconDrive = 0, IconFolder = 1, IconFolderOpen = 2, IconImage = 3, IconFile = 4, IconRecycle = 5;

        Icon ShellIcon(string path, uint attr, uint extra)
        {
            var info = new SHFILEINFO();
            SHGetFileInfo(path, attr, ref info, (uint)Marshal.SizeOf(info), SHGFI_ICON | SHGFI_SMALLICON | extra);
            if (info.hIcon == IntPtr.Zero) return null;
            Icon icon = (Icon)Icon.FromHandle(info.hIcon).Clone();
            DestroyIcon(info.hIcon);
            return icon;
        }

        void AddIcon(Icon icon)
        {
            if (icon != null) icons.Images.Add(icon);
            else icons.Images.Add(new Bitmap(icons.ImageSize.Width, icons.ImageSize.Height));
        }

        void BuildIcons()
        {
            icons = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(S(16), S(16)) };
            string sys = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\";
            AddIcon(ShellIcon(sys, 0, 0));
            AddIcon(ShellIcon("folder", 0x10, SHGFI_USEFILEATTRIBUTES));
            AddIcon(ShellIcon("folder", 0x10, SHGFI_USEFILEATTRIBUTES | SHGFI_OPENICON));
            AddIcon(ShellIcon("x.img", 0x80, SHGFI_USEFILEATTRIBUTES));
            AddIcon(ShellIcon("file", 0x80, SHGFI_USEFILEATTRIBUTES));
            AddIcon(StockIcon(32) ?? ShellIcon("folder", 0x10, SHGFI_USEFILEATTRIBUTES));   // full Recycle Bin
        }

        int FileIcon(string name)
        {
            string ext = Path.GetExtension(name);
            if (string.IsNullOrEmpty(ext) || ext.Length > 12) return IconFile;
            int idx;
            if (iconIndex.TryGetValue(ext, out idx)) return idx;
            Icon icon = ShellIcon("x" + ext, 0x80, SHGFI_USEFILEATTRIBUTES);
            if (icon == null) idx = IconFile;
            else { icons.Images.Add(icon); idx = icons.Images.Count - 1; }
            iconIndex[ext] = idx;
            return idx;
        }

        // A small app icon drawn at run time: a blue tile with a white arrow coming back up.
        Icon MakeAppIcon()
        {
            try { Icon own = Icon.ExtractAssociatedIcon(Application.ExecutablePath); if (own != null) return own; } catch { }
            var bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = new GraphicsPath())
                {
                    path.AddArc(2, 2, 10, 10, 180, 90); path.AddArc(20, 2, 10, 10, 270, 90);
                    path.AddArc(20, 20, 10, 10, 0, 90); path.AddArc(2, 20, 10, 10, 90, 90);
                    path.CloseFigure();
                    using (var b = new SolidBrush(Accent)) g.FillPath(b, path);
                }
                using (var pen = new Pen(Color.White, 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLine(pen, 16, 24, 16, 10);
                    g.DrawLine(pen, 10, 15, 16, 9);
                    g.DrawLine(pen, 22, 15, 16, 9);
                }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        // ---- Background work ---------------------------------------------

        // Runs work on a background thread while the task bar shows progress, time left and Cancel.
        // work gets report(done, total); it throws OperationCanceledException once Cancel is pressed.
        // unit says what done/total count: "bytes", or a word such as "files" (time left is
        // computed from the measured speed, so the unit must grow in step with the time spent).
        void RunBusy(string text, Action<Action<long, long>> work, Action done, Action failed = null, Action cancelled = null, string unit = null)
        {
            if (busy) return;
            cancelReq = false;
            taskUnit = unit;
            SetBusy(true, text);
            int last = 0;
            Action<long, long> report = (d, t) =>
            {
                if (cancelReq) throw new OperationCanceledException();
                int now = Environment.TickCount;
                if (now - last < 200 && d < t) return;
                last = now;
                Post(() => OnTaskProgress(d, t));
            };
            var th = new Thread(() =>
            {
                Exception err = null;
                try { work(report); }
                catch (Exception ex) { err = ex; }
                Post(() =>
                {
                    SetBusy(false, null);
                    if (err == null) { done(); return; }
                    if (err is OperationCanceledException)
                    {
                        Action a = cancelled ?? failed;
                        if (a != null) a();
                        return;
                    }
                    if (failed != null) failed();
                    if (err is UnauthorizedAccessException && srcDriveForError != '\0')
                    {
                        if (MessageBox.Show(this, "Reading " + srcDriveForError + ": needs administrator rights.\nRestart as administrator?",
                            "NTFSRecover", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                            RestartAsAdmin(srcDriveForError + ":");
                        return;
                    }
                    MessageBox.Show(this, err.Message, "NTFSRecover", MessageBoxButtons.OK, MessageBoxIcon.Error);
                });
            });
            th.IsBackground = true;
            th.Start();
        }
        char srcDriveForError;

        void Log(string line)
        {
            if (etaLog == null) return;
            try { File.AppendAllText(etaLog, DateTime.Now.ToString("HH:mm:ss.f") + " " + line + "\r\n"); } catch { }
        }

        void Post(Action a)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(a); }
            catch (InvalidOperationException) { }
        }

        void SetBusy(bool on, string text)
        {
            busy = on;
            if (on)
            {
                taskName = text;
                taskExtra = null;
                samples.Clear();
                lastTotal = -1;
                nonLinear = finishing = false;
                finishAt = null;
                taskStartUtc = DateTime.UtcNow;
                Log("TASK-START " + text);
                taskBar.Value = 0;
                cancelBtn.Text = "Cancel";
                cancelBtn.Enabled = true;
                taskTitle.Text = text;
                taskDetail.Text = "";
                taskTime.Text = "Estimating time left...";
                taskPanel.Visible = true;
                taskTimer.Start();
            }
            else
            {
                taskTimer.Stop();
                taskPanel.Visible = false;
                Log("TASK-END " + (DateTime.UtcNow - taskStartUtc).TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
            }
            scanBtn.Enabled = deepBtn.Enabled = sourceBox.Enabled = !on;
            tree.Enabled = list.Enabled = !on;
            UpdateStatus();
        }

        void RequestCancel()
        {
            if (!busy || cancelReq) return;
            cancelReq = true;
            cancelBtn.Enabled = false;
            cancelBtn.Text = "Stopping...";
            RefreshTaskTime();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy && !cancelReq)
            {
                if (MessageBox.Show(this, "A task is still running.\nStop it and close?", "NTFSRecover",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) { e.Cancel = true; return; }
                cancelReq = true;
            }
            base.OnFormClosing(e);
        }

        void BuildTaskPanel()
        {
            taskPanel = new Panel { Dock = DockStyle.Top, Height = S(62), BackColor = Color.FromArgb(234, 243, 253), Visible = false, Padding = new Padding(S(16), S(8), S(12), S(8)) };
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, BackColor = Color.Transparent, Margin = Padding.Empty };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(360)));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(112)));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            taskTitle = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Font = new Font(Font.FontFamily, 9.5f, FontStyle.Bold), Margin = Padding.Empty };
            taskBar = new ProgressBar { Dock = DockStyle.Fill, Maximum = 1000, Style = ProgressBarStyle.Continuous, Margin = new Padding(0, S(5), S(20), S(5)) };
            taskTime = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, AutoEllipsis = true, Margin = Padding.Empty };
            taskDetail = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, AutoEllipsis = true, ForeColor = Color.FromArgb(96, 96, 96), Margin = Padding.Empty };
            cancelBtn = new Button { Text = "Cancel", Dock = DockStyle.Fill, FlatStyle = FlatStyle.System, Margin = new Padding(S(14), S(5), 0, S(5)) };
            cancelBtn.Click += delegate { RequestCancel(); };
            grid.Controls.Add(taskTitle, 0, 0);
            grid.Controls.Add(taskBar, 0, 1);
            grid.Controls.Add(taskTime, 1, 0);
            grid.Controls.Add(taskDetail, 1, 1);
            grid.Controls.Add(cancelBtn, 2, 0);
            grid.SetRowSpan(cancelBtn, 2);
            taskPanel.Controls.Add(grid);
            taskTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            taskTimer.Tick += delegate { RefreshTaskTime(); };
        }

        void SetTaskExtra(string extra)
        {
            if (!busy) return;
            taskExtra = extra;
            taskTitle.Text = extra == null ? taskName : taskName + "  ·  " + extra;
        }

        // Time left comes from the speed measured over the last 20 seconds (or since the start,
        // early on), so it follows the drive's real pace instead of a guess.
        void OnTaskProgress(long d, long t)
        {
            if (!busy) return;
            double secs = (DateTime.UtcNow - taskStartUtc).TotalSeconds;
            if (lastTotal >= 0 && t != lastTotal) nonLinear = true;   // the total keeps growing: no honest estimate
            lastTotal = t;
            taskBar.Value = t <= 0 ? 0 : (int)Math.Min(1000, d * 1000 / t);
            samples.Add(new KeyValuePair<double, long>(secs, d));
            while (samples.Count > 2 && secs - samples[0].Key > 20) samples.RemoveAt(0);

            double rate = 0;
            double span = secs - samples[0].Key;
            long moved = d - samples[0].Value;
            if (span >= 1 && moved > 0) rate = moved / span;   // measured between reports, so start-up delay is left out
            else if (secs >= 1.5 && d > 0) rate = d / secs;

            string unit = taskUnit;
            string amount;
            if (nonLinear) amount = string.Format("{0:N0} {1} read", d, unit ?? "items");
            else if (unit == "bytes") amount = FormatSize(d) + " of " + FormatSize(t) + (rate > 0 ? "  ·  " + FormatSize((long)rate) + "/s" : "");
            else if (unit != null) amount = string.Format("{0:N0} of {1:N0} {2}", d, t, unit);
            else amount = "";
            if (!nonLinear && t > 0) amount += (amount.Length > 0 ? "  ·  " : "") + (d * 100 / t) + "%";
            taskDetail.Text = amount;

            finishing = t > 0 && d >= t;
            if (!nonLinear && !finishing && rate > 0) finishAt = DateTime.Now.AddSeconds((t - d) / rate);
            if (etaLog != null) Log(string.Format(System.Globalization.CultureInfo.InvariantCulture, "P {0:F1} {1} {2} {3}", secs, d, t, finishAt.HasValue ? finishAt.Value.ToString("HH:mm:ss.f") : "-"));
            if (cancelAfter > 0 && secs >= cancelAfter && !taskName.StartsWith("Reading")) RequestCancel();
            RefreshTaskTime();
        }

        void RefreshTaskTime()
        {
            if (!busy) return;
            TimeSpan elapsed = DateTime.UtcNow - taskStartUtc;
            if (cancelReq) taskTime.Text = "Stopping...";
            else if (finishing) taskTime.Text = "Finishing up...";
            else if (nonLinear) taskTime.Text = "Elapsed " + Duration(elapsed);
            else if (finishAt == null) taskTime.Text = "Estimating time left...";
            else
            {
                TimeSpan left = finishAt.Value - DateTime.Now;
                if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                taskTime.Text = Duration(left) + " left  ·  done at " + finishAt.Value.ToString(left.TotalMinutes >= 10 ? "HH:mm" : "HH:mm:ss");
            }
        }

        static string Duration(TimeSpan s)
        {
            if (s.TotalSeconds < 60) return Math.Max(1, (int)Math.Ceiling(s.TotalSeconds)) + " s";
            if (s.TotalMinutes < 60) return string.Format("{0} min {1:00} s", (int)s.TotalMinutes, s.Seconds);
            return string.Format("{0} h {1:00} min", (int)s.TotalHours, s.Minutes);
        }

        // ---- Toolbar helpers ---------------------------------------------

        ToolStripLabel MakeLabel(string text)
        {
            return new ToolStripLabel(text) { Margin = new Padding(S(2), S(1), S(6), S(2)) };
        }

        ToolStripButton Styled(ToolStripButton b)
        {
            b.AutoSize = true;
            b.Padding = new Padding(S(8), S(3), S(8), S(3));
            b.Margin = new Padding(S(3), S(1), S(3), S(2));
            return b;
        }

        ToolStripButton MakeButton(string text, Image img, string tip)
        {
            var b = new ToolStripButton(text, img)
            {
                ToolTipText = tip,
                DisplayStyle = img != null ? ToolStripItemDisplayStyle.ImageAndText : ToolStripItemDisplayStyle.Text,
                TextImageRelation = TextImageRelation.ImageBeforeText,
                ImageScaling = ToolStripItemImageScaling.None
            };
            return Styled(b);
        }

        // Small line icons for the toolbar, drawn to match the text.
        Bitmap Glyph(string kind, Color c)
        {
            int n = S(16);
            float k = n / 16f;
            var bmp = new Bitmap(n, n);
            using (Graphics g = Graphics.FromImage(bmp))
            using (var pen = new Pen(c, Math.Max(1.5f, 1.7f * k)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (kind == "scan")
                {
                    float cx = 8 * k, r = 5.5f * k;
                    g.DrawArc(pen, cx - r, cx - r, 2 * r, 2 * r, 30, 290);
                    double a = 320 * Math.PI / 180;
                    float ex = cx + (float)(Math.Cos(a) * r), ey = cx + (float)(Math.Sin(a) * r);
                    Head(g, pen, ex, ey, (float)-Math.Sin(a), (float)Math.Cos(a), 3.6f * k);
                }
                else if (kind == "deep")
                {
                    g.DrawEllipse(pen, 2 * k, 2 * k, 8.5f * k, 8.5f * k);
                    g.DrawLine(pen, 9.6f * k, 9.6f * k, 14 * k, 14 * k);
                }
                else if (kind == "recover")
                {
                    g.DrawLine(pen, 8 * k, 11 * k, 8 * k, 2.5f * k);
                    g.DrawLines(pen, new[] { new PointF(4.2f * k, 6.3f * k), new PointF(8 * k, 2.5f * k), new PointF(11.8f * k, 6.3f * k) });
                    g.DrawLine(pen, 3 * k, 14 * k, 13 * k, 14 * k);
                }
            }
            return bmp;
        }

        static void Head(Graphics g, Pen p, float x, float y, float dx, float dy, float len)
        {
            double a = Math.Atan2(dy, dx);
            for (int s = -1; s <= 1; s += 2)
            {
                double b = a + Math.PI + s * 0.6;
                g.DrawLine(p, x, y, x + (float)(Math.Cos(b) * len), y + (float)(Math.Sin(b) * len));
            }
        }

        void CloseSource()
        {
            probeGen++;
            if (src != null) { lock (ioLock) { try { src.Dispose(); } catch { } } }
            src = null;
            ntfs = null;
            Program.current = null;
        }

        // ---- Scanning -----------------------------------------------------

        void StartScan() { StartScan(null); }

        // Reads the drive, or loads a saved scan of it when scanFile is given.
        void StartScan(string scanFile)
        {
            var item = sourceBox.SelectedItem as SourceItem;
            if (item == null || item.OpenImage || busy) return;
            if (item.Drive != '\0' && !Program.IsAdmin())
            {
                if (MessageBox.Show(this, "Reading " + item.Drive + ": needs administrator rights.\nRestart as administrator?",
                    "NTFSRecover", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    RestartAsAdmin(item.Drive + ":");
                return;
            }

            CloseSource();
            checkedSet.Clear();
            found = new List<Rec>();
            recycled = new List<Rec>();
            tree.Nodes.Clear();
            ShowRows(new List<Rec>());
            ClearPreview();
            string text = scanFile == null ? "Reading the drive..." : "Opening the saved scan...";
            emptyLabel.Text = text;
            emptyLabel.Visible = true;
            srcDriveForError = item.Drive;

            IRawSource s = null;
            Volume n = null;
            var recs = new List<Rec>();
            var bin = new List<Rec>();
            var scanChance = new Dictionary<Rec, string>();
            RunBusy(text, report =>
            {
                s = item.Drive != '\0' ? (IRawSource)new VolumeSource(item.Drive) : new ImageSource(item.ImagePath);
                n = Volume.Open(s);
                taskUnit = n is Ntfs ? "MFT records" : "folders";
                try { n.LoadBitmap(); } catch { }
                if (scanFile == null) recs.AddRange(n.ScanDeleted(report));
                else recs.AddRange(ScanFile.Load(scanFile, s));
                if (item.Drive != '\0') { try { bin.AddRange(RecycleBin.Load(item.Drive)); } catch { } }
                Program.current = n;
                foreach (Rec r in recs) scanChance[r] = Program.Chance(r);
                foreach (Rec r in bin) scanChance[r] = "In Recycle Bin";
            },
            () =>
            {
                src = s;
                ntfs = n;
                Program.current = n;
                srcDrive = item.Drive;
                srcName = item.Drive != '\0' ? item.Drive + ":" : Path.GetFileName(item.ImagePath);
                found = recs;
                recycled = bin;
                lock (probed) probed.Clear();
                chance.Clear();
                foreach (var kv in scanChance) chance[kv.Key] = kv.Value;
                BuildTree();
                emptyLabel.Text = found.Count + recycled.Count == 0 ? "No deleted files were found on this drive." : "";
                UpdateStatus();
                AfterScanForTests();
            },
            () =>
            {
                if (s != null) s.Dispose();
                emptyLabel.Text = "Pick a drive and press Scan.";
            }, null, "MFT records");
        }

        void BuildTree()
        {
            owner.Clear();
            rootFolder = new FolderNode { Name = srcName, IsRoot = true };
            FolderNode unknown = null;
            foreach (Rec r in found)
            {
                string[] seg = (r.Path ?? r.Name).TrimStart('\\').Split('\\');
                FolderNode cur = rootFolder;
                int start = 0;
                if (r.CleanPath == null)
                {
                    if (unknown == null) unknown = new FolderNode { Name = "Unknown location", Unknown = true, Parent = rootFolder };
                    cur = unknown;
                    if (seg.Length > 1 && seg[0].StartsWith("<")) start = 1;
                }
                for (int i = start; i < seg.Length - 1; i++)
                {
                    string name = seg[i];
                    bool del = name.EndsWith(DeletedMark);
                    if (del) name = name.Substring(0, name.Length - DeletedMark.Length);
                    cur = cur.Child(name, del);
                }
                cur.Files.Add(r);
                owner[r] = cur;
            }
            if (unknown != null) rootFolder.Children["￿"] = unknown;
            rootFolder.Count();

            tree.BeginUpdate();
            tree.Nodes.Clear();
            TreeNode root = MakeNode(rootFolder);
            tree.Nodes.Add(root);
            recycleFolder = null;
            if (recycled.Count > 0)
            {
                recycleFolder = new FolderNode { Name = "Recycle Bin", IsRoot = true };
                recycleFolder.Files.AddRange(recycled);
                foreach (Rec r in recycled) owner[r] = recycleFolder;
                recycleFolder.Count();
                TreeNode rb = MakeNode(recycleFolder);
                rb.ImageIndex = rb.SelectedImageIndex = IconRecycle;
                tree.Nodes.Add(rb);
            }
            root.Expand();
            tree.EndUpdate();
            tree.SelectedNode = root;
            RefreshList();
        }

        TreeNode MakeNode(FolderNode f)
        {
            string text = f.Deleted ? f.Name + "  (deleted)" : f.Name;
            var node = new TreeNode(text + "   " + f.Total.ToString("N0")) { Tag = f };
            if (f.IsRoot) node.ImageIndex = node.SelectedImageIndex = srcDrive != '\0' ? IconDrive : IconImage;
            else { node.ImageIndex = IconFolder; node.SelectedImageIndex = IconFolderOpen; }
            if (f.Deleted) node.ForeColor = DeletedColor;
            if (f.Unknown) node.ForeColor = Muted;
            if (f.Children.Count > 0) node.Nodes.Add(new TreeNode { Tag = Placeholder });   // filled in on expand
            return node;
        }

        static readonly object Placeholder = new object();

        void OnBeforeExpand(object sender, TreeViewCancelEventArgs e)
        {
            if (e.Node.Nodes.Count != 1 || e.Node.Nodes[0].Tag != Placeholder) return;
            var f = (FolderNode)e.Node.Tag;
            tree.BeginUpdate();
            e.Node.Nodes.Clear();
            var kids = new TreeNode[f.Children.Count];
            int i = 0;
            foreach (FolderNode c in f.Children.Values) kids[i++] = MakeNode(c);
            e.Node.Nodes.AddRange(kids);
            tree.EndUpdate();
        }

        FolderNode SelectedFolder()
        {
            return tree.SelectedNode == null ? null : tree.SelectedNode.Tag as FolderNode;
        }

        // ---- List ---------------------------------------------------------

        void RefreshList()
        {
            if (rootFolder == null) return;
            var rows = new List<Rec>();
            string q = searchBox.Text.Trim();
            if (q.Length > 0)
            {
                foreach (Rec r in found)
                    if (r.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) rows.Add(r);
                foreach (Rec r in recycled)
                    if (r.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) rows.Add(r);
            }
            else
            {
                FolderNode f = SelectedFolder() ?? rootFolder;
                if (subBtn.Checked) f.CollectFiles(rows); else rows.AddRange(f.Files);
            }
            rows = rows.FindAll(PassFilters);
            ShowRows(rows);
            if (found.Count > 0)
            {
                emptyLabel.Visible = rows.Count == 0;
                emptyLabel.Text = q.Length > 0 ? "No deleted file names contain \"" + q + "\"."
                    : "No deleted files directly in this folder. Pick a subfolder, or turn on Include subfolders.";
            }
        }

        void ShowRows(List<Rec> rows)
        {
            rows.Sort(CompareRows);
            shownRows = rows;
            filling = true;
            list.BeginUpdate();
            list.Items.Clear();
            int n = Math.Min(rows.Count, MaxRows);
            var items = new ListViewItem[n];
            for (int i = 0; i < n; i++) items[i] = MakeItem(rows[i]);
            list.Items.AddRange(items);
            itemOf.Clear();
            foreach (ListViewItem it in items) itemOf[(Rec)it.Tag] = it;
            list.EndUpdate();
            filling = false;
            UpdateStatus();
            StartProbe();
        }

        ListViewItem MakeItem(Rec r)
        {
            string ch;
            if (!chance.TryGetValue(r, out ch)) ch = Program.Chance(r);
            FolderNode f;
            string folder = r.RecycledFile != null ? Path.GetDirectoryName(r.Path) : owner.TryGetValue(r, out f) ? f.Display() : "";
            var item = new ListViewItem(r.Name, FileIcon(r.Name)) { Tag = r, Checked = checkedSet.Contains(r), UseItemStyleForSubItems = false };
            item.SubItems.Add(FormatSize(r.DataSize));
            item.SubItems.Add(r.Modified.HasValue ? r.Modified.Value.ToString("yyyy-MM-dd HH:mm") : "-");
            var chItem = item.SubItems.Add(ch);
            chItem.ForeColor = ch.StartsWith("High") || ch.StartsWith("In Recycle") ? Good : ch == "Partial" || ch == "Check after" || ch.StartsWith("Overwritten ") ? Warn : Muted;
            var fItem = item.SubItems.Add(folder);
            fItem.ForeColor = Muted;
            return item;
        }

        static int ChanceRank(string c)
        {
            if (c.StartsWith("High") || c.StartsWith("In Recycle")) return 0;
            if (c.StartsWith("Overwritten ")) return 1;
            if (c == "Partial" || c == "Check after") return 2;
            if (c == "Empty file") return 3;
            return 4;
        }

        int CompareRows(Rec a, Rec b)
        {
            int c;
            switch (sortCol)
            {
                case 0: c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); break;
                case 1: c = a.DataSize.CompareTo(b.DataSize); break;
                case 3:
                    string ca, cb;
                    chance.TryGetValue(a, out ca); chance.TryGetValue(b, out cb);
                    c = ChanceRank(ca ?? "").CompareTo(ChanceRank(cb ?? ""));
                    if (c == 0 && ca != cb) c = string.CompareOrdinal(ca, cb);
                    break;
                case 4: c = string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase); break;
                default: c = Nullable.Compare(a.Modified, b.Modified); break;
            }
            return sortDesc ? -c : c;
        }

        // The last column takes the remaining width, so no horizontal scroll bar appears
        void FitLastColumn()
        {
            if (list.Columns.Count < 5) return;
            // The name column takes what is left, the folder column grows only when there is room
            int others = list.Columns[1].Width + list.Columns[2].Width + list.Columns[3].Width;
            int free = list.ClientSize.Width - others - 2;
            int name = Math.Max(S(160), Math.Min(S(360), free - S(180)));
            list.Columns[0].Width = name;
            list.Columns[4].Width = Math.Max(S(120), free - name);
        }

        void OnColumnClick(object sender, ColumnClickEventArgs e)
        {
            if (e.Column == sortCol) sortDesc = !sortDesc;
            else { sortCol = e.Column; sortDesc = e.Column == 1 || e.Column == 2; }
            ShowRows(shownRows);
        }

        void OnItemChecked(object sender, ItemCheckedEventArgs e)
        {
            if (filling) return;
            var r = (Rec)e.Item.Tag;
            if (e.Item.Checked) checkedSet.Add(r); else checkedSet.Remove(r);
            UpdateStatus();
        }

        List<Rec> SelectedRows()
        {
            var sel = new List<Rec>();
            foreach (ListViewItem it in list.SelectedItems) sel.Add((Rec)it.Tag);
            return sel;
        }

        void SetChecked(List<Rec> rows, bool on)
        {
            foreach (Rec r in rows) if (on) checkedSet.Add(r); else checkedSet.Remove(r);
            RefreshChecks();
        }

        void RefreshChecks()
        {
            filling = true;
            list.BeginUpdate();
            foreach (ListViewItem it in list.Items) it.Checked = checkedSet.Contains((Rec)it.Tag);
            list.EndUpdate();
            filling = false;
            UpdateStatus();
        }

        void UpdateStatus()
        {
            if (countLabel == null) return;
            countLabel.Text = ntfs == null ? "Not scanned" : string.Format("{0}  ·  {1:N0} deleted files", ntfs.FsName, found.Count)
                + (recycled.Count > 0 ? string.Format("  ·  {0:N0} in Recycle Bin", recycled.Count) : "")
                + (shownRows.Count > MaxRows ? string.Format("  ·  first {0:N0} of {1:N0} shown, search to narrow", MaxRows, shownRows.Count) : "");
            long size = 0;
            foreach (Rec r in checkedSet) size += r.DataSize;
            selLabel.Text = checkedSet.Count == 0 ? "" : string.Format("{0:N0} selected ({1})", checkedSet.Count, FormatSize(size));
            recoverBtn.Text = checkedSet.Count == 0 ? "Recover selected" : string.Format("Recover selected ({0:N0})", checkedSet.Count);
            recoverBtn.Enabled = checkedSet.Count > 0 && !busy;
            string auto = null;
            if (outChosen == null)
            {
                var item = sourceBox.SelectedItem as SourceItem;
                char d = ntfs != null ? srcDrive : item != null ? item.Drive : '\0';
                auto = AutoOutRoot(d, size);
            }
            string full = outChosen ?? auto;
            outLabel.Text = "Save to: " + (full != null ? Compact(full, 48) + (outChosen == null ? "  (automatic)" : "") : "no other drive found - click to choose");
            outLabel.ToolTipText = (full ?? "") + "\nClick to choose where recovered files are saved";
        }

        // C:\Users\me\...\NtfsRecover-recovered, so a long path fits in the status bar
        static string Compact(string p, int max)
        {
            if (p.Length <= max) return p;
            int head = p.IndexOf('\\', 3);
            if (head < 0 || head > max / 2) head = 3;
            string tail = p.Substring(p.Length - (max - head - 4));
            int cut = tail.IndexOf('\\');
            if (cut > 0) tail = tail.Substring(cut);
            return p.Substring(0, head) + "\\..." + tail;
        }

        static string FormatSize(long n)
        {
            if (n < 1024) return n + " B";
            string[] u = { "KB", "MB", "GB", "TB" };
            double v = n;
            int i = -1;
            do { v /= 1024; i++; } while (v >= 1024 && i < u.Length - 1);
            return (v >= 100 ? v.ToString("0") : v.ToString("0.#")) + " " + u[i];
        }

        // ---- Output folder ------------------------------------------------

        static string Desktop() { return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory); }

        // Another drive with the most free space, so recovering does not overwrite the source.
        static string AutoOutRoot(char drive, long need)
        {
            if (drive == '\0') return Path.Combine(Desktop(), "NTFSRecover-recovered");
            DriveInfo best = null;
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || char.ToUpperInvariant(d.Name[0]) == drive) continue;
                    if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable && d.DriveType != DriveType.Network) continue;
                    if (d.AvailableFreeSpace < need + (16L << 20)) continue;
                    if (best == null || d.AvailableFreeSpace > best.AvailableFreeSpace) best = d;
                }
                catch { }
            }
            return best == null ? null : Path.Combine(best.RootDirectory.FullName, "NTFSRecover-recovered");
        }

        void ChooseOutput()
        {
            using (var dlg = new FolderBrowserDialog { Description = "Choose where recovered files are saved. A different drive than the one you recover from is safest.", ShowNewFolderButton = true })
            {
                if (outChosen != null) dlg.SelectedPath = outChosen;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string p = dlg.SelectedPath;
                if (!ConfirmSameDrive(p)) return;
                outChosen = p;
                UpdateStatus();
            }
        }

        bool ConfirmSameDrive(string path)
        {
            if (srcDrive == '\0' || path.Length < 2 || char.ToUpperInvariant(path[0]) != srcDrive) return true;
            return MessageBox.Show(this, "Saving to " + srcDrive + ": may overwrite deleted files.\nUse this folder anyway?",
                "Same drive", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        string ResolveOut(long need)
        {
            if (outChosen != null) return outChosen;
            string auto = AutoOutRoot(srcDrive, need);
            if (auto != null) return auto;
            DialogResult r = MessageBox.Show(this,
                "No other drive has room.\nSaving to " + srcDrive + ": may overwrite deleted files.\n\nYes: Desktop    No: choose a folder",
                "No other drive", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (r == DialogResult.Yes) return Path.Combine(Desktop(), "NTFSRecover-recovered");
            if (r == DialogResult.No) { ChooseOutput(); return outChosen; }
            return null;
        }

        static void OpenFolder(string dir)
        {
            try { Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
        }

        // ---- Recovery -----------------------------------------------------

        void Recover(List<Rec> targets)
        {
            if (busy || ntfs == null || targets.Count == 0) return;
            long need = 0;
            foreach (Rec r in targets) need += Math.Max(0, r.DataSize);
            string outRoot = ResolveOut(need);
            if (outRoot == null) return;
            if (outChosen == null && !ConfirmSameDrive(outRoot)) return;

            // Progress counts bytes, plus a fixed cost per file, so many small files are timed fairly too
            const long PerFile = 64 << 10;
            long total = need + PerFile * targets.Count;
            var results = new List<RecoverResult>();
            Volume vol = ntfs;
            RunBusy(targets.Count == 1 ? "Recovering 1 file" : string.Format("Recovering {0:N0} files", targets.Count), report =>
            {
                Directory.CreateDirectory(outRoot);
                long doneBytes = 0, inFile = 0;
                Volume.Written = n => { inFile += n; report(doneBytes + inFile, total); };
                try
                {
                    foreach (Rec r in targets)
                    {
                        var res = new RecoverResult { Rec = r };
                        string dest = null;
                        inFile = 0;
                        try
                        {
                            FolderNode f;
                            string rel = r.RecycledFile != null ? "Recycle Bin" : owner.TryGetValue(r, out f) ? f.RelPath() : "";
                            string dir = rel.Length == 0 ? outRoot : Path.Combine(outRoot, Program.SafeRelPath(rel));
                            Directory.CreateDirectory(dir);
                            dest = Program.UniqueFile(Path.Combine(dir, Program.SafeName(r.Name)));
                            string note = null;
                            if (r.RecycledFile != null)
                            {
                                File.Copy(r.RecycledFile, dest, false);
                                try { File.SetLastWriteTime(dest, File.GetLastWriteTime(r.RecycledFile)); } catch { }
                                res.Code = 2;
                            }
                            else lock (ioLock) res.Code = Program.Recover(vol, r, dest, out note);
                            res.Note = note;
                            if (res.Code > 0) res.Dest = dest;
                        }
                        catch (OperationCanceledException)
                        {
                            if (dest != null) { try { File.Delete(dest); } catch { } }   // never leave a half-written file
                            throw;
                        }
                        catch (Exception ex) { res.Code = -1; res.Note = ex.Message; }
                        lock (results) results.Add(res);
                        doneBytes += Math.Max(0, r.DataSize) + PerFile;
                        report(doneBytes, total);
                    }
                }
                finally { Volume.Written = null; }
            },
            () => FinishRecover(outRoot, results, targets.Count),
            null,
            () => FinishRecover(outRoot, results, targets.Count),
            "bytes");
        }

        void FinishRecover(string outRoot, List<RecoverResult> results, int planned)
        {
            string reportPath = null;
            if (results.Count > 0) { try { reportPath = Program.WriteReport(outRoot, results); } catch { } }
            if (selfRecoverDir != null) { WriteSelfTest(outRoot, results); return; }
            if (results.Count == 0)
            {
                MessageBox.Show(this, "Stopped. Nothing was recovered.", "NTFSRecover", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ShowResults(outRoot, results, reportPath, planned);
        }

        void ShowResults(string outRoot, List<RecoverResult> results, string reportPath, int planned)
        {
            int saved = 0, ok = 0;
            var lines = new List<string>();
            foreach (RecoverResult r in results)
            {
                if (r.Dest != null) saved++;
                if (r.Code == 2) ok++;
                else lines.Add((r.Code > 0 ? "Saved with a problem:  " : "Not saved:  ") + r.Rec.Name + "  -  " + r.Note);
            }
            bool canPutBack = srcDrive != '\0' && results.Exists(r => r.Dest != null && r.Rec.CleanPath != null);

            using (var dlg = new Form
            {
                Text = "Recovery finished",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                Font = Font,
                ClientSize = new Size(S(560), lines.Count > 0 ? S(360) : S(200)),
                Padding = new Padding(S(16))
            })
            {
                var head = new Label { Dock = DockStyle.Top, Height = S(30), Font = new Font(Font.FontFamily, 12f), Text = results.Count < planned
                    ? string.Format("Stopped: recovered {0:N0} of {1:N0} files", saved, planned)
                    : string.Format("Recovered {0:N0} of {1:N0} files", saved, results.Count) };
                var where = new LinkLabel { Dock = DockStyle.Top, Height = S(26), Text = outRoot };
                where.LinkClicked += delegate { OpenFolder(outRoot); };
                var hint = new Label { Dock = DockStyle.Top, Height = S(24), ForeColor = Muted, Text = "Open the files to check them." };
                var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = S(40), Padding = new Padding(0, S(8), 0, 0) };
                var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
                var open = new Button { Text = "Open folder", AutoSize = true };
                open.Click += delegate { OpenFolder(outRoot); dlg.Close(); };
                buttons.Controls.Add(close);
                buttons.Controls.Add(open);
                if (canPutBack)
                {
                    var back = new Button { Text = "Put back where they were", AutoSize = true };
                    back.Click += delegate { PutBack(results); dlg.Close(); };
                    buttons.Controls.Add(back);
                }
                dlg.CancelButton = close;
                dlg.AcceptButton = open;
                if (lines.Count > 0)
                {
                    var box = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = string.Join(Environment.NewLine, lines.ToArray()) };
                    dlg.Controls.Add(box);
                }
                dlg.Controls.Add(buttons);
                if (reportPath != null)
                {
                    var rep = new LinkLabel { Dock = DockStyle.Top, Height = S(26), Text = "Report: " + Path.GetFileName(reportPath) };
                    rep.LinkClicked += delegate { try { Process.Start(reportPath); } catch { } };
                    dlg.Controls.Add(rep);
                }
                dlg.Controls.Add(hint);
                dlg.Controls.Add(where);
                dlg.Controls.Add(head);
                dlg.ShowDialog(this);
            }
        }

        // Copies recovered files back to their original paths. Existing files are never replaced.
        void PutBack(List<RecoverResult> results)
        {
            int done = 0, skipped = 0;
            var errors = new List<string>();
            foreach (RecoverResult r in results)
            {
                if (r.Dest == null || r.Rec.CleanPath == null) continue;
                string target = srcDrive + ":" + r.Rec.CleanPath;
                try
                {
                    if (File.Exists(target)) { skipped++; continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(r.Dest, target, false);
                    try { File.SetLastWriteTime(target, File.GetLastWriteTime(r.Dest)); } catch { }
                    done++;
                }
                catch (Exception ex) { errors.Add(r.Rec.Name + ": " + ex.Message); }
            }
            string msg = string.Format("Put back {0:N0} file(s).", done);
            if (skipped > 0) msg += string.Format("\n{0:N0} already existed (left as is).", skipped);
            if (errors.Count > 0) msg += "\n\nFailed:\n" + string.Join("\n", errors.GetRange(0, Math.Min(5, errors.Count)).ToArray());
            MessageBox.Show(this, msg, "Put back", MessageBoxButtons.OK, errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }

        // ---- Deep scan ----------------------------------------------------

        void DeepScan() { DeepScan(false); }

        void DeepScan(bool test)
        {
            if (busy) return;
            if (ntfs == null) { MessageBox.Show(this, "Scan a drive first.", "Deep scan", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (!ntfs.HasBitmap) { MessageBox.Show(this, "Free space can't be read on this drive.", "Deep scan", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (!test && MessageBox.Show(this, "Search free space for photos, videos and documents?\nFile names are not recovered.",
                "Deep scan", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            string outRoot = ResolveOut(0);
            if (outRoot == null) return;
            string dir = Program.UniqueDir(Path.Combine(outRoot, "carved"));
            int count = 0;
            Volume vol = ntfs;
            long cs = vol.ClusterSize;
            RunBusy("Deep scan", report =>
            {
                Directory.CreateDirectory(dir);
                lock (ioLock) vol.Carve(dir, 256L << 20,
                    (lcn, ext, size, name) =>
                    {
                        int c = Interlocked.Increment(ref count);
                        Post(() => SetTaskExtra(c == 1 ? "1 file found" : c.ToString("N0") + " files found"));
                    },
                    (d, t) => report(d * cs, t * cs));
            },
            () => { if (test) { Log("DEEP-DONE " + count); Close(); } else DeepScanDone(dir, count, false); },
            null,
            () => { if (test) { Log("DEEP-STOPPED " + count); Close(); } else DeepScanDone(dir, count, true); },
            "bytes");
        }

        void DeepScanDone(string dir, int count, bool stopped)
        {
            if (count == 0)
            {
                try { Directory.Delete(dir); } catch { }
                MessageBox.Show(this, stopped ? "Stopped. Nothing found yet." : "Nothing found in free space.", "Deep scan", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string head = stopped ? string.Format("Stopped. Found {0:N0} file(s) so far.", count) : string.Format("Found {0:N0} file(s).", count);
            if (MessageBox.Show(this, head + "\n\nOpen the folder?", "Deep scan", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                OpenFolder(dir);
        }

        // ---- Previous versions --------------------------------------------

        void FindPrevious(string cleanPath)
        {
            if (busy || srcDrive == '\0') return;
            char drive = srcDrive;
            List<Shadows.Snapshot> snaps = null;
            var hits = new List<KeyValuePair<Shadows.Snapshot, List<Shadows.Entry>>>();
            bool isDir = false;
            RunBusy("Checking previous versions...", report =>
            {
                snaps = Shadows.List(drive);
                for (int i = 0; i < snaps.Count; i++)
                {
                    bool d;
                    List<Shadows.Entry> files = Shadows.Find(snaps[i], cleanPath, out d);
                    if (files.Count > 0) { hits.Add(new KeyValuePair<Shadows.Snapshot, List<Shadows.Entry>>(snaps[i], files)); isDir |= d; }
                    report(i + 1, snaps.Count);
                }
            },
            () =>
            {
                if (hits.Count == 0)
                {
                    MessageBox.Show(this, snaps.Count == 0
                        ? "No previous versions of " + drive + ":."
                        : string.Format("Not found in the {0} previous version(s).", snaps.Count, drive, cleanPath),
                        "Previous versions", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                int pick = PickSnapshot(hits, drive + ":" + cleanPath);
                if (pick < 0) return;
                CopyFromSnapshot(hits[pick].Key, hits[pick].Value, cleanPath, isDir);
            }, null, null, "snapshots");
        }

        int PickSnapshot(List<KeyValuePair<Shadows.Snapshot, List<Shadows.Entry>>> hits, string path)
        {
            using (var dlg = new Form
            {
                Text = "Previous versions",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                Font = Font,
                ClientSize = new Size(S(520), S(300)),
                Padding = new Padding(S(16))
            })
            {
                var head = new Label { Dock = DockStyle.Top, Height = S(44), Text = "Found in these snapshots of\n" + path };
                var box = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false };
                foreach (var h in hits)
                {
                    long size = 0;
                    foreach (Shadows.Entry e in h.Value) size += e.Size;
                    box.Items.Add(string.Format("{0:yyyy-MM-dd HH:mm}     {1:N0} file(s), {2}", h.Key.Created, h.Value.Count, FormatSize(size)));
                }
                box.SelectedIndex = 0;
                var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = S(40), Padding = new Padding(0, S(8), 0, 0) };
                var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
                var ok = new Button { Text = "Recover this version", AutoSize = true, DialogResult = DialogResult.OK };
                buttons.Controls.Add(cancel);
                buttons.Controls.Add(ok);
                box.DoubleClick += delegate { dlg.DialogResult = DialogResult.OK; };
                dlg.AcceptButton = ok;
                dlg.CancelButton = cancel;
                dlg.Controls.Add(box);
                dlg.Controls.Add(buttons);
                dlg.Controls.Add(head);
                return dlg.ShowDialog(this) == DialogResult.OK ? box.SelectedIndex : -1;
            }
        }

        void CopyFromSnapshot(Shadows.Snapshot snap, List<Shadows.Entry> files, string cleanPath, bool isDir)
        {
            long need = 0;
            foreach (Shadows.Entry e in files) need += e.Size;
            string outRoot = ResolveOut(need);
            if (outRoot == null) return;
            string leaf = cleanPath.Substring(cleanPath.LastIndexOf('\\') + 1);
            string baseDir = Path.Combine(outRoot, "Previous versions");
            var errors = new List<string>();
            int saved = 0;
            RunBusy("Copying from the snapshot...", report =>
            {
                if (isDir) baseDir = Program.UniqueDir(Path.Combine(baseDir, Program.SafeName(leaf)));
                Directory.CreateDirectory(baseDir);
                int i = 0;
                foreach (Shadows.Entry e in files)
                {
                    try
                    {
                        string dest = isDir ? Path.Combine(baseDir, Program.SafeRelPath(e.Rel)) : Path.Combine(baseDir, Program.SafeName(leaf));
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        dest = Program.UniqueFile(dest);
                        Shadows.CopyOut(e.Full, dest);
                        try { File.SetLastWriteTime(dest, e.Modified); } catch { }
                        saved++;
                    }
                    catch (Exception ex) { errors.Add(e.Rel + ": " + ex.Message); }
                    report(++i, files.Count);
                }
            },
            () =>
            {
                string msg = string.Format("Copied {0:N0} of {1:N0} file(s) from {2:yyyy-MM-dd HH:mm}.",
                    saved, files.Count, snap.Created, baseDir);
                if (errors.Count > 0) msg += "\n\nFailed:\n" + string.Join("\n", errors.GetRange(0, Math.Min(5, errors.Count)).ToArray());
                msg += "\n\nOpen the folder?";
                if (MessageBox.Show(this, msg, "Previous versions", MessageBoxButtons.YesNo, errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information) == DialogResult.Yes)
                    OpenFolder(baseDir);
            },
            null,
            () =>
            {
                if (saved > 0 && MessageBox.Show(this, string.Format("Stopped. Copied {0:N0} file(s).\n\nOpen the folder?", saved), "Previous versions",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    OpenFolder(baseDir);
            },
            "files");
        }

        // ---- Filters ------------------------------------------------------

        ToolStripComboBox MakeFilterBox(int width, params string[] items)
        {
            var box = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = width, FlatStyle = FlatStyle.System };
            box.Items.AddRange(items);
            box.SelectedIndex = 0;
            box.SelectedIndexChanged += delegate { if (!filling) RefreshList(); };
            return box;
        }

        static readonly string[] KindNames = { "", "photos", "videos", "audio", "documents", "archives", "other" };

        bool PassFilters(Rec r)
        {
            int t = timeBox.SelectedIndex;
            if (t > 0)
            {
                if (!r.Modified.HasValue) return false;
                DateTime limit = t == 1 ? DateTime.Today : DateTime.Now.AddDays(t == 2 ? -7 : t == 3 ? -30 : -365);
                if (r.Modified.Value < limit) return false;
            }
            if (typeBox.SelectedIndex > 0 && Program.KindOf(r.Name) != KindNames[typeBox.SelectedIndex]) return false;
            int z = sizeBox.SelectedIndex;
            if (z == 1 && r.DataSize >= 1L << 20) return false;
            if (z == 2 && r.DataSize < 1L << 20) return false;
            if (z == 3 && r.DataSize < 100L << 20) return false;
            if (okOnlyBtn.Checked)
            {
                string c;
                chance.TryGetValue(r, out c);
                c = c ?? "";
                if (!(c.StartsWith("High") || c.StartsWith("In Recycle") || c == "Check after" || c == "Partial")) return false;
            }
            return true;
        }

        // ---- Wiped-content check -----------------------------------------
        // Reads the first cluster of each file on screen in the background. On SSDs a deleted
        // file's clusters are often already zeroed by TRIM even though they look free.

        void StartProbe()
        {
            Volume vol = ntfs;
            if (vol == null) return;
            int gen = ++probeGen;
            var todo = new List<Rec>();
            lock (probed)
            {
                foreach (Rec r in shownRows)
                {
                    if (todo.Count >= MaxRows) break;
                    if (r.Resident || r.RecycledFile != null || r.Runs == null || probed.Contains(r)) continue;
                    string c;
                    chance.TryGetValue(r, out c);
                    if (c == null || !(c.StartsWith("High") || c.StartsWith("Overwritten ") || c == "Check after")) continue;
                    todo.Add(r);
                }
            }
            if (todo.Count == 0) return;
            var th = new Thread(() =>
            {
                foreach (Rec r in todo)
                {
                    if (gen != probeGen) return;
                    bool zero;
                    lock (ioLock)
                    {
                        if (gen != probeGen) return;
                        try { zero = vol.FirstClusterZero(r); } catch { return; }
                    }
                    lock (probed) probed.Add(r);
                    if (!zero) continue;
                    BeginInvoke((Action)(() =>
                    {
                        if (ntfs != vol) return;
                        chance[r] = "Zeroed";
                        ListViewItem it;
                        if (itemOf.TryGetValue(r, out it)) { it.SubItems[3].Text = "Zeroed"; it.SubItems[3].ForeColor = Muted; }
                    }));
                }
            });
            th.IsBackground = true;
            th.Priority = ThreadPriority.BelowNormal;
            th.Start();
        }

        // ---- Preview ------------------------------------------------------

        static readonly HashSet<string> ImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".ico" };
        static readonly HashSet<string> TextExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".csv", ".log", ".md", ".json", ".xml", ".html", ".htm", ".ini", ".cfg", ".conf", ".cs", ".js", ".ts", ".py", ".java",
            ".c", ".cpp", ".h", ".sql", ".bat", ".cmd", ".ps1", ".reg", ".yml", ".yaml", ".css", ".sh", ".srt", ".smi"
        };

        void BuildPreview(Control host)
        {
            var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(S(12)), BackColor = SystemColors.Window };
            previewTitle = new Label { Dock = DockStyle.Top, Height = S(26), Font = new Font(Font.FontFamily, 10.5f), AutoEllipsis = true };
            previewInfo = new Label { Dock = DockStyle.Top, Height = S(26), ForeColor = Muted, AutoEllipsis = true };
            previewPic = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Visible = false, BackColor = Color.FromArgb(246, 246, 246) };
            previewText = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                BorderStyle = BorderStyle.None, BackColor = SystemColors.Window, Font = new Font("Consolas", 9f), TabStop = false
            };
            panel.Controls.Add(previewPic);
            panel.Controls.Add(previewText);
            panel.Controls.Add(previewInfo);
            panel.Controls.Add(previewTitle);
            host.Controls.Add(panel);
            previewTimer = new System.Windows.Forms.Timer { Interval = 150 };
            previewTimer.Tick += delegate { ShowPreview(); };
            ClearPreview();
        }

        void ClearPreview()
        {
            previewGen++;
            previewTitle.Text = "Preview";
            previewInfo.Text = "Select a file to see its content before recovering it.";
            SetPreviewImage(null);
            previewText.Text = "";
            previewText.Visible = false;
        }

        void SetPreviewImage(Image img)
        {
            Image old = previewPic.Image;
            previewPic.Image = img;
            previewPic.Visible = img != null;
            previewText.Visible = img == null;
            if (old != null) old.Dispose();
        }

        void ShowPreview()
        {
            previewTimer.Stop();
            if (list.SelectedItems.Count != 1) { ClearPreview(); return; }
            var r = (Rec)list.SelectedItems[0].Tag;
            int gen = ++previewGen;
            string ch;
            chance.TryGetValue(r, out ch);
            previewTitle.Text = r.Name;
            previewInfo.Text = FormatSize(r.DataSize) + (r.Modified.HasValue ? "  ·  " + r.Modified.Value.ToString("yyyy-MM-dd HH:mm") : "") + (ch != null ? "  ·  " + ch : "");
            SetPreviewImage(null);
            previewText.Text = "Loading...";
            if (!r.HasData || (!r.Resident && r.Runs == null && r.RecycledFile == null)) { previewText.Text = "No data location is left for this file."; return; }
            if (r.Encrypted) { previewText.Text = "EFS-encrypted: the content can't be read without the owner's key."; return; }
            if (r.Compressed) { previewText.Text = "NTFS-compressed files can't be previewed or recovered yet."; return; }
            if (r.DataSize == 0) { previewText.Text = "Empty file."; return; }

            string ext = Path.GetExtension(r.Name);
            bool isImage = ImageExts.Contains(ext);
            if (isImage && r.DataSize > (40L << 20)) isImage = false;
            int max = isImage ? (int)r.DataSize : 64 << 10;
            Volume vol = ntfs;
            var th = new Thread(() =>
            {
                byte[] data = null;
                string text = null;
                Image img = null;
                try
                {
                    if (r.RecycledFile != null)
                    {
                        using (var fs = new FileStream(r.RecycledFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            data = new byte[(int)Math.Min(max, fs.Length)];
                            int got = 0;
                            while (got < data.Length) { int k = fs.Read(data, got, data.Length - got); if (k <= 0) break; got += k; }
                        }
                    }
                    else lock (ioLock) data = vol.ReadHead(r, max);
                }
                catch (Exception ex) { text = "Couldn't read the content: " + ex.Message; }
                if (data != null)
                {
                    bool allZero = true;
                    foreach (byte b in data) if (b != 0) { allZero = false; break; }
                    if (allZero) text = "The content is all zeros: it was already wiped (SSD TRIM) or overwritten.";
                    else if (isImage)
                    {
                        try
                        {
                            using (var ms = new MemoryStream(data))
                            using (Image raw = Image.FromStream(ms))
                                img = new Bitmap(raw);
                        }
                        catch { text = "This picture can't be shown: parts of it are probably overwritten.\r\n\r\n" + Hex(data, 512); }
                    }
                    else if (TextExts.Contains(ext)) text = DecodeText(data) + (r.DataSize > data.Length ? "\r\n\r\n... (first 64 KB shown)" : "");
                    else text = "No preview for this file type.\r\nThe first bytes are:\r\n\r\n" + Hex(data, 1024);
                }
                BeginInvoke((Action)(() =>
                {
                    if (gen != previewGen) { if (img != null) img.Dispose(); return; }
                    if (img != null) SetPreviewImage(img);
                    else { SetPreviewImage(null); previewText.Text = text ?? ""; }
                }));
            });
            th.IsBackground = true;
            th.Start();
        }

        static string DecodeText(byte[] d)
        {
            string s;
            if (d.Length >= 2 && d[0] == 0xFF && d[1] == 0xFE) s = Encoding.Unicode.GetString(d, 2, d.Length - 2);
            else if (d.Length >= 2 && d[0] == 0xFE && d[1] == 0xFF) s = Encoding.BigEndianUnicode.GetString(d, 2, d.Length - 2);
            else
            {
                try { s = new UTF8Encoding(false, true).GetString(d); }
                catch (DecoderFallbackException) { s = Encoding.Default.GetString(d); }   // e.g. CP949 for Korean
                if (s.Length > 0 && s[0] == '﻿') s = s.Substring(1);
            }
            s = s.Replace('\0', ' ').Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
            return s;
        }

        static string Hex(byte[] d, int max)
        {
            var sb = new StringBuilder();
            int n = Math.Min(d.Length, max);
            for (int i = 0; i < n; i += 8)
            {
                sb.Append(i.ToString("X6")).Append("  ");
                for (int k = 0; k < 8; k++) sb.Append(i + k < n ? d[i + k].ToString("X2") + " " : "   ");
                sb.Append(' ');
                for (int k = 0; k < 8 && i + k < n; k++) { byte b = d[i + k]; sb.Append(b >= 32 && b < 127 ? (char)b : '.'); }
                sb.Append("\r\n");
            }
            return sb.ToString();
        }

        // ---- Files: images and saved scans --------------------------------

        void OpenImageDialog()
        {
            if (busy) return;
            using (var dlg = new OpenFileDialog { Title = "Open a drive image", Filter = "Disk images (*.img;*.dd;*.raw;*.bin)|*.img;*.dd;*.raw;*.bin|All files (*.*)|*.*" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (!Program.LooksLikeVolumeImage(dlg.FileName))
                {
                    MessageBox.Show(this, "Not an NTFS, FAT32 or exFAT image.", "NTFSRecover", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                AddImage(dlg.FileName);
                StartScan();
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHSTOCKICONINFO
        {
            public uint cbSize;
            public IntPtr hIcon;
            public int iSysImageIndex, iIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szPath;
        }
        [DllImport("shell32.dll")]
        static extern int SHGetStockIconInfo(uint id, uint flags, ref SHSTOCKICONINFO info);

        Icon StockIcon(uint id)
        {
            try
            {
                var info = new SHSTOCKICONINFO { cbSize = (uint)Marshal.SizeOf(typeof(SHSTOCKICONINFO)) };
                if (SHGetStockIconInfo(id, 0x101, ref info) != 0 || info.hIcon == IntPtr.Zero) return null;   // SHGSI_ICON | SHGSI_SMALLICON
                Icon icon = (Icon)Icon.FromHandle(info.hIcon).Clone();
                DestroyIcon(info.hIcon);
                return icon;
            }
            catch { return null; }
        }

        // Copies the whole drive into an image file, so recovery can work from a frozen copy.
        void CreateImage()
        {
            if (busy) return;
            var item = sourceBox.SelectedItem as SourceItem;
            if (item == null || item.Drive == '\0') { MessageBox.Show(this, "Pick a drive first.", "Create disk image", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (!Program.IsAdmin())
            {
                if (MessageBox.Show(this, "Copying a drive needs administrator rights.\nRestart as administrator?", "Create disk image", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    RestartAsAdmin("");
                return;
            }
            string auto = AutoOutRoot(item.Drive, 0);
            using (var dlg = new SaveFileDialog
            {
                Title = "Save the image of drive " + item.Drive + ": to",
                Filter = "Disk image (*.img)|*.img",
                FileName = item.Drive + "-drive-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".img",
                InitialDirectory = auto != null ? Path.GetPathRoot(auto) : ""
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string path = dlg.FileName;
                if (char.ToUpperInvariant(path[0]) == item.Drive)
                {
                    MessageBox.Show(this, "Save the image on a drive other than " + item.Drive + ":.", "Create disk image", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (File.Exists(path)) { try { File.Delete(path); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Create disk image"); return; } }
                srcDriveForError = item.Drive;
                RunBusy("Copying drive " + item.Drive + ":", report =>
                {
                    using (var s = new VolumeSource(item.Drive))
                    {
                        Volume v = Volume.Open(s);
                        var di = new DriveInfo(Path.GetPathRoot(path));
                        if (di.IsReady && di.AvailableFreeSpace < v.TotalBytes)
                            throw new IOException(string.Format("Not enough space: the image needs {0}, {1} has {2} free.", FormatSize(v.TotalBytes), di.Name, FormatSize(di.AvailableFreeSpace)));
                        v.SaveImage(path, report);
                    }
                },
                () =>
                {
                    if (MessageBox.Show(this, "Image saved.\nScan it now?",
                        "Create disk image", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    {
                        AddImage(path);
                        StartScan();
                    }
                },
                () => { try { File.Delete(path); } catch { } }, null, "bytes");
            }
        }

        void SaveScan()
        {
            if (busy || ntfs == null) { MessageBox.Show(this, "Scan a drive first.", "Save scan results", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            var item = lastSource as SourceItem;
            using (var dlg = new SaveFileDialog { Title = "Save scan results", Filter = "NTFSRecover scan (*.nrscan)|*.nrscan", FileName = (srcDrive != '\0' ? srcDrive + "-drive" : Path.GetFileNameWithoutExtension(srcName)) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".nrscan" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    string hash;
                    lock (ioLock) hash = ScanFile.BootHash(src);
                    ScanFile.Save(dlg.FileName, srcDrive, item != null ? item.ImagePath : null, hash, found);
                    MessageBox.Show(this, string.Format("Saved {0:N0} entries.", found.Count), "Save scan results", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "Save scan results", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
        }

        void OpenScan()
        {
            if (busy) return;
            using (var dlg = new OpenFileDialog { Title = "Open scan results", Filter = "NTFSRecover scan (*.nrscan)|*.nrscan|All files (*.*)|*.*" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                OpenScanFile(dlg.FileName);
            }
        }

        void OpenScanFile(string file)
        {
            char drive;
            string image;
            try { ScanFile.ReadHeader(file, out drive, out image); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Open scan results", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
            if (drive != '\0')
            {
                SourceItem match = null;
                foreach (object o in sourceBox.Items) if (((SourceItem)o).Drive == drive) match = (SourceItem)o;
                if (match == null) { MessageBox.Show(this, "Drive " + drive + ": isn't connected.", "Open scan results", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                sourceBox.SelectedItem = match;
            }
            else
            {
                if (!File.Exists(image)) { MessageBox.Show(this, "Image not found:\n" + image, "Open scan results", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                AddImage(image);
            }
            StartScan(file);
        }

        // ---- Test hooks ---------------------------------------------------

        void AfterScanForTests()
        {
            if (autoDeep) { autoDeep = false; Log("SCAN-END"); DeepScan(true); return; }
            if (saveScanTo != null)
            {
                string hash;
                lock (ioLock) hash = ScanFile.BootHash(src);
                var it = lastSource as SourceItem;
                ScanFile.Save(saveScanTo, srcDrive, it != null ? it.ImagePath : null, hash, found);
                saveScanTo = null;
            }
            if (selectName != null)
            {
                TreeNode n = FindNode(tree.Nodes, selectName);
                if (n != null) { n.EnsureVisible(); tree.SelectedNode = n; }
            }
            if (selfRecoverDir != null)
            {
                outChosen = selfRecoverDir;
                Recover(new List<Rec>(found));
                return;
            }
            if (snapPath != null)
            {
                foreach (ListViewItem it in list.Items) if (it.Index < 2) it.Checked = true;
                if (selectRow >= 0 && selectRow < list.Items.Count) { list.Items[selectRow].Selected = true; list.Items[selectRow].Focused = true; ShowPreview(); }
                var t = new System.Windows.Forms.Timer { Interval = 400 };
                t.Tick += delegate
                {
                    t.Stop();
                    TopMost = true;
                    Activate();
                    Application.DoEvents();
                    Rectangle b = Bounds;
                    using (var bmp = new Bitmap(b.Width, b.Height))
                    {
                        using (Graphics g = Graphics.FromImage(bmp)) g.CopyFromScreen(b.Location, Point.Empty, b.Size);
                        bmp.Save(snapPath, System.Drawing.Imaging.ImageFormat.Png);
                    }
                    Close();
                };
                t.Start();
            }
        }

        static TreeNode FindNode(TreeNodeCollection nodes, string name)
        {
            foreach (TreeNode n in nodes)
            {
                var f = n.Tag as FolderNode;
                if (f != null && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return n;
                if (f != null && f.Children.Count > 0) n.Expand();
                TreeNode c = FindNode(n.Nodes, name);
                if (c != null) return c;
            }
            return null;
        }

        void WriteSelfTest(string outRoot, List<RecoverResult> results)
        {
            var lines = new List<string>();
            foreach (RecoverResult r in results)
                lines.Add(string.Format("{0}\t{1}\t{2}\t{3}", r.Code, r.Rec.Name, r.Dest == null ? "-" : r.Dest.Substring(outRoot.Length).TrimStart('\\'), r.Note));
            File.WriteAllLines(Path.Combine(outRoot, "selftest.txt"), lines.ToArray());
            Close();
        }
    }
}
