using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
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

    private enum CleanupMode { Complete, FilesOnly, UninstallOnly }

    private sealed class App
    {
        public string Name, Publisher, Version, Location, Command, Id, Icon;
        public RegistryHive Hive;
        public RegistryView View;
        public bool Msi;
    }

    private sealed class Leftover
    {
        public string Path;
        public RegistryHive Hive;
        public RegistryView View;
        public bool IsRegistry, IsFile, Hidden, InspectOnly;
        public string Reason;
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
        if (args.Length == 1 && args[0] == "--check-webview") return CheckWebView();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new CleanerWindow());
        return 0;
    }

    private static int CheckWebView()
    {
        int exit = 1;
        using (var window = new Form { Size = new Size(320, 140), ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000) })
        {
            var panel = new Panel { Dock = DockStyle.Fill };
            window.Controls.Add(panel);
            window.Shown += async (sender, args) => {
                try
                {
                    string profile = Path.Combine(Path.GetTempPath(), "DeepCleaner-WebView-Check");
                    var view = await ThreeHeader.Mount(panel, profile);
                    if (view == null) { Console.Error.WriteLine("WebView2 initialization failed."); return; }
                    for (int attempt = 0; attempt < 30; attempt++)
                    {
                        string result = await view.CoreWebView2.ExecuteScriptAsync(
                            "document.documentElement?.dataset.rendered || null");
                        if (result == "\"three\"") { exit = 0; return; }
                        await Task.Delay(300);
                    }
                    Console.Error.WriteLine("Three.js did not render a frame.");
                }
                catch (Exception error) { Console.Error.WriteLine(error); }
                finally { window.Close(); }
            };
            Application.Run(window);
        }
        return exit;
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
                if (String.IsNullOrWhiteSpace(name)) continue;
                apps.Add(new App {
                    Name = name.Trim(), Publisher = key.GetValue("Publisher") as string,
                    Version = key.GetValue("DisplayVersion") as string, Icon = key.GetValue("DisplayIcon") as string,
                    Location = key.GetValue("InstallLocation") as string, Command = command == null ? null : command.Trim(),
                    Id = id, Hive = hive, View = view, Msi = Equals(key.GetValue("WindowsInstaller"), 1)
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

        var match = Regex.Match(app.Command ?? "", "^(\"[^\"]+\\.exe\"|.+?\\.exe)(?:\\s+(.*))?$",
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

    private static string Identity(string name)
    {
        if (String.IsNullOrWhiteSpace(name)) return "";
        name = Regex.Replace(name.Trim(), @"^\.+|\s*\((?:x86|x64|64-bit|32-bit|arm64)\)\s*$", "",
            RegexOptions.IgnoreCase);
        name = Regex.Replace(name, @"[\s_-]+v?\d+(?:\.\d+)+(?:\.\d+)*$", "", RegexOptions.IgnoreCase);
        return Regex.Replace(name.ToUpperInvariant(), @"[^\p{L}\p{Nd}]", "");
    }

    private static string PublisherIdentity(string publisher)
    {
        return Identity(Regex.Replace(publisher ?? "", @"(?:[,\s]+(?:inc|llc|ltd|limited|corporation|corp|gmbh)\.?)\s*$",
            "", RegexOptions.IgnoreCase));
    }

    private static bool MatchesName(string name, string identity)
    {
        return identity.Length >= 3 && SafeName(name.TrimStart('.')) && Same(Identity(name), identity);
    }

    private static bool CanWalk(DirectoryInfo folder)
    {
        for (var current = folder; current != null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static IEnumerable<FileSystemInfo> Entries(DirectoryInfo folder)
    {
        try
        {
            return folder.Exists && CanWalk(folder) ? folder.GetFileSystemInfos() : new FileSystemInfo[0];
        }
        catch (IOException) { return new FileSystemInfo[0]; }
        catch (UnauthorizedAccessException) { return new FileSystemInfo[0]; }
    }

    private static void AddPath(Dictionary<string, Leftover> paths, FileSystemInfo entry, string reason, bool inspectOnly)
    {
        try
        {
            var flags = entry.Attributes;
            if ((flags & FileAttributes.ReparsePoint) != 0 || !entry.Exists) return;
            bool file = entry is FileInfo;
            var item = new Leftover {
                Path = entry.FullName, IsFile = file, Reason = reason, InspectOnly = inspectOnly,
                Hidden = (flags & (FileAttributes.Hidden | FileAttributes.System)) != 0 || entry.Name.StartsWith(".")
            };
            try { item.Bytes = file ? ((FileInfo)entry).Length : inspectOnly ? 0 : FolderBytes(item.Path); }
            catch (IOException) { item.InspectOnly = true; }
            catch (UnauthorizedAccessException) { item.InspectOnly = true; }
            paths[item.Path] = item;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void ScanFiles(Dictionary<string, Leftover> paths, DirectoryInfo folder,
        string identity, string publisher, int depth, bool inspectOnly = false)
    {
        foreach (var entry in Entries(folder))
        {
            var directory = entry as DirectoryInfo;
            string name = directory == null ? Path.GetFileNameWithoutExtension(entry.Name) : entry.Name;
            if (MatchesName(name, identity))
            {
                AddPath(paths, entry, inspectOnly ? "Matching name under a different publisher or folder" :
                    depth == 0 ? "App name in a standard location" : "App name inside a subfolder", inspectOnly);
                continue;
            }
            if (directory == null || depth >= 2) continue;
            bool publisherMatch = publisher.Length >= 3 && PublisherIdentity(directory.Name) == publisher;
            bool programContainer = depth == 0 && Same(directory.Name, "Programs");
            if (publisherMatch || programContainer)
            {
                var product = publisherMatch && identity.StartsWith(publisher, StringComparison.Ordinal)
                    ? identity.Substring(publisher.Length) : "";
                ScanFiles(paths, directory, product.Length >= 3 ? product : identity, publisher, depth + 1, inspectOnly);
                if (product.Length >= 3) ScanFiles(paths, directory, identity, publisher, depth + 1, inspectOnly);
            }
            else if (depth == 0 && SafeName(directory.Name))
                ScanFiles(paths, directory, identity, publisher, 2, true);
        }
    }

    private static string[] Subkeys(RegistryKey key)
    {
        try { return key == null ? new string[0] : key.GetSubKeyNames(); }
        catch (System.Security.SecurityException) { return new string[0]; }
        catch (UnauthorizedAccessException) { return new string[0]; }
        catch (IOException) { return new string[0]; }
    }

    private static void ScanRegistry(List<Leftover> result, RegistryKey parent, string identity, string publisher,
        RegistryHive hive, RegistryView view, string path, int depth)
    {
        foreach (var name in Subkeys(parent))
        {
            string childPath = path + "\\" + name;
            if (MatchesName(name, identity))
            {
                result.Add(new Leftover { IsRegistry = true, Path = childPath, Hive = hive, View = view,
                    Reason = "Matching app key under Software" });
            }
            else if (depth == 0 && publisher.Length >= 3 && Same(PublisherIdentity(name), publisher))
            {
                using (var child = OpenReadable(parent, name))
                {
                    ScanRegistry(result, child, identity, publisher, hive, view, childPath, depth + 1);
                    if (identity.StartsWith(publisher, StringComparison.Ordinal) && identity.Length - publisher.Length >= 3)
                        ScanRegistry(result, child, identity.Substring(publisher.Length), publisher, hive, view, childPath, depth + 1);
                }
            }
        }
    }

    private static List<Leftover> FindLeftovers(App app, string verificationRoot = null)
    {
        string identity = SafeName(app.Name) ? Identity(app.Name) : "", publisher = PublisherIdentity(app.Publisher);
        var paths = new Dictionary<string, Leftover>(StringComparer.OrdinalIgnoreCase);
        var roots = new[] {
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.StartMenu,
            Environment.SpecialFolder.CommonStartMenu
        }.Select(folder => Environment.GetFolderPath(folder))
            .Where(path => !String.IsNullOrEmpty(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!String.IsNullOrEmpty(local))
            roots.Add(Path.Combine(Path.GetDirectoryName(local), "LocalLow"));
        if (verificationRoot != null) roots = new List<string> { verificationRoot };
        foreach (var root in roots)
            if (identity.Length >= 3) ScanFiles(paths, new DirectoryInfo(root), identity, publisher, 0);

        foreach (var raw in new[] { app.Location })
        {
            if (String.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                string location = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
                if (!Regex.IsMatch(location, @"^[A-Za-z]:[\\/]")) continue;
                var directory = new DirectoryInfo(location);
                if (directory.Exists && SafeName(directory.Name) && CanWalk(directory) &&
                    !roots.Any(root => Same(root, directory.FullName.TrimEnd('\\'))) &&
                    !paths.ContainsKey(directory.FullName))
                    AddPath(paths, directory, "Registered install location", true);
            }
            catch (ArgumentException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        if (!String.IsNullOrWhiteSpace(app.Icon))
        {
            try
            {
                string iconPath = Environment.ExpandEnvironmentVariables(Regex.Replace(app.Icon.Trim(),
                    @",\s*-?\d+\s*$", "").Trim('"'));
                if (Regex.IsMatch(iconPath, @"^[A-Za-z]:[\\/]"))
                {
                    var icon = new FileInfo(iconPath);
                    if (icon.Exists && CanWalk(icon.Directory) && !paths.ContainsKey(icon.FullName))
                        AddPath(paths, icon, "Registered app icon or executable", true);
                }
            }
            catch (ArgumentException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var result = paths.Values.Where(item => !paths.Values.Any(parent =>
            !parent.IsFile && !parent.InspectOnly && IsBelow(item.Path, parent.Path))).ToList();
        if (verificationRoot != null) return result;

        foreach (var hive in Hives)
        foreach (var view in Views)
        using (var root = RegistryKey.OpenBaseKey(hive, view))
        {
            if (hive != RegistryHive.CurrentUser || view == Views[0])
            {
                using (var software = OpenReadable(root, "SOFTWARE"))
                    if (identity.Length >= 3) ScanRegistry(result, software, identity, publisher, hive, view, "SOFTWARE", 0);
            }
            if (!String.IsNullOrEmpty(app.Id) && app.Hive == hive && app.View == view)
            {
                string path = UninstallKey + "\\" + app.Id;
                using (var key = OpenReadable(root, path))
                    if (key != null) result.Add(new Leftover { IsRegistry = true, InspectOnly = true, Path = path,
                        Hive = hive, View = view, Reason = "Windows uninstall registration" });
            }
        }
        return result;
    }

    private static List<Leftover> ScopeResults(List<Leftover> matches, CleanupMode mode)
    {
        if (mode == CleanupMode.UninstallOnly) return new List<Leftover>();
        return mode == CleanupMode.FilesOnly ? matches.Where(item => !item.IsRegistry).ToList() : matches;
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
        if (item.InspectOnly) throw new InvalidOperationException("This match is available for inspection only.");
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
        if (item.IsFile)
        {
            var file = new FileInfo(item.Path);
            if (!file.Exists) return;
            if (!CanWalk(file.Directory) || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The path contains a symbolic link or junction.");
            FileSystem.DeleteFile(item.Path, UIOption.AllDialogs, RecycleOption.SendToRecycleBin,
                UICancelOption.ThrowException);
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
        private static readonly Color Canvas = Color.FromArgb(236, 243, 241);
        private static readonly Color Ink = Color.FromArgb(19, 38, 43);
        private static readonly Color Muted = Color.FromArgb(72, 88, 111);
        private static readonly Color Accent = Color.FromArgb(0, 105, 86);
        private readonly TextBox search = new TextBox();
        private readonly ListView apps = MakeList("Application", "Publisher", "Version");
        private readonly ListView results = MakeList("Path or registry key", "Type", "Size");
        private readonly Label status = Caption("");
        private readonly Label appCount = Caption("0");
        private readonly Label scanSize = Caption("—");
        private readonly Label selectedSize = Caption("0 B");
        private readonly Label resultTitle = Caption("Leftovers");
        private readonly Button refresh = MakeButton("Refresh");
        private readonly Button uninstall = MakeButton("Uninstall…", true);
        private readonly Button scan = MakeButton("Scan leftovers");
        private readonly Button preview = MakeButton("App info");
        private readonly Button removedApp = MakeButton("Find removed app");
        private readonly Button clean = MakeButton("Remove selected", true);
        private readonly Button inspect = MakeButton("View details");
        private readonly Button copy = MakeButton("Copy path");
        private readonly Button report = MakeButton("Export report");
        private readonly Button tools = MakeButton("CLI tools and skills");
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
            foreach (var height in new[] { 108, 69, 0, 0, 6, 30, 2 })
                layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 50) :
                    new RowStyle(SizeType.Absolute, height));
            Controls.Add(layout);

            var header = new TableLayoutPanel {
                Dock = DockStyle.Fill, BackColor = Ink, ColumnCount = 3, RowCount = 2,
                Padding = new Padding(17, 4, 12, 4)
            };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 172));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
            header.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
            var title = Caption("Deep Cleaner", 24);
            title.ForeColor = Color.White;
            var subtitle = Caption("Review apps, disk leftovers and agent tools.");
            subtitle.ForeColor = Color.FromArgb(194, 228, 219);
            header.Controls.Add(title, 0, 0);
            header.Controls.Add(subtitle, 0, 1);
            var shortcuts = Buttons(tools, backups);
            shortcuts.AutoSize = true;
            shortcuts.Anchor = AnchorStyles.Right;
            var art = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            header.Controls.Add(art, 1, 0);
            header.SetRowSpan(art, 2);
            header.Controls.Add(shortcuts, 2, 0);
            header.SetRowSpan(shortcuts, 2);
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
            results.ItemCheck += (s, e) => {
                var item = (Leftover)results.Items[e.Index].Tag;
                if (previewOnly || (item != null && item.InspectOnly)) e.NewValue = CheckState.Unchecked;
            };
            results.ItemChecked += (s, e) => UpdateReview();
            results.DoubleClick += (s, e) => { if (inspect.Enabled) OpenResult(); };
            scan.Click += async (s, e) => await Scan(false);
            preview.Click += async (s, e) => await Scan(false, readOnly: true);
            uninstall.Click += async (s, e) => await UninstallSelected();
            removedApp.Click += async (s, e) => await ScanRemoved();
            clean.Click += async (s, e) => await Clean();
            inspect.Click += (s, e) => OpenResult();
            copy.Click += (s, e) => TryAction(() => Clipboard.SetText(SelectedResult.Display));
            report.Click += (s, e) => TryAction(ExportReport);
            tools.Click += (s, e) => { using (var window = new ToolsWindow()) window.ShowDialog(this); };
            backups.Click += (s, e) => TryAction(() => OpenFolder(RegistryBackupFolder()));
            Shown += async (s, e) => await RefreshApps();
            Shown += async (s, e) => {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string root = AppDomain.CurrentDomain.BaseDirectory;
                if (File.Exists(Path.Combine(root, "Microsoft.Web.WebView2.WinForms.dll")) &&
                    File.Exists(Path.Combine(root, "Microsoft.Web.WebView2.Core.dll")))
                    await ThreeHeader.Mount(art, Path.Combine(local, "Deep Cleaner", "WebView2"));
            };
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
                BackColor = primary ? Accent : Color.FromArgb(225, 239, 234),
                ForeColor = primary ? Color.White : Ink,
                Padding = new Padding(8, 0, 8, 0),
                Margin = new Padding(0, 2, 7, 2)
            };
            button.FlatAppearance.BorderSize = 0;
            button.EnabledChanged += (s, e) => button.BackColor = button.Enabled && primary
                ? Accent : Color.FromArgb(225, 239, 234);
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
            removedApp.Enabled = backups.Enabled = tools.Enabled = !busy;
            progress.Visible = busy;
            UpdateReview();
        }

        private void UpdateReview()
        {
            var marked = results.CheckedItems.Cast<ListViewItem>().Select(row => (Leftover)row.Tag).ToArray();
            var focused = SelectedResult;
            clean.Enabled = !busy && !previewOnly && marked.Length > 0;
            inspect.Enabled = !busy && focused != null;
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

        private async void OpenResult()
        {
            var item = SelectedResult;
            if (item == null) return;
            await Run("Reading item details…", async () => {
                string[] details = await Task.Run(() => ReadDetails(item));
                using (var dialog = new Form {
                    Text = "Item details", Size = new Size(875, 555), MinimumSize = new Size(580, 350),
                    StartPosition = FormStartPosition.CenterParent, Font = Font, BackColor = Canvas
                })
                {
                    var contents = new TextBox {
                        Multiline = true, WordWrap = false, ScrollBars = ScrollBars.Both, ReadOnly = true,
                        Dock = DockStyle.Fill, Text = String.Join(Environment.NewLine, details)
                    };
                    dialog.Controls.Add(contents);
                    if (!item.IsRegistry)
                    {
                        var open = MakeButton("Open folder");
                        open.Dock = DockStyle.Bottom;
                        open.Click += (s, e) => TryAction(() => OpenFolder(item.IsFile
                            ? Path.GetDirectoryName(item.Path) : item.Path));
                        dialog.Controls.Add(open);
                    }
                    dialog.ShowDialog(this);
                }
                status.Text = "Reviewed " + item.Display;
            });
        }

        internal static string[] ReadDetails(Leftover item)
        {
            var lines = new List<string> { item.Display, item.Reason ?? "",
                item.InspectOnly ? "Inspection only" : "", "" };
            if (item.IsRegistry)
            {
                using (var root = RegistryKey.OpenBaseKey(item.Hive, item.View))
                {
                    var pending = new Stack<string>();
                    pending.Push(item.Path);
                    while (pending.Count > 0 && lines.Count < 10000)
                    {
                        string path = pending.Pop();
                        using (var key = OpenReadable(root, path))
                        {
                            lines.Add("[" + HiveName(item.Hive) + "\\" + path + "]");
                            if (key == null) { lines.Add("  Unavailable"); continue; }
                            foreach (string value in key.GetValueNames())
                                lines.Add("  " + (value.Length == 0 ? "(Default)" : value));
                            foreach (string name in Subkeys(key)) pending.Push(path + "\\" + name);
                        }
                    }
                    if (pending.Count > 0) lines.Add("More entries exist. The details view reached its display limit.");
                }
            }
            else if (!item.IsFile)
            {
                var pending = new Stack<DirectoryInfo>();
                pending.Push(new DirectoryInfo(item.Path));
                while (pending.Count > 0 && lines.Count < 10000)
                {
                    foreach (var entry in Entries(pending.Pop()))
                    {
                        var flags = entry.Attributes;
                        bool hidden = (flags & (FileAttributes.Hidden | FileAttributes.System)) != 0 ||
                            entry.Name.StartsWith(".");
                        lines.Add((hidden ? "[Hidden] " : "") + entry.FullName);
                        if (entry is DirectoryInfo && (flags & FileAttributes.ReparsePoint) == 0)
                            pending.Push((DirectoryInfo)entry);
                        if (lines.Count >= 10000)
                        {
                            lines.Add("The details view reached its display limit.");
                            return lines.ToArray();
                        }
                    }
                }
            }
            return lines.ToArray();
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
            await Run("Reading installed apps…", ReloadApps);
        }

        private async Task ReloadApps()
        {
            installed = await Task.Run(() => ReadApps());
            PopulateApps();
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

        private async Task UninstallSelected()
        {
            var app = SelectedApp;
            if (app == null) return;
            CleanupMode mode;
            using (var dialog = new Form {
                Text = "Uninstall " + app.Name, ClientSize = new Size(520, 238),
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                StartPosition = FormStartPosition.CenterParent, Font = Font, BackColor = Canvas
            })
            {
                var options = new FlowLayoutPanel {
                    Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                    Padding = new Padding(15, 12, 15, 12)
                };
                var appOnly = new RadioButton { AutoSize = true, Checked = true,
                    Text = "Only uninstall app" };
                var files = new RadioButton { AutoSize = true,
                    Text = "Uninstall and review leftover files" };
                var complete = new RadioButton { AutoSize = true,
                    Text = "Complete clean · review leftover files and registry keys" };
                var proceed = MakeButton("Continue", true);
                proceed.DialogResult = DialogResult.OK;
                var cancel = MakeButton("Cancel");
                cancel.DialogResult = DialogResult.Cancel;
                options.Controls.Add(new Label { Text = "Choose cleanup mode", AutoSize = true,
                    Font = new Font("Segoe UI Semibold", 13), Margin = new Padding(3, 3, 3, 12) });
                options.Controls.Add(appOnly);
                options.Controls.Add(files);
                options.Controls.Add(complete);
                options.Controls.Add(new Label { Text = "Leftovers are removed only after you select and confirm them.",
                    AutoSize = true, Margin = new Padding(3, 10, 3, 8) });
                var actions = Buttons(proceed, cancel);
                actions.Dock = DockStyle.None;
                actions.Size = new Size(460, 41);
                options.Controls.Add(actions);
                dialog.Controls.Add(options);
                dialog.AcceptButton = proceed;
                dialog.CancelButton = cancel;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                mode = complete.Checked ? CleanupMode.Complete : files.Checked
                    ? CleanupMode.FilesOnly : CleanupMode.UninstallOnly;
            }
            await Scan(true, app, mode: mode);
        }

        private async Task Scan(bool runUninstaller, App app = null, bool readOnly = false, CleanupMode mode = CleanupMode.Complete)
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
                    if (mode == CleanupMode.UninstallOnly)
                    {
                        await ReloadApps();
                        status.Text = "App uninstaller exited successfully.";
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
                    await ReloadApps();
                }
                status.Text = "Scanning possible leftovers…";
                var matches = await Task.Run(() => FindLeftovers(app));
                matches = ScopeResults(matches, mode);
                ShowResults(app.Name, matches);
                status.Text = matches.Count + " possible leftovers" + note +
                    (matches.Count == 0 ? " • No accessible matches in the scan locations." :
                        previewOnly ? " • Select a row and open View details." : " • Review and check items to remove.");
            });
        }

        private void ShowResults(string name, IEnumerable<Leftover> matches)
        {
            scannedName = name;
            resultTitle.Text = (previewOnly ? "Preview  /  " : "Leftovers  /  ") + name;
            foreach (var item in matches.OrderBy(item => item.IsRegistry).ThenByDescending(item => item.Bytes))
                results.Items.Add(new ListViewItem(new[] {
                    item.Display, (item.Hidden ? "Hidden " : "") + (item.IsRegistry ? "Registry" : item.IsFile ? "File" : "Folder"),
                    item.IsRegistry || (item.InspectOnly && !item.IsFile && item.Bytes == 0) ? "" : FormatBytes(item.Bytes)
                }) { Tag = item, ToolTipText = item.Display + Environment.NewLine + item.Reason + (item.InspectOnly ? " · Inspection only" : "") });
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
            var smaller = new Leftover { Path = @"C:\Smaller", Bytes = 512, InspectOnly = true };
            previewOnly = true;
            ShowResults("Example", new[] { smaller, example });
            results.Items[0].Checked = true;
            if (clean.Enabled || results.Items[0].Checked ||
                (Leftover)results.Items[0].Tag != example || scanSize.Text != FormatBytes(2560))
                throw new InvalidOperationException("Read-only preview or result ordering check failed.");

            previewOnly = false;
            results.Items[0].Checked = true;
            results.Items[1].Checked = true;
            if (!clean.Enabled || selectedSize.Text != "2 KB" || results.Items[1].Checked)
                throw new InvalidOperationException("Cleanup selection total check failed.");
        }

        private async Task Clean()
        {
            var selected = results.CheckedItems.Cast<ListViewItem>().ToArray();
            if (previewOnly || selected.Length == 0 || selected.Any(row => ((Leftover)row.Tag).InspectOnly)) return;
            if (MessageBox.Show(this,
                "Remove " + selected.Length + " checked items? Files and folders may contain saved preferences or personal data. " +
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

    private sealed class ToolEntry
    {
        public string Name, Kind, Path, Version, Prefix;
        public bool Skill, Linked, Managed;
    }

    private static string QuoteArgument(string value)
    {
        return "\"" + Regex.Replace(value, @"(\\*)(""|$)", "$1$1$2")
            .Replace("\"", "\\\"") + "\"";
    }

    private static string FindNode()
    {
        foreach (string raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string path = raw.Trim().Trim('"');
            if (!Regex.IsMatch(path, @"^[A-Za-z]:[\\/]")) continue;
            if (File.Exists(Path.Combine(path, "node.exe")) &&
                File.Exists(Path.Combine(path, @"node_modules\npm\bin\npm-cli.js")))
                return Path.Combine(path, "node.exe");
        }
        return null;
    }

    private static string RunNpm(string node, string args, int timeout)
    {
        if (node == null) throw new InvalidOperationException("Node.js with npm was not found on PATH.");
        string cli = Path.Combine(Path.GetDirectoryName(node), @"node_modules\npm\bin\npm-cli.js");
        using (var process = Process.Start(new ProcessStartInfo(node, QuoteArgument(cli) + " " + args) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(node)
        }))
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                process.Kill();
                throw new IOException("npm did not finish in time.");
            }
            if (process.ExitCode != 0) throw new IOException("npm exit " + process.ExitCode + "\r\n" + errors.Result.Trim());
            return output.Result.Trim();
        }
    }

    private static List<ToolEntry> ReadNpmPackages(string root)
    {
        var entries = new List<ToolEntry>();
        var packages = Entries(new DirectoryInfo(root)).OfType<DirectoryInfo>();
        foreach (var package in packages.SelectMany(directory => directory.Name.StartsWith("@")
            ? Entries(directory).OfType<DirectoryInfo>() : new[] { directory }))
        {
            string expected = package.Parent.Name.StartsWith("@") ? package.Parent.Name + "/" + package.Name : package.Name;
            if (!Regex.IsMatch(expected, @"^(?:@[a-z0-9._-]+/)?[a-z0-9][a-z0-9._-]*$")) continue;
            try
            {
                if (!CanWalk(package)) continue;
                string file = Path.Combine(package.FullName, "package.json");
                if (!File.Exists(file) || new FileInfo(file).Length > 1000000 ||
                    (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                var manifest = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
                object name, version, bin;
                if (manifest == null || !manifest.TryGetValue("name", out name) || !Same(name as string, expected) ||
                    !manifest.TryGetValue("bin", out bin) || bin == null) continue;
                manifest.TryGetValue("version", out version);
                entries.Add(new ToolEntry { Name = expected, Kind = "npm global", Path = package.FullName,
                    Prefix = Path.GetDirectoryName(root), Version = version as string });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        return entries;
    }

    private static List<ToolEntry> ReadSkillFolder(string folder, string label)
    {
        var entries = new List<ToolEntry>();
        foreach (var child in Entries(new DirectoryInfo(folder)).OfType<DirectoryInfo>())
        {
            try
            {
                if (!File.Exists(Path.Combine(child.FullName, "SKILL.md"))) continue;
                bool link = (child.Attributes & FileAttributes.ReparsePoint) != 0;
                entries.Add(new ToolEntry { Name = child.Name, Kind = label, Path = child.FullName,
                    Skill = true, Linked = link, Version = link ? "Linked" : "" });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return entries;
    }

    private static List<ToolEntry> ReadToolInventory(string project)
    {
        var inventory = new List<ToolEntry>();
        string node = FindNode();
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!String.IsNullOrEmpty(roaming)) roots.Add(Path.Combine(roaming, @"npm\node_modules"));
        if (node != null)
        {
            try
            {
                string root = RunNpm(node, "root --global", 7000);
                if (Regex.IsMatch(root, @"^[A-Za-z]:[\\/]") && Directory.Exists(root))
                    roots.Add(Path.GetFullPath(root).TrimEnd('\\'));
            }
            catch (IOException) { }
        }
        foreach (string root in roots) inventory.AddRange(ReadNpmPackages(root));

        string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!String.IsNullOrEmpty(user))
        {
            inventory.AddRange(ReadSkillFolder(Path.Combine(user, @".config\opencode\skills"), "OpenCode · Global"));
            inventory.AddRange(ReadSkillFolder(Path.Combine(user, @".config\opencode\skill"), "OpenCode · Global"));
            inventory.AddRange(ReadSkillFolder(Path.Combine(user, @".gemini\config\skills"), "Antigravity · Global"));
            inventory.AddRange(ReadSkillFolder(Path.Combine(user, @".gemini\antigravity\skills"), "Antigravity · IDE"));
            inventory.AddRange(ReadSkillFolder(Path.Combine(user, @".gemini\antigravity-cli\skills"), "Antigravity · CLI"));
            inventory.AddRange(ReadSkillFolder(Path.Combine(user, @".gemini\skills"), "Antigravity · CLI"));
            var plugins = new DirectoryInfo(Path.Combine(user, @".gemini\config\plugins"));
            foreach (var plugin in Entries(plugins).OfType<DirectoryInfo>())
            foreach (var entry in ReadSkillFolder(Path.Combine(plugin.FullName, "skills"), "Antigravity · Plugin"))
            {
                entry.Managed = true;
                entry.Version = plugin.Name;
                inventory.Add(entry);
            }
            inventory.AddRange(ReadSkillFolder(Path.Combine(user, @".agents\skills"), "Shared · Global"));
            inventory.AddRange(ReadSkillFolder(Path.Combine(user, @".claude\skills"), "Claude-compatible · Global"));
            string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? "";
            if (Path.IsPathRooted(xdg) && Directory.Exists(xdg))
                inventory.AddRange(ReadSkillFolder(Path.Combine(xdg, @"opencode\skills"), "OpenCode · XDG"));
            string config = Environment.GetEnvironmentVariable("OPENCODE_CONFIG_DIR") ?? "";
            if (Path.IsPathRooted(config) && Directory.Exists(config))
                inventory.AddRange(ReadSkillFolder(Path.Combine(config, "skills"), "OpenCode · Custom"));
        }
        if (!String.IsNullOrEmpty(project))
        {
            inventory.AddRange(ReadSkillFolder(Path.Combine(project, @".opencode\skills"), "OpenCode · Project"));
            inventory.AddRange(ReadSkillFolder(Path.Combine(project, @".agent\skills"), "Antigravity · Project"));
            inventory.AddRange(ReadSkillFolder(Path.Combine(project, @".agents\skills"), "Shared · Project"));
            inventory.AddRange(ReadSkillFolder(Path.Combine(project, @".claude\skills"), "Claude-compatible · Project"));
        }
        return inventory.GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase).Select(group => group.First())
            .OrderBy(item => item.Skill).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static void RemoveTool(ToolEntry item)
    {
        if (item.Managed) throw new InvalidOperationException("Manage this bundled skill through its Antigravity plugin.");
        if (item.Skill)
        {
            var folder = new DirectoryInfo(item.Path);
            if (!CanWalk(folder.Parent) || !File.Exists(Path.Combine(item.Path, "SKILL.md")) ||
                ((folder.Attributes & FileAttributes.ReparsePoint) != 0) != item.Linked)
                throw new IOException("The skill location changed. Refresh and review it again.");
            if (item.Linked) Directory.Delete(item.Path, false);
            else Remove(new Leftover { Path = item.Path });
        }
        else
        {
            string node = FindNode();
            if (!ReadNpmPackages(Path.Combine(item.Prefix, "node_modules")).Any(package => Same(item.Path, package.Path)))
                throw new IOException("The npm package changed. Refresh and review it again.");
            RunNpm(node, "uninstall --global --ignore-scripts --no-audit --no-fund --prefix " +
                QuoteArgument(item.Prefix) + " -- " + item.Name, 120000);
        }
    }

    private sealed class ToolsWindow : Form
    {
        private readonly ListView list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
            HideSelection = false, MultiSelect = false, ShowItemToolTips = true };
        private readonly Label status = new Label { Dock = DockStyle.Bottom, Height = 35, AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft };
        private readonly Button remove = new Button { AutoSize = true, Text = "Remove selected" };
        private readonly Button open = new Button { AutoSize = true, Text = "Open location" };
        private readonly Button refresh = new Button { AutoSize = true, Text = "Refresh" };
        private readonly Button choose = new Button { AutoSize = true, Text = "Scan a project…" };
        private string project;
        private bool busy;
        private ToolEntry Selected { get { return list.SelectedItems.Count == 1 ? (ToolEntry)list.SelectedItems[0].Tag : null; } }

        internal ToolsWindow()
        {
            Text = "CLI tools and AI skills";
            Font = new Font("Segoe UI", 10);
            BackColor = Color.FromArgb(236, 243, 241);
            Padding = new Padding(14);
            MinimumSize = new Size(700, 405);
            Size = new Size(1015, 615);
            StartPosition = FormStartPosition.CenterParent;
            var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, WrapContents = false };
            toolbar.Controls.AddRange(new Control[] { refresh, choose, open, remove });
            list.Columns.Add("Name", 200);
            list.Columns.Add("Source", 175);
            list.Columns.Add("Version or status", 115);
            list.Columns.Add("Location", 450);
            Controls.Add(list);
            Controls.Add(status);
            Controls.Add(toolbar);
            refresh.Click += async (sender, args) => await Run(null);
            choose.Click += async (sender, args) => {
                using (var dialog = new FolderBrowserDialog { Description = "Select the project folder to check for skills." })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    project = dialog.SelectedPath;
                }
                await Run(null);
            };
            open.Click += (sender, args) => {
                var item = Selected;
                if (item == null) return;
                try { using (Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true })) { } }
                catch (Exception error) { status.Text = error.Message; }
            };
            remove.Click += async (sender, args) => {
                var item = Selected;
                if (item == null) return;
                string action = !item.Skill ? "Uninstall this global npm package?" : item.Linked
                    ? "Remove this skill link? Its target folder will be kept."
                    : "Send this skill folder to the Recycle Bin? Other agents that use this folder may lose access.";
                if (MessageBox.Show(this, action + Environment.NewLine + Environment.NewLine + item.Path, Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                    await Run(item);
            };
            list.SelectedIndexChanged += (sender, args) => UpdateControls();
            Shown += async (sender, args) => await Run(null);
            FormClosing += (sender, args) => { if (busy) args.Cancel = true; };
            UpdateControls();
        }

        private void UpdateControls()
        {
            list.Enabled = refresh.Enabled = choose.Enabled = !busy;
            var selected = Selected;
            open.Enabled = !busy && selected != null;
            remove.Enabled = !busy && selected != null && !selected.Managed;
            if (!busy && selected != null && selected.Managed)
                status.Text = "Manage this bundled skill through its Antigravity plugin.";
        }

        private async Task Run(ToolEntry item)
        {
            busy = true;
            UpdateControls();
            status.Text = item == null ? "Scanning global npm packages and skill folders…" : "Removing " + item.Name + "…";
            try
            {
                var entries = await Task.Run(() => {
                    if (item != null) RemoveTool(item);
                    return ReadToolInventory(project);
                });
                list.Items.Clear();
                foreach (var entry in entries)
                    list.Items.Add(new ListViewItem(new[] { entry.Name, entry.Kind, entry.Version ?? "", entry.Path })
                        { Tag = entry, ToolTipText = entry.Path });
                status.Text = entries.Count + " items" + (project == null ? " · Global scan" : " · " + project);
            }
            catch (Exception error)
            {
                status.Text = error.Message;
                MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { busy = false; UpdateControls(); }
        }
    }

    private static void CheckToolInventory()
    {
        string root = Path.Combine(Path.GetTempPath(), "DeepCleaner-" + Guid.NewGuid().ToString("N"));
        string scope = Path.Combine(root, "@opencode");
        string package = Path.Combine(scope, "cli");
        string skill = Path.Combine(root, "example-skill");
        string manifest = Path.Combine(package, "package.json");
        string definition = Path.Combine(skill, "SKILL.md");
        Directory.CreateDirectory(package);
        Directory.CreateDirectory(skill);
        try
        {
            File.WriteAllText(manifest, "{\"name\":\"@opencode/cli\",\"version\":\"1.0.0\",\"bin\":{\"opencode\":\"cli.js\"}}");
            File.WriteAllText(definition, "---\nname: example-skill\n---\n");
            var tools = ReadNpmPackages(root);
            var skills = ReadSkillFolder(root, "Project");
            if (tools.Count != 1 || tools[0].Name != "@opencode/cli" || tools[0].Version != "1.0.0" ||
                skills.Count != 1 || skills[0].Path != skill || skills[0].Linked)
                throw new InvalidOperationException("CLI or skill inventory check failed.");
        }
        finally
        {
            File.Delete(manifest);
            File.Delete(definition);
            Directory.Delete(package);
            Directory.Delete(scope);
            Directory.Delete(skill);
            Directory.Delete(root);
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
            string vendor = Path.Combine(scratch, "Example");
            string fixture = Path.Combine(vendor, ".App");
            Directory.CreateDirectory(fixture);
            string child = Path.Combine(fixture, "hidden-cache.bin");
            string standalone = Path.Combine(scratch, "Example-App.exe");
            try
            {
                File.SetAttributes(fixture, File.GetAttributes(fixture) | FileAttributes.Hidden);
                File.WriteAllBytes(child, new byte[123]);
                File.SetAttributes(child, FileAttributes.Hidden);
                File.WriteAllBytes(standalone, new byte[250]);
                var leftovers = FindLeftovers(new App { Name = "Example App 5.2 (x64)", Publisher = "Example LLC" }, scratch);
                var folder = leftovers.Single(item => !item.IsFile);
                if (leftovers.Count != 2 || folder.Bytes != 123 || folder.Path != fixture || !folder.Hidden ||
                    !leftovers.Any(item => item.IsFile && item.Bytes == 250) ||
                    !CleanerWindow.ReadDetails(folder).Any(line => line == "[Hidden] " + child))
                    throw new InvalidOperationException("Hidden leftover or variant-name scan check failed.");
                if (FindLeftovers(new App { Name = "Example Other" }, scratch).Count != 0)
                    throw new InvalidOperationException("Unrelated name check failed.");
                leftovers.Add(new Leftover { IsRegistry = true });
                if (ScopeResults(leftovers, CleanupMode.Complete).Count != 3 ||
                    ScopeResults(leftovers, CleanupMode.FilesOnly).Count != 2 ||
                    ScopeResults(leftovers, CleanupMode.UninstallOnly).Count != 0)
                    throw new InvalidOperationException("Cleanup mode scope check failed.");
            }
            finally
            {
                File.Delete(standalone);
                File.Delete(child);
                Directory.Delete(fixture);
                Directory.Delete(vendor);
            }
        }
        finally { Directory.Delete(scratch); }
        CheckToolInventory();
        foreach (var app in ReadApps().Take(3)) FindLeftovers(app);
        using (var window = new CleanerWindow())
            window.CheckReview();
    }
}
