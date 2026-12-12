using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

internal static class DeepCleaner
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly RegistryView[] Views = Environment.Is64BitOperatingSystem
        ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
        : new[] { RegistryView.Registry32 };
    private static readonly RegistryHive[] Hives = { RegistryHive.CurrentUser, RegistryHive.LocalMachine };

    private sealed class App
    {
        public string Name, Publisher, Version, Location, Command, Id;
        public bool Msi;
    }

    private sealed class Leftover
    {
        public string Path;
        public RegistryHive Hive;
        public RegistryView View;
        public bool IsRegistry;
        public long Bytes;
        public string Display
        {
            get { return IsRegistry ? HiveName(Hive) + "\\" + Path + " (" + View + ")" : Path; }
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--check")
        {
            try { RunChecks(); return 0; } catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new CleanerWindow());
        return 0;
    }

    private static List<App> ReadApps()
    {
        var apps = new List<App>();
        foreach (var hive in Hives)
        foreach (var view in Views)
        using (var root = RegistryKey.OpenBaseKey(hive, view))
        using (var uninstall = OpenReadable(root, UninstallKey))
        {
            if (uninstall == null) continue;
            foreach (var id in uninstall.GetSubKeyNames())
            using (var key = OpenReadable(uninstall, id))
            {
                if (key == null || Equals(key.GetValue("SystemComponent"), 1)) continue;
                var name = key.GetValue("DisplayName") as string;
                var command = key.GetValue("UninstallString") as string;
                if (String.IsNullOrWhiteSpace(name) || String.IsNullOrWhiteSpace(command)) continue;
                apps.Add(new App {
                    Name = name.Trim(), Publisher = key.GetValue("Publisher") as string,
                    Version = key.GetValue("DisplayVersion") as string,
                    Location = key.GetValue("InstallLocation") as string, Command = command.Trim(),
                    Id = id, Msi = Equals(key.GetValue("WindowsInstaller"), 1)
                });
            }
        }
        return apps.GroupBy(a => new { a.Name, a.Command, a.Location }).Select(g => g.First())
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static RegistryKey OpenReadable(RegistryKey root, string path)
    {
        try { return root.OpenSubKey(path); }
        catch (System.Security.SecurityException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static ProcessStartInfo UninstallInfo(App app)
    {
        Guid productCode;
        if (app.Msi && Guid.TryParseExact(app.Id, "B", out productCode))
            return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                "/x " + productCode.ToString("B")) { UseShellExecute = true };

        var match = Regex.Match(app.Command, "^(\"[^\"]+\\.exe\"|.+?\\.exe)(?:\\s+(.*))?$",
            RegexOptions.IgnoreCase);
        if (!match.Success)
            throw new InvalidOperationException("Open Windows Settings to uninstall this program. You can still scan it here.");
        string exe = Environment.ExpandEnvironmentVariables(match.Groups[1].Value.Trim('"'));
        if (!Regex.IsMatch(exe, @"^[A-Za-z]:[\\/]") || !File.Exists(exe))
            throw new InvalidOperationException("The registered uninstaller is missing or uses an unsupported path.");
        return new ProcessStartInfo(exe, match.Groups[2].Value) {
            UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)
        };
    }

    private static string HiveName(RegistryHive hive)
    {
        return hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM";
    }

    private static bool Same(string left, string right)
    {
        return String.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SafeName(string value)
    {
        return !String.IsNullOrWhiteSpace(value) && value.Length >= 3 &&
            value == value.Trim().TrimEnd('.') && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            !new[] { "Microsoft", "Windows", "Common Files", "WindowsApps", "Packages",
                "Application Data", "Programs", "Temp", "Local", "LocalLow", "Roaming",
                "Program Files", "Program Files (x86)", "ProgramData", "Classes", "Policies",
                "WOW6432Node", "RegisteredApplications", "Clients" }.Any(name => Same(name, value));
    }

    private static bool IsBelow(string candidate, string root)
    {
        return candidate.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static long FolderBytes(string folder)
    {
        for (var parent = new DirectoryInfo(folder); parent != null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("This path contains a symbolic link or junction.");

        long bytes = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(folder));
        while (pending.Count > 0)
        {
            foreach (var entry in pending.Pop().EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("This folder contains a symbolic link or junction.");
                var directory = entry as DirectoryInfo;
                if (directory != null) pending.Push(directory);
                else bytes += ((FileInfo)entry).Length;
            }
        }
        return bytes;
    }

    private static List<Leftover> FindLeftovers(App app, string verificationRoot = null)
    {
        var result = new List<Leftover>();
        if (!SafeName(app.Name)) return result;
        var roots = new[] {
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData
        }.Select(folder => Environment.GetFolderPath(folder))
            .Where(path => !String.IsNullOrEmpty(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!String.IsNullOrEmpty(local)) roots.Add(Path.Combine(local, "Programs"));
        if (verificationRoot != null) roots = new List<string> { verificationRoot };

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            candidates.Add(Path.Combine(root, app.Name));
            if (SafeName(app.Publisher) && !Same(app.Name, app.Publisher))
                candidates.Add(Path.Combine(root, app.Publisher, app.Name));
        }

        try
        {
            if (!String.IsNullOrWhiteSpace(app.Location))
            {
                string location = Path.GetFullPath(Environment.ExpandEnvironmentVariables(
                    app.Location.Trim().Trim('"'))).TrimEnd('\\');
                if (Same(Path.GetFileName(location), app.Name) && roots.Any(root =>
                    Same(root, Path.GetDirectoryName(location)) ||
                    (SafeName(Path.GetFileName(Path.GetDirectoryName(location))) &&
                     Same(root, Path.GetDirectoryName(Path.GetDirectoryName(location))))))
                    candidates.Add(location);
            }
        }
        catch (ArgumentException) { }
        catch (NotSupportedException) { }

        foreach (var folder in candidates.OrderBy(path => path))
        {
            try
            {
                if (!Directory.Exists(folder) || !roots.Any(root => IsBelow(folder, root))) continue;
                result.Add(new Leftover { Path = folder, Bytes = FolderBytes(folder) });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        if (verificationRoot != null) return result;

        var registryPaths = new List<string> { @"SOFTWARE\" + app.Name };
        if (SafeName(app.Publisher) && !Same(app.Name, app.Publisher))
            registryPaths.Add(@"SOFTWARE\" + app.Publisher + "\\" + app.Name);
        foreach (var hive in Hives)
        foreach (var view in hive == RegistryHive.CurrentUser ? Views.Take(1) : Views.AsEnumerable())
        using (var root = RegistryKey.OpenBaseKey(hive, view))
        foreach (var path in registryPaths)
        {
            try
            {
                using (var key = root.OpenSubKey(path))
                    if (key != null) result.Add(new Leftover {
                        IsRegistry = true, Path = path, Hive = hive, View = view
                    });
            }
            catch (System.Security.SecurityException) { }
            catch (UnauthorizedAccessException) { }
        }
        return result;
    }

    private static string BackupRegistry(Leftover item)
    {
        string folder = RegistryBackupFolder();
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".reg");
        using (var process = Process.Start(new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "reg.exe"),
            "export \"" + HiveName(item.Hive) + "\\" + item.Path + "\" \"" + file + "\" /reg:" +
            (item.View == RegistryView.Registry64 ? "64" : "32")) {
                UseShellExecute = false, CreateNoWindow = true
            }))
        {
            process.WaitForExit();
            if (process.ExitCode != 0 || !File.Exists(file) || new FileInfo(file).Length == 0)
                throw new IOException("Registry backup failed.");
        }
        return file;
    }

    private static void Remove(Leftover item)
    {
        if (item.IsRegistry)
        {
            using (var root = RegistryKey.OpenBaseKey(item.Hive, item.View))
            using (var writable = root.OpenSubKey(item.Path, true))
            {
                if (writable == null) return;
                BackupRegistry(item);
                root.DeleteSubKeyTree(item.Path, false);
            }
            return;
        }
        if (!Directory.Exists(item.Path)) return;
        FolderBytes(item.Path);
        FileSystem.DeleteDirectory(item.Path, UIOption.AllDialogs,
            RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1073741824L) return (bytes / 1073741824d).ToString("0.##") + " GB";
        if (bytes >= 1048576) return (bytes / 1048576d).ToString("0.##") + " MB";
        if (bytes >= 1024) return (bytes / 1024d).ToString("0.##") + " KB";
        return bytes + " B";
    }

    private static string RegistryBackupFolder()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Deep Cleaner", "Registry Backups");
    }

    private sealed class CleanerWindow : Form
    {
        private static readonly Color Canvas = Color.FromArgb(239, 243, 249);
        private static readonly Color Ink = Color.FromArgb(17, 32, 52);
        private static readonly Color Muted = Color.FromArgb(72, 88, 111);
        private static readonly Color Accent = Color.FromArgb(0, 99, 153);
        private readonly TextBox search = new TextBox();
        private readonly ListView apps = MakeList("Application", "Publisher", "Version");
        private readonly ListView results = MakeList("Path or registry key", "Type", "Size");
        private readonly Label status = Caption("");
        private readonly Label appCount = Caption("0");
        private readonly Label scanSize = Caption("—");
        private readonly Label selectedSize = Caption("0 B");
        private readonly Label resultTitle = Caption("Leftovers");
        private readonly Button refresh = MakeButton("Refresh");
        private readonly Button uninstall = MakeButton("Uninstall and scan", true);
        private readonly Button scan = MakeButton("Scan leftovers");
        private readonly Button preview = MakeButton("Preview only");
        private readonly Button removedApp = MakeButton("Find removed app");
        private readonly Button clean = MakeButton("Remove selected", true);
        private readonly Button inspect = MakeButton("Open folder");
        private readonly Button copy = MakeButton("Copy path");
        private readonly Button report = MakeButton("Export report");
        private readonly Button backups = MakeButton("Registry backups");
        private readonly ProgressBar progress = new ProgressBar { Visible = false, Dock = DockStyle.Fill };
        private List<App> installed = new List<App>();
        private string scannedName;
        private bool busy, previewOnly;

        internal CleanerWindow()
        {
            Text = "Deep Cleaner";
            MinimumSize = new Size(900, 690);
            Size = new Size(1170, 860);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 10);
            BackColor = Canvas;
            ForeColor = Ink;
            AutoScaleMode = AutoScaleMode.Dpi;

            var layout = new TableLayoutPanel {
                Dock = DockStyle.Fill, Padding = new Padding(24, 18, 24, 10),
                ColumnCount = 1, RowCount = 7
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var height in new[] { 86, 69, 0, 0, 6, 30, 2 })
                layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 50) :
                    new RowStyle(SizeType.Absolute, height));
            Controls.Add(layout);

            var header = new TableLayoutPanel {
                Dock = DockStyle.Fill, BackColor = Ink, ColumnCount = 2, RowCount = 2,
                Padding = new Padding(17, 4, 12, 4)
            };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
            header.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
            var title = Caption("Deep Cleaner", 24);
            title.ForeColor = Color.White;
            var subtitle = Caption("Uninstall desktop apps and review leftover files and registry keys.");
            subtitle.ForeColor = Color.FromArgb(196, 219, 239);
            header.Controls.Add(title, 0, 0);
            header.Controls.Add(subtitle, 0, 1);
            header.Controls.Add(backups, 1, 0);
            header.SetRowSpan(backups, 2);
            backups.Anchor = AnchorStyles.Right;
            layout.Controls.Add(header, 0, 0);

            var metrics = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
            for (int i = 0; i < 3; i++) metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
            metrics.Controls.Add(Metric("Apps shown", appCount), 0, 0);
            metrics.Controls.Add(Metric("Space in scan", scanSize), 1, 0);
            metrics.Controls.Add(Metric("Space selected", selectedSize), 2, 0);
            layout.Controls.Add(metrics, 0, 1);

            var inventory = Section(32, 36);
            var filters = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
            filters.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            filters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            filters.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            filters.Controls.Add(new Label {
                Text = "Search", AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Muted,
                Margin = new Padding(0, 0, 9, 0)
            }, 0, 0);
            search.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            search.AccessibleName = "Find an app by name or publisher";
            search.Margin = new Padding(0, 0, 8, 0);
            filters.Controls.Add(search, 1, 0);
            refresh.Anchor = AnchorStyles.Right;
            filters.Controls.Add(refresh, 2, 0);
            inventory.Controls.Add(Caption("Installed desktop apps", 12), 0, 0);
            inventory.Controls.Add(filters, 0, 1);
            inventory.Controls.Add(apps, 0, 2);
            inventory.Controls.Add(Buttons(uninstall, scan, preview, removedApp), 0, 3);
            layout.Controls.Add(inventory, 0, 2);

            var review = Section(32, 23);
            resultTitle.Font = new Font("Segoe UI Semibold", 12);
            resultTitle.AutoEllipsis = true;
            review.Controls.Add(resultTitle, 0, 0);
            review.Controls.Add(Caption("Check the items you want to remove. Registry keys are backed up first."), 0, 1);
            review.Controls.Add(results, 0, 2);
            review.Controls.Add(Buttons(clean, inspect, copy, report), 0, 3);
            layout.Controls.Add(review, 0, 3);

            status.ForeColor = Muted;
            status.AutoEllipsis = true;
            status.AccessibleName = "Operation status";

            progress.Style = ProgressBarStyle.Marquee;
            progress.MarqueeAnimationSpeed = 30;
            layout.Controls.Add(progress, 0, 4);
            layout.Controls.Add(status, 0, 5);

            apps.AccessibleName = "Installed desktop apps";
            results.AccessibleName = "Possible leftover files and registry entries";
            results.CheckBoxes = true;
            refresh.Click += async (s, e) => await RefreshApps();
            search.TextChanged += (s, e) => PopulateApps();
            apps.SelectedIndexChanged += (s, e) => UpdateButtons();
            results.SelectedIndexChanged += (s, e) => UpdateButtons();
            results.ItemCheck += (s, e) => { if (previewOnly) e.NewValue = CheckState.Unchecked; };
            results.ItemChecked += (s, e) => UpdateReview();
            results.DoubleClick += (s, e) => { if (inspect.Enabled) OpenResult(); };
            scan.Click += async (s, e) => await Scan(false);
            preview.Click += async (s, e) => await Scan(false, readOnly: true);
            uninstall.Click += async (s, e) => await Scan(true);
            removedApp.Click += async (s, e) => await ScanRemoved();
            clean.Click += async (s, e) => await Clean();
            inspect.Click += (s, e) => OpenResult();
            copy.Click += (s, e) => TryAction(() => Clipboard.SetText(SelectedResult.Display));
            report.Click += (s, e) => TryAction(ExportReport);
            backups.Click += (s, e) => TryAction(() => OpenFolder(RegistryBackupFolder()));
            Shown += async (s, e) => await RefreshApps();
            UpdateButtons();
        }

        private static TableLayoutPanel Section(int headingHeight, int toolsHeight)
        {
            var section = new TableLayoutPanel {
                Dock = DockStyle.Fill, BackColor = Color.White, ColumnCount = 1, RowCount = 4,
                Padding = new Padding(12, 4, 12, 3)
            };
            section.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            section.RowStyles.Add(new RowStyle(SizeType.Absolute, headingHeight));
            section.RowStyles.Add(new RowStyle(SizeType.Absolute, toolsHeight));
            section.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            section.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
            return section;
        }

        private static Control Metric(string label, Label value)
        {
            var tile = new TableLayoutPanel {
                Dock = DockStyle.Fill, BackColor = Color.White, ColumnCount = 1, RowCount = 2,
                Padding = new Padding(11, 0, 8, 0)
            };
            tile.RowStyles.Add(new RowStyle(SizeType.Percent, 43));
            tile.RowStyles.Add(new RowStyle(SizeType.Percent, 57));
            var heading = Caption(label);
            heading.ForeColor = Muted;
            value.Font = new Font("Segoe UI Semibold", 15);
            tile.Controls.Add(heading, 0, 0);
            tile.Controls.Add(value, 0, 1);
            return tile;
        }

        private static Label Caption(string text, int fontSize = 0)
        {
            var label = new Label { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
            if (fontSize > 0) label.Font = new Font("Segoe UI Semibold", fontSize);
            return label;
        }

        private static Button MakeButton(string text, bool primary = false)
        {
            var button = new Button {
                Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, Height = 31,
                BackColor = primary ? Accent : Color.FromArgb(230, 238, 248),
                ForeColor = primary ? Color.White : Ink,
                Padding = new Padding(8, 0, 8, 0),
                Margin = new Padding(0, 2, 7, 2)
            };
            button.FlatAppearance.BorderSize = 0;
            button.EnabledChanged += (s, e) => button.BackColor = button.Enabled && primary
                ? Accent : Color.FromArgb(230, 238, 248);
            return button;
        }

        private static Control Buttons(params Button[] buttons)
        {
            var row = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
            row.Padding = new Padding(0, 3, 0, 0);
            foreach (var button in buttons) row.Controls.Add(button);
            return row;
        }

        private static ListView MakeList(params string[] columns)
        {
            var list = new ListView {
                View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true,
                MultiSelect = false, HideSelection = false, ShowItemToolTips = true,
                BorderStyle = BorderStyle.FixedSingle, ForeColor = Ink
            };
            foreach (var column in columns) list.Columns.Add(column);
            list.Resize += (s, e) => {
                var width = Math.Max(300, list.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 5);
                list.Columns[0].Width = width * 66 / 100;
                list.Columns[1].Width = width * 21 / 100;
                list.Columns[2].Width = width * 13 / 100;
            };
            return list;
        }
        private App SelectedApp
        {
            get { return apps.SelectedItems.Count == 1 ? (App)apps.SelectedItems[0].Tag : null; }
        }

        private Leftover SelectedResult
        {
            get { return results.SelectedItems.Count == 1 ? (Leftover)results.SelectedItems[0].Tag : null; }
        }

        private void UpdateButtons()
        {
            refresh.Enabled = search.Enabled = apps.Enabled = results.Enabled = !busy;
            preview.Enabled = scan.Enabled = uninstall.Enabled = !busy && SelectedApp != null;
            removedApp.Enabled = backups.Enabled = !busy;
            progress.Visible = busy;
            UpdateReview();
        }

        private void UpdateReview()
        {
            var marked = results.CheckedItems.Cast<ListViewItem>().Select(row => (Leftover)row.Tag).ToArray();
            var focused = SelectedResult;
            clean.Enabled = !busy && !previewOnly && marked.Length > 0;
            inspect.Enabled = !busy && focused != null && !focused.IsRegistry;
            copy.Enabled = !busy && focused != null;
            report.Enabled = !busy && scannedName != null;
            selectedSize.Text = FormatBytes(marked.Sum(item => item.Bytes));
            clean.Text = marked.Length > 0 ? "Remove selected (" + marked.Length + ")" : "Remove selected";
            scanSize.Text = scannedName == null ? "—" :
                FormatBytes(results.Items.Cast<ListViewItem>().Sum(row => ((Leftover)row.Tag).Bytes));
        }

        private void TryAction(Action action)
        {
            try { action(); }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static void OpenFolder(string folder)
        {
            if (!Directory.Exists(folder)) throw new IOException("This folder does not exist yet or is inaccessible.");
            using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })) { }
        }

        private void OpenResult()
        {
            var focused = SelectedResult;
            if (focused != null && !focused.IsRegistry) TryAction(() => OpenFolder(focused.Path));
        }

        private void ExportReport()
        {
            using (var destination = new SaveFileDialog {
                Title = "Export scan report",
                Filter = "Text report (*.txt)|*.txt", FileName = "Deep Cleaner scan.txt", AddExtension = true
            })
            {
                if (destination.ShowDialog(this) != DialogResult.OK) return;
                var lines = new List<string> {
                    "Deep Cleaner scan report", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm zzz"),
                    "Application: " + scannedName, "Mode: " + (previewOnly ? "Preview" : "Cleanup review"),
                    "Items shown: " + results.Items.Count, "Folder size: " + scanSize.Text, ""
                };
                foreach (ListViewItem row in results.Items)
                {
                    var item = (Leftover)row.Tag;
                    lines.Add((row.Checked ? "[x] " : "[ ] ") +
                        (item.IsRegistry ? "Registry | " : FormatBytes(item.Bytes) + " | ") + item.Display);
                }
                File.WriteAllLines(destination.FileName, lines, System.Text.Encoding.UTF8);
                status.Text = "Scan report saved.";
            }
        }
        private void PopulateApps()
        {
            string filter = search.Text.Trim();
            apps.BeginUpdate();
            try
            {
                apps.Items.Clear();
                foreach (var app in installed)
                {
                    if (app.Name.IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                        (app.Publisher ?? "").IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                    apps.Items.Add(new ListViewItem(new[] { app.Name, app.Publisher ?? "", app.Version ?? "" }) {
                        Tag = app
                    });
                }
            }
            finally { apps.EndUpdate(); }
            appCount.Text = apps.Items.Count.ToString();
            if (scannedName == null) status.Text = "Select an app to scan or uninstall.";
            UpdateButtons();
        }

        private async Task Run(string message, Func<Task> operation)
        {
            busy = true;
            status.Text = message;
            UpdateButtons();
            try { await operation(); }
            catch (Exception error)
            {
                status.Text = error.Message;
                MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                busy = false;
                UpdateButtons();
            }
        }

        private async Task RefreshApps()
        {
            await Run("Reading installed apps…", async () => {
                installed = await Task.Run(() => ReadApps());
                PopulateApps();
            });
        }

        private async Task ScanRemoved()
        {
            string name = Microsoft.VisualBasic.Interaction.InputBox(
                "Enter the exact name of the removed app's folder or registry key.",
                "Find an already removed app").Trim();
            if (name.Length == 0) return;
            if (!SafeName(name))
            {
                status.Text = "Enter a specific app name without path separators.";
                return;
            }
            string publisher = Microsoft.VisualBasic.Interaction.InputBox(
                "Enter the publisher folder or registry key name, or leave this blank.",
                "Publisher (optional)").Trim();
            await Scan(false, new App { Name = name, Publisher = publisher });
        }

        private async Task Scan(bool runUninstaller, App app = null, bool readOnly = false)
        {
            app = app ?? SelectedApp;
            if (app == null) return;
            string note = "";
            if (!runUninstaller && !readOnly && MessageBox.Show(this,
                "Has " + app.Name + " already been uninstalled? Removing its files while it is installed can break it.",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            results.Items.Clear();
            scannedName = null;
            previewOnly = readOnly;
            results.CheckBoxes = !previewOnly;
            resultTitle.Text = "Leftovers";
            await Run(runUninstaller ? "Waiting for the app uninstaller…" : "Scanning possible leftovers…", async () => {
                if (runUninstaller)
                {
                    int exitCode = await Task.Run(() => {
                        using (var process = Process.Start(UninstallInfo(app)))
                        {
                            if (process == null) throw new InvalidOperationException("The uninstaller did not start.");
                            process.WaitForExit();
                            return process.ExitCode;
                        }
                    });
                    if (exitCode == 1641 || exitCode == 3010)
                    {
                        status.Text = "Windows needs a restart to finish uninstalling this app.";
                        return;
                    }
                    if (exitCode != 0)
                    {
                        status.Text = "Uninstaller exited with code " + exitCode + ".";
                        return;
                    }
                    if (MessageBox.Show(this, "Has the " + app.Name + " uninstaller finished successfully?",
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    {
                        status.Text = "Scan canceled.";
                        return;
                    }
                    note = " after uninstall";
                }
                status.Text = "Scanning possible leftovers…";
                var matches = await Task.Run(() => FindLeftovers(app));
                ShowResults(app.Name, matches);
                status.Text = matches.Count + " possible leftovers" + note +
                    (previewOnly ? " • Preview only" : " • Review and check items to remove.");
            });
        }

        private void ShowResults(string name, IEnumerable<Leftover> matches)
        {
            scannedName = name;
            resultTitle.Text = (previewOnly ? "Preview  /  " : "Leftovers  /  ") + name;
            foreach (var item in matches.OrderBy(item => item.IsRegistry).ThenByDescending(item => item.Bytes))
                results.Items.Add(new ListViewItem(new[] {
                    item.Display, item.IsRegistry ? "Registry" : "Folder",
                    item.IsRegistry ? "" : FormatBytes(item.Bytes)
                }) { Tag = item, ToolTipText = item.Display });
            UpdateReview();
        }

        internal void CheckReview()
        {
            Size = MinimumSize;
            if (results.Handle == IntPtr.Zero) throw new InvalidOperationException("Results control did not initialize.");
            PerformLayout();
            if (apps.Height <= 25 || results.Height <= 25)
                throw new InvalidOperationException("The app list or results list is clipped at minimum size.");

            var example = new Leftover { Path = @"C:\Example", Bytes = 2048 };
            var smaller = new Leftover { Path = @"C:\Smaller", Bytes = 512 };
            previewOnly = true;
            ShowResults("Example", new[] { smaller, example });
            results.Items[0].Checked = true;
            if (clean.Enabled || results.Items[0].Checked ||
                (Leftover)results.Items[0].Tag != example || scanSize.Text != FormatBytes(2560))
                throw new InvalidOperationException("Read-only preview or result ordering check failed.");

            previewOnly = false;
            results.Items[0].Checked = true;
            if (!clean.Enabled || selectedSize.Text != "2 KB")
                throw new InvalidOperationException("Cleanup selection total check failed.");
        }

        private async Task Clean()
        {
            var selected = results.CheckedItems.Cast<ListViewItem>().ToArray();
            if (previewOnly || selected.Length == 0) return;
            if (MessageBox.Show(this,
                "Remove " + selected.Length + " checked items? Folders may contain saved preferences or personal files. " +
                "Windows will handle recycling, and registry keys will be exported before deletion.",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            await Run("Removing checked items…", async () => {
                var failures = new List<string>();
                int removed = 0;
                foreach (var row in selected)
                {
                    var item = (Leftover)row.Tag;
                    try
                    {
                        if (item.IsRegistry) await Task.Run(() => Remove(item));
                        else Remove(item);
                        results.Items.Remove(row);
                        removed++;
                    }
                    catch (Exception error) { failures.Add(item.Display + " — " + error.Message); }
                }
                status.Text = removed + " items removed • " + failures.Count + " could not be removed";
                if (failures.Count > 0)
                    MessageBox.Show(this, String.Join(Environment.NewLine + Environment.NewLine, failures),
                        "Cleanup details", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            });
        }
    }

    private static void RunChecks()
    {
        if (SafeName("..") || SafeName(@"Vendor\App") || SafeName("Common Files") ||
            !SafeName("Example App") || IsBelow(@"C:\AppsBackup\Example", @"C:\Apps"))
            throw new InvalidOperationException("Path guard check failed.");
        var msi = UninstallInfo(new App { Msi = true, Id = "{FECD9158-647D-4FAE-B286-FC960ABD324D}" });
        if (!msi.Arguments.StartsWith("/x {", StringComparison.Ordinal) ||
            !Same(Path.GetFileName(msi.FileName), "msiexec.exe"))
            throw new InvalidOperationException("MSI command check failed.");
        var native = UninstallInfo(new App {
            Command = "\"" + Path.Combine(Environment.SystemDirectory, "reg.exe") + "\" /?"
        });
        if (native.Arguments != "/?" || !Same(Path.GetFileName(native.FileName), "reg.exe"))
            throw new InvalidOperationException("Executable command check failed.");
        var scratch = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            string fixture = Path.Combine(scratch, "Example App");
            Directory.CreateDirectory(fixture);
            try
            {
                File.WriteAllBytes(Path.Combine(fixture, "sample"), new byte[123]);
                var leftovers = FindLeftovers(new App { Name = "Example App" }, scratch);
                if (leftovers.Count != 1 || leftovers[0].Bytes != 123 || leftovers[0].Path != fixture)
                    throw new InvalidOperationException("Leftover scan check failed.");
                if (FindLeftovers(new App { Name = "Example" }, scratch).Count != 0)
                    throw new InvalidOperationException("Exact-name check failed.");
            }
            finally { File.Delete(Path.Combine(fixture, "sample")); Directory.Delete(fixture); }
        }
        finally { Directory.Delete(scratch); }
        foreach (var app in ReadApps().Take(3)) FindLeftovers(app);
        using (var window = new CleanerWindow())
            window.CheckReview();
    }
}









