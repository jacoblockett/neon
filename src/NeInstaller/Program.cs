using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Neon Setup")]
[assembly: AssemblyDescription("Windows Installer for Neon")]
[assembly: AssemblyProduct("Neon")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace NeInstaller
{
    internal sealed class InstallOptions
    {
        public bool Uninstall = false;
        public bool Silent = false;
        public bool CreateStartMenu = true;
        public bool CreateDesktop = true;
        public bool LaunchAtStartup = false;
        public bool LaunchAfterInstall = false;
        public bool NoShortcuts = false;
        public bool NoRegistry = false;
        public bool PurgeData = false;
        public string InstallDir = InstallerCore.GetDefaultInstallDir();
        public string LogPath = null;
        public string ScreenshotPath = null;
    }

    internal static class InstallerCore
    {
        public const string AppDisplayName = "Neon";
        public const string AppVersion = "1.0.0";
        public const string Publisher = "Neon";
        public const string UninstallKeyName = "NeUsageMonitor";
        public const string RunValueName = "NeUsageMonitor";
        public const string ResourceName = "NeSetup.payload.zip";

        public static string GetDefaultInstallDir()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "Programs", "NeUsageMonitor");
        }

        public static string GetStartMenuShortcutPath()
        {
            string startMenu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            return Path.Combine(startMenu, "Neon.lnk");
        }

        public static string GetDesktopShortcutPath()
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            return Path.Combine(desktop, "Neon.lnk");
        }

        public static void CleanupLegacyShortcuts(StringBuilder log)
        {
            string startMenu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            TryDeleteFile(Path.Combine(startMenu, "Ne Usage Monitor.lnk"), log);
            TryDeleteFile(Path.Combine(desktop, "Ne Usage Monitor.lnk"), log);
        }

        public static void StopRunningNeInstances(Action<string> report)
        {
            try
            {
                Process[] procs = Process.GetProcessesByName("Ne");
                for (int i = 0; i < procs.Length; i++)
                {
                    Process p = procs[i];
                    try
                    {
                        if (report != null) report("Stopping running Ne instance...");
                        try { p.CloseMainWindow(); } catch { }
                        if (!p.WaitForExit(1500))
                        {
                            p.Kill();
                            p.WaitForExit(2000);
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }

        public static void PerformInstall(InstallOptions opts, Action<int, string> progress, StringBuilder log)
        {
            if (string.IsNullOrEmpty(opts.InstallDir))
            {
                throw new InvalidOperationException("Install directory cannot be empty.");
            }

            string targetDir = Path.GetFullPath(opts.InstallDir.Trim());
            LogLine(log, "Install started: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            LogLine(log, "Target directory: " + targetDir);

            progress(10, "Checking for running instances...");
            StopRunningNeInstances(delegate(string msg) { progress(12, msg); });

            progress(25, "Preparing install directory...");
            Directory.CreateDirectory(targetDir);

            progress(40, "Extracting Neon files...");
            long totalBytes = 0;
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream resStream = asm.GetManifestResourceStream(ResourceName))
            {
                if (resStream == null)
                {
                    throw new InvalidOperationException("Embedded payload resource not found: " + ResourceName);
                }

                using (ZipArchive archive = new ZipArchive(resStream, ZipArchiveMode.Read))
                {
                    for (int i = 0; i < archive.Entries.Count; i++)
                    {
                        ZipArchiveEntry entry = archive.Entries[i];
                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            continue;
                        }
                        string destPath = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                        string dirPrefix = targetDir.EndsWith(Path.DirectorySeparatorChar.ToString())
                            ? targetDir
                            : targetDir + Path.DirectorySeparatorChar;
                        if (!destPath.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException("Archive entry escapes target directory: " + entry.FullName);
                        }
                        string destDir = Path.GetDirectoryName(destPath);
                        if (!string.IsNullOrEmpty(destDir))
                        {
                            Directory.CreateDirectory(destDir);
                        }

                        using (Stream inStream = entry.Open())
                        using (FileStream outStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            inStream.CopyTo(outStream);
                        }
                        totalBytes += entry.Length;
                        LogLine(log, "Extracted: " + entry.FullName + " (" + entry.Length + " bytes)");
                    }
                }
            }

            progress(65, "Installing uninstaller...");
            string selfExe = asm.Location;
            string uninstallerPath = Path.Combine(targetDir, "NeUninstaller.exe");
            if (!string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(selfExe, uninstallerPath, true);
                totalBytes += new FileInfo(uninstallerPath).Length;
                LogLine(log, "Copied uninstaller: " + uninstallerPath);
            }

            string appExe = Path.Combine(targetDir, "Ne.exe");
            if (!opts.NoShortcuts)
            {
                progress(78, "Creating shortcuts...");
                CleanupLegacyShortcuts(log);
                if (opts.CreateStartMenu)
                {
                    string smPath = GetStartMenuShortcutPath();
                    CreateShortcut(smPath, appExe, targetDir, appExe, "Local-first Antigravity usage and quota monitor");
                    LogLine(log, "Created Start Menu shortcut: " + smPath);
                }
                if (opts.CreateDesktop)
                {
                    string dtPath = GetDesktopShortcutPath();
                    CreateShortcut(dtPath, appExe, targetDir, appExe, "Local-first Antigravity usage and quota monitor");
                    LogLine(log, "Created Desktop shortcut: " + dtPath);
                }
            }
            else
            {
                LogLine(log, "Skipped shortcuts (--no-shortcuts).");
            }

            if (!opts.NoRegistry)
            {
                progress(88, "Registering application...");
                int sizeKb = (int)Math.Max(1, totalBytes / 1024);
                RegisterUninstallEntry(targetDir, appExe, uninstallerPath, sizeKb);
                LogLine(log, "Registered uninstall entry: HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\" + UninstallKeyName);

                SetLaunchAtStartup(opts.LaunchAtStartup, appExe);
                LogLine(log, "Launch at startup: " + (opts.LaunchAtStartup ? "enabled" : "disabled"));
            }
            else
            {
                LogLine(log, "Skipped registry entries (--no-registry).");
            }

            if (opts.LaunchAfterInstall && File.Exists(appExe))
            {
                progress(96, "Launching Neon...");
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = appExe;
                psi.WorkingDirectory = targetDir;
                psi.UseShellExecute = true;
                Process.Start(psi);
                LogLine(log, "Launched: " + appExe);
            }

            progress(100, "Installation complete.");
            LogLine(log, "Install succeeded.");
        }

        public static void PerformUninstall(InstallOptions opts, Action<int, string> progress, StringBuilder log)
        {
            string targetDir = ResolveInstalledDir(opts.InstallDir);
            LogLine(log, "Uninstall started: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            LogLine(log, "Target directory: " + targetDir);

            progress(15, "Stopping Neon...");
            StopRunningNeInstances(null);

            if (!opts.NoShortcuts)
            {
                progress(35, "Removing shortcuts...");
                TryDeleteFile(GetStartMenuShortcutPath(), log);
                TryDeleteFile(GetDesktopShortcutPath(), log);
                CleanupLegacyShortcuts(log);
            }

            if (!opts.NoRegistry)
            {
                progress(55, "Removing registry entries...");
                try
                {
                    using (RegistryKey runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    {
                        if (runKey != null) runKey.DeleteValue(RunValueName, false);
                    }
                    LogLine(log, "Removed Run startup entry.");
                }
                catch (Exception ex) { LogLine(log, "Run key cleanup warning: " + ex.Message); }

                try
                {
                    Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + UninstallKeyName, false);
                    LogLine(log, "Removed Uninstall registry entry.");
                }
                catch (Exception ex) { LogLine(log, "Uninstall key cleanup warning: " + ex.Message); }
            }

            progress(75, "Removing installed files...");
            string selfExe = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
            bool selfInsideTarget = false;
            if (!string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir))
            {
                string[] files = Directory.GetFiles(targetDir);
                for (int i = 0; i < files.Length; i++)
                {
                    string f = Path.GetFullPath(files[i]);
                    if (string.Equals(f, selfExe, StringComparison.OrdinalIgnoreCase))
                    {
                        selfInsideTarget = true;
                        continue;
                    }
                    TryDeleteFile(f, log);
                }

                if (!selfInsideTarget)
                {
                    try
                    {
                        Directory.Delete(targetDir, true);
                        LogLine(log, "Deleted directory: " + targetDir);
                    }
                    catch (Exception ex)
                    {
                        LogLine(log, "Directory cleanup warning: " + ex.Message);
                    }
                }
                else
                {
                    ScheduleSelfCleanup(targetDir);
                    LogLine(log, "Scheduled self cleanup for: " + targetDir);
                }
            }

            if (opts.PurgeData)
            {
                string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NeMonitor");
                if (Directory.Exists(dataDir))
                {
                    try
                    {
                        Directory.Delete(dataDir, true);
                        LogLine(log, "Purged user data: " + dataDir);
                    }
                    catch (Exception ex)
                    {
                        LogLine(log, "Data purge warning: " + ex.Message);
                    }
                }
            }

            progress(100, "Uninstall complete.");
            LogLine(log, "Uninstall succeeded.");
        }

        private static string ResolveInstalledDir(string fallbackDir)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + UninstallKeyName, false))
                {
                    if (key != null)
                    {
                        object loc = key.GetValue("InstallLocation");
                        if (loc is string && !string.IsNullOrEmpty((string)loc))
                        {
                            return Path.GetFullPath((string)loc);
                        }
                    }
                }
            }
            catch { }

            string selfDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (!string.IsNullOrEmpty(selfDir) && string.Equals(Path.GetFileName(Assembly.GetExecutingAssembly().Location), "NeUninstaller.exe", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(selfDir);
            }
            return Path.GetFullPath(fallbackDir);
        }

        private static void RegisterUninstallEntry(string installDir, string appExe, string uninstallerPath, int sizeKb)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + UninstallKeyName))
            {
                if (key == null) return;
                key.SetValue("DisplayName", AppDisplayName, RegistryValueKind.String);
                key.SetValue("DisplayVersion", AppVersion, RegistryValueKind.String);
                key.SetValue("Publisher", Publisher, RegistryValueKind.String);
                key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
                key.SetValue("DisplayIcon", appExe + ",0", RegistryValueKind.String);
                key.SetValue("UninstallString", "\"" + uninstallerPath + "\" --uninstall", RegistryValueKind.String);
                key.SetValue("QuietUninstallString", "\"" + uninstallerPath + "\" --uninstall --silent", RegistryValueKind.String);
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
                key.SetValue("EstimatedSize", sizeKb, RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        private static void SetLaunchAtStartup(bool enabled, string appExe)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (key == null) return;
                if (enabled)
                {
                    key.SetValue(RunValueName, "\"" + appExe + "\" --minimized", RegistryValueKind.String);
                }
                else
                {
                    key.DeleteValue(RunValueName, false);
                }
            }
        }

        private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string iconLocation, string description)
        {
            string dir = Path.GetDirectoryName(shortcutPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
            {
                throw new InvalidOperationException("Windows Script Host is unavailable to create shortcuts.");
            }
            object shell = Activator.CreateInstance(shellType);
            object shortcut = null;
            try
            {
                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { iconLocation + ",0" });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }
        }

        private static void ScheduleSelfCleanup(string targetDir)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = "cmd.exe";
            psi.Arguments = "/c ping 127.0.0.1 -n 2 > nul & rd /s /q \"" + targetDir + "\"";
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }

        private static void TryDeleteFile(string path, StringBuilder log)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    LogLine(log, "Deleted file: " + path);
                }
            }
            catch (Exception ex)
            {
                LogLine(log, "Delete warning for " + path + ": " + ex.Message);
            }
        }

        public static void LogLine(StringBuilder log, string line)
        {
            if (log != null) log.AppendLine(line);
        }

        public static void SaveLog(string logPath, StringBuilder log)
        {
            if (string.IsNullOrEmpty(logPath) || log == null) return;
            try
            {
                string dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(logPath, log.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }

    internal sealed class InstallerForm : Form
    {
        private readonly Color BgCanvas = Color.FromArgb(11, 14, 20);
        private readonly Color BgSurface = Color.FromArgb(17, 22, 34);
        private readonly Color BgTrack = Color.FromArgb(34, 43, 62);
        private readonly Color BorderHairline = Color.FromArgb(31, 39, 55);
        private readonly Color BorderStrong = Color.FromArgb(51, 65, 90);
        private readonly Color TextPrimary = Color.FromArgb(244, 247, 251);
        private readonly Color TextSecondary = Color.FromArgb(188, 200, 218);
        private readonly Color TextMuted = Color.FromArgb(133, 149, 174);
        private readonly Color AccentGood = Color.FromArgb(255, 46, 126);
        private readonly Color AccentGoodTint = Color.FromArgb(42, 16, 30);
        private readonly Color AccentCritical = Color.FromArgb(255, 51, 102);
        private readonly Color AccentCriticalTint = Color.FromArgb(46, 17, 29);

        private readonly InstallOptions _opts;
        private TextBox _dirBox;
        private Button _browseBtn;
        private CheckBox _chkStartMenu;
        private CheckBox _chkDesktop;
        private CheckBox _chkStartup;
        private CheckBox _chkLaunch;
        private CheckBox _chkPurge;
        private Label _statusLabel;
        private Panel _progressTrack;
        private Panel _progressFill;
        private Button _primaryBtn;
        private Button _cancelBtn;
        private bool _completed = false;
        private Point _dragOffset;
        private bool _dragging = false;

        public InstallerForm(InstallOptions opts)
        {
            _opts = opts;
            BuildUi();
        }

        private void BuildUi()
        {
            this.Text = _opts.Uninstall ? "Uninstall Neon" : "Neon Setup";
            this.FormBorderStyle = FormBorderStyle.None;
            this.StartPosition = FormStartPosition.CenterScreen;
            this.ClientSize = new Size(468, _opts.Uninstall ? 306 : 412);
            this.BackColor = BgCanvas;
            this.ForeColor = TextPrimary;
            this.Font = new Font("Segoe UI", 9.5f);
            this.DoubleBuffered = true;
            try { this.Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }

            this.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen borderPen = new Pen(BorderStrong, 1))
                {
                    e.Graphics.DrawRectangle(borderPen, 0, 0, this.ClientSize.Width - 1, this.ClientSize.Height - 1);
                }
            };

            // Top Neon header bar
            Panel header = new Panel();
            header.Location = new Point(1, 1);
            header.Size = new Size(466, 74);
            header.BackColor = BgSurface;
            header.MouseDown += OnDragStart;
            header.MouseMove += OnDragMove;
            header.MouseUp += OnDragEnd;
            this.Controls.Add(header);

            Panel headerLine = new Panel();
            headerLine.Location = new Point(0, 73);
            headerLine.Size = new Size(466, 1);
            headerLine.BackColor = BorderHairline;
            header.Controls.Add(headerLine);

            // Drawn Ne badge
            Panel badge = new Panel();
            badge.Location = new Point(18, 17);
            badge.Size = new Size(40, 40);
            badge.BackColor = BgCanvas;
            badge.Paint += delegate(object s, PaintEventArgs pe)
            {
                pe.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                pe.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                Rectangle rect = new Rectangle(3, 3, 33, 33);
                using (GraphicsPath path = RoundedRect(rect, 8))
                {
                    using (SolidBrush bg = new SolidBrush(BgCanvas)) pe.Graphics.FillPath(bg, path);
                    using (Pen bp = new Pen(_opts.Uninstall ? AccentCritical : AccentGood, 3f)) pe.Graphics.DrawPath(bp, path);
                }
                using (Font bf = new Font("Consolas", 16f, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    StringFormat sf = StringFormat.GenericTypographic;
                    SizeF ns = pe.Graphics.MeasureString("N", bf, PointF.Empty, sf);
                    SizeF es = pe.Graphics.MeasureString("e", bf, PointF.Empty, sf);
                    float tx = (40f - (ns.Width + es.Width)) * 0.5f;
                    float ty = (40f - Math.Max(ns.Height, es.Height)) * 0.5f;
                    using (SolidBrush nb = new SolidBrush(TextPrimary)) pe.Graphics.DrawString("N", bf, nb, tx, ty, sf);
                    using (SolidBrush eb = new SolidBrush(_opts.Uninstall ? AccentCritical : AccentGood)) pe.Graphics.DrawString("e", bf, eb, tx + ns.Width, ty, sf);
                }
            };
            header.Controls.Add(badge);

            Label titleLbl = new Label();
            titleLbl.Text = _opts.Uninstall ? "Uninstall Neon" : "Neon";
            titleLbl.Font = new Font("Segoe UI", 13.5f, FontStyle.Bold);
            titleLbl.ForeColor = TextPrimary;
            titleLbl.Location = new Point(70, 15);
            titleLbl.Size = new Size(310, 26);
            titleLbl.MouseDown += OnDragStart;
            titleLbl.MouseMove += OnDragMove;
            titleLbl.MouseUp += OnDragEnd;
            header.Controls.Add(titleLbl);

            Label subLbl = new Label();
            subLbl.Text = _opts.Uninstall
                ? "Remove installed files and shortcuts from this account"
                : "Local-first Antigravity quota and token tray monitor";
            subLbl.Font = new Font("Segoe UI", 8.8f);
            subLbl.ForeColor = TextSecondary;
            subLbl.Location = new Point(71, 41);
            subLbl.Size = new Size(330, 18);
            subLbl.MouseDown += OnDragStart;
            subLbl.MouseMove += OnDragMove;
            subLbl.MouseUp += OnDragEnd;
            header.Controls.Add(subLbl);

            Label verTag = new Label();
            verTag.Text = "v" + InstallerCore.AppVersion;
            verTag.Font = new Font("Consolas", 8.5f, FontStyle.Bold);
            verTag.ForeColor = _opts.Uninstall ? AccentCritical : AccentGood;
            verTag.BackColor = _opts.Uninstall ? AccentCriticalTint : AccentGoodTint;
            verTag.TextAlign = ContentAlignment.MiddleCenter;
            verTag.Location = new Point(382, 26);
            verTag.Size = new Size(56, 21);
            verTag.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (Pen p = new Pen(_opts.Uninstall ? AccentCritical : AccentGood, 1))
                {
                    pe.Graphics.DrawRectangle(p, 0, 0, verTag.Width - 1, verTag.Height - 1);
                }
            };
            header.Controls.Add(verTag);

            Button closeX = new Button();
            closeX.Text = "x";
            closeX.Font = new Font("Consolas", 9.5f);
            closeX.FlatStyle = FlatStyle.Flat;
            closeX.FlatAppearance.BorderSize = 0;
            closeX.ForeColor = TextMuted;
            closeX.BackColor = BgSurface;
            closeX.Location = new Point(442, 4);
            closeX.Size = new Size(20, 20);
            closeX.Cursor = Cursors.Hand;
            closeX.Click += delegate { this.Close(); };
            header.Controls.Add(closeX);

            if (!_opts.Uninstall)
            {
                BuildInstallBody();
            }
            else
            {
                BuildUninstallBody();
            }

            // Bottom action bar
            int footerY = this.ClientSize.Height - 54;
            Panel footer = new Panel();
            footer.Location = new Point(1, footerY);
            footer.Size = new Size(466, 53);
            footer.BackColor = BgSurface;
            this.Controls.Add(footer);

            Panel footerLine = new Panel();
            footerLine.Location = new Point(0, 0);
            footerLine.Size = new Size(466, 1);
            footerLine.BackColor = BorderHairline;
            footer.Controls.Add(footerLine);

            _cancelBtn = MakeButton("Cancel", new Point(268, 12), new Size(84, 30), BgCanvas, BorderHairline, TextSecondary);
            _cancelBtn.Click += delegate { this.Close(); };
            footer.Controls.Add(_cancelBtn);

            Color pFg = _opts.Uninstall ? AccentCritical : AccentGood;
            Color pBg = _opts.Uninstall ? AccentCriticalTint : AccentGoodTint;
            _primaryBtn = MakeButton(_opts.Uninstall ? "Uninstall" : "Install", new Point(360, 12), new Size(88, 30), pBg, pFg, pFg);
            _primaryBtn.Font = new Font("Consolas", 9.5f, FontStyle.Bold);
            _primaryBtn.Click += OnPrimaryClick;
            footer.Controls.Add(_primaryBtn);
        }

        private void BuildInstallBody()
        {
            // Location card
            Panel locCard = MakeCard(new Point(18, 92), new Size(432, 76));
            this.Controls.Add(locCard);

            Label locTag = new Label();
            locTag.Text = "Install location";
            locTag.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            locTag.ForeColor = TextSecondary;
            locTag.Location = new Point(12, 9);
            locTag.Size = new Size(200, 16);
            locCard.Controls.Add(locTag);

            _dirBox = new TextBox();
            _dirBox.Text = _opts.InstallDir;
            _dirBox.Font = new Font("Consolas", 8.8f);
            _dirBox.BackColor = BgCanvas;
            _dirBox.ForeColor = TextPrimary;
            _dirBox.BorderStyle = BorderStyle.FixedSingle;
            _dirBox.Location = new Point(12, 32);
            _dirBox.Size = new Size(332, 24);
            locCard.Controls.Add(_dirBox);

            _browseBtn = MakeButton("Browse", new Point(352, 31), new Size(68, 25), BgCanvas, BorderHairline, TextSecondary);
            _browseBtn.Click += delegate
            {
                using (FolderBrowserDialog fbd = new FolderBrowserDialog())
                {
                    fbd.SelectedPath = _dirBox.Text;
                    fbd.Description = "Choose where to install Neon";
                    if (fbd.ShowDialog(this) == DialogResult.OK)
                    {
                        string chosen = fbd.SelectedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string leaf = Path.GetFileName(chosen);
                        bool alreadyNamed = string.Equals(leaf, "NeUsageMonitor", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(leaf, "Neon", StringComparison.OrdinalIgnoreCase);
                        _dirBox.Text = alreadyNamed ? chosen : Path.Combine(chosen, "NeUsageMonitor");
                    }
                }
            };
            locCard.Controls.Add(_browseBtn);

            // Options card
            Panel optCard = MakeCard(new Point(18, 178), new Size(432, 118));
            this.Controls.Add(optCard);

            Label optTag = new Label();
            optTag.Text = "Options";
            optTag.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            optTag.ForeColor = TextSecondary;
            optTag.Location = new Point(12, 8);
            optTag.Size = new Size(200, 16);
            optCard.Controls.Add(optTag);

            _chkStartMenu = MakeCheck("Create Start Menu shortcut", new Point(14, 28), _opts.CreateStartMenu);
            _chkDesktop = MakeCheck("Create Desktop shortcut", new Point(14, 50), _opts.CreateDesktop);
            _chkStartup = MakeCheck("Launch minimized at Windows sign-in", new Point(14, 72), _opts.LaunchAtStartup);
            _chkLaunch = MakeCheck("Launch Neon after install", new Point(14, 94), true);

            optCard.Controls.Add(_chkStartMenu);
            optCard.Controls.Add(_chkDesktop);
            optCard.Controls.Add(_chkStartup);
            optCard.Controls.Add(_chkLaunch);

            // Zero-risk reassurance line
            Label noteLbl = new Label();
            noteLbl.Text = "Per-user install. No admin prompt required. Reads local logs only.";
            noteLbl.Font = new Font("Segoe UI", 8.2f);
            noteLbl.ForeColor = TextMuted;
            noteLbl.Location = new Point(18, 304);
            noteLbl.Size = new Size(432, 16);
            this.Controls.Add(noteLbl);

            BuildProgressArea(326);
        }

        private void BuildUninstallBody()
        {
            Panel infoCard = MakeCard(new Point(18, 92), new Size(432, 96));
            this.Controls.Add(infoCard);

            Label infoText = new Label();
            infoText.Text = "This removes Neon, its shortcuts, and its Windows Installed Apps entry. Saved quota calibration history stays intact unless you check the option below.";
            infoText.Font = new Font("Segoe UI", 8.8f);
            infoText.ForeColor = TextSecondary;
            infoText.Location = new Point(12, 10);
            infoText.Size = new Size(408, 52);
            infoCard.Controls.Add(infoText);

            _chkPurge = MakeCheck("Also delete local calibration snapshots and history", new Point(12, 66), false);
            infoCard.Controls.Add(_chkPurge);

            BuildProgressArea(204);
        }

        private void BuildProgressArea(int y)
        {
            _statusLabel = new Label();
            _statusLabel.Text = _opts.Uninstall ? "Ready to uninstall." : "Ready to install.";
            _statusLabel.Font = new Font("Consolas", 8.5f);
            _statusLabel.ForeColor = TextSecondary;
            _statusLabel.Location = new Point(18, y);
            _statusLabel.Size = new Size(432, 16);
            this.Controls.Add(_statusLabel);

            _progressTrack = new Panel();
            _progressTrack.Location = new Point(18, y + 20);
            _progressTrack.Size = new Size(432, 6);
            _progressTrack.BackColor = BgTrack;
            this.Controls.Add(_progressTrack);

            _progressFill = new Panel();
            _progressFill.Location = new Point(0, 0);
            _progressFill.Size = new Size(0, 6);
            _progressFill.BackColor = _opts.Uninstall ? AccentCritical : AccentGood;
            _progressTrack.Controls.Add(_progressFill);
        }

        private void OnPrimaryClick(object sender, EventArgs e)
        {
            if (_completed)
            {
                this.Close();
                return;
            }

            _primaryBtn.Enabled = false;
            _cancelBtn.Enabled = false;
            if (!_opts.Uninstall)
            {
                _opts.InstallDir = _dirBox.Text.Trim();
                _opts.CreateStartMenu = _chkStartMenu.Checked;
                _opts.CreateDesktop = _chkDesktop.Checked;
                _opts.LaunchAtStartup = _chkStartup.Checked;
                _opts.LaunchAfterInstall = _chkLaunch.Checked;
                _dirBox.Enabled = false;
                _browseBtn.Enabled = false;
                _chkStartMenu.Enabled = false;
                _chkDesktop.Enabled = false;
                _chkStartup.Enabled = false;
                _chkLaunch.Enabled = false;
            }
            else
            {
                _opts.PurgeData = _chkPurge.Checked;
                _chkPurge.Enabled = false;
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                StringBuilder log = new StringBuilder();
                try
                {
                    Action<int, string> report = delegate(int pct, string msg)
                    {
                        SafeUiInvoke(delegate
                        {
                            _statusLabel.Text = msg;
                            int w = (int)Math.Round(432.0 * Math.Max(0, Math.Min(100, pct)) / 100.0);
                            _progressFill.Width = w;
                        });
                    };

                    if (_opts.Uninstall)
                    {
                        InstallerCore.PerformUninstall(_opts, report, log);
                    }
                    else
                    {
                        InstallerCore.PerformInstall(_opts, report, log);
                    }

                    InstallerCore.SaveLog(_opts.LogPath, log);
                    SafeUiInvoke(delegate
                    {
                        _completed = true;
                        _statusLabel.ForeColor = _opts.Uninstall ? AccentCritical : AccentGood;
                        _primaryBtn.Text = "Finish";
                        _primaryBtn.Enabled = true;
                        _cancelBtn.Text = "Close";
                        _cancelBtn.Enabled = true;
                    });
                }
                catch (Exception ex)
                {
                    InstallerCore.LogLine(log, "ERROR: " + ex.Message);
                    InstallerCore.SaveLog(_opts.LogPath, log);
                    SafeUiInvoke(delegate
                    {
                        _statusLabel.ForeColor = AccentCritical;
                        _statusLabel.Text = "Failed: " + ex.Message;
                        _primaryBtn.Enabled = true;
                        _cancelBtn.Enabled = true;
                    });
                }
            });
        }

        private void SafeUiInvoke(Action action)
        {
            if (this.IsDisposed || !this.IsHandleCreated) return;
            try { this.BeginInvoke(new MethodInvoker(action)); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private Panel MakeCard(Point loc, Size size)
        {
            Panel p = new Panel();
            p.Location = loc;
            p.Size = size;
            p.BackColor = BgSurface;
            p.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (Pen bp = new Pen(BorderHairline, 1))
                {
                    pe.Graphics.DrawRectangle(bp, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            return p;
        }

        private CheckBox MakeCheck(string text, Point loc, bool isChecked)
        {
            CheckBox cb = new CheckBox();
            cb.Text = text;
            cb.Location = loc;
            cb.Size = new Size(400, 20);
            cb.Checked = isChecked;
            cb.ForeColor = TextPrimary;
            cb.BackColor = BgSurface;
            cb.Font = new Font("Segoe UI", 9f);
            cb.Cursor = Cursors.Hand;
            return cb;
        }

        private Button MakeButton(string text, Point loc, Size size, Color bg, Color border, Color fg)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.Location = loc;
            btn.Size = size;
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderColor = border;
            btn.FlatAppearance.BorderSize = 1;
            btn.BackColor = bg;
            btn.ForeColor = fg;
            btn.Font = new Font("Consolas", 8.8f);
            btn.Cursor = Cursors.Hand;
            return btn;
        }

        private void OnDragStart(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _dragging = true;
                _dragOffset = new Point(e.X + ((Control)sender).Left, e.Y + ((Control)sender).Top);
                if (sender == this) _dragOffset = e.Location;
            }
        }

        private void OnDragMove(object sender, MouseEventArgs e)
        {
            if (_dragging)
            {
                Point screen = Control.MousePosition;
                this.Location = new Point(screen.X - _dragOffset.X, screen.Y - _dragOffset.Y);
            }
        }

        private void OnDragEnd(object sender, MouseEventArgs e)
        {
            _dragging = false;
        }

        private static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            InstallOptions opts = ParseArgs(args);

            if (!string.IsNullOrEmpty(opts.ScreenshotPath))
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (InstallerForm form = new InstallerForm(opts))
                {
                    form.StartPosition = FormStartPosition.Manual;
                    form.Location = new Point(-2400, -2400);
                    form.Show();
                    form.Refresh();
                    Application.DoEvents();
                    using (Bitmap bmp = new Bitmap(form.Width, form.Height))
                    {
                        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                        string dir = Path.GetDirectoryName(opts.ScreenshotPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        bmp.Save(opts.ScreenshotPath, ImageFormat.Png);
                    }
                    form.Close();
                }
                return 0;
            }

            if (opts.Silent)
            {
                StringBuilder log = new StringBuilder();
                try
                {
                    Action<int, string> noop = delegate(int p, string m) { InstallerCore.LogLine(log, "[" + p + "%] " + m); };
                    if (opts.Uninstall)
                    {
                        InstallerCore.PerformUninstall(opts, noop, log);
                    }
                    else
                    {
                        InstallerCore.PerformInstall(opts, noop, log);
                    }
                    InstallerCore.SaveLog(opts.LogPath, log);
                    return 0;
                }
                catch (Exception ex)
                {
                    InstallerCore.LogLine(log, "FATAL: " + ex.ToString());
                    InstallerCore.SaveLog(opts.LogPath, log);
                    return 1;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new InstallerForm(opts));
            return 0;
        }

        private static InstallOptions ParseArgs(string[] args)
        {
            InstallOptions opts = new InstallOptions();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--uninstall" || a == "/uninstall") opts.Uninstall = true;
                else if (a == "--silent" || a == "/s" || a == "/quiet") opts.Silent = true;
                else if (a == "--desktop") opts.CreateDesktop = true;
                else if (a == "--no-desktop") opts.CreateDesktop = false;
                else if (a == "--no-start-menu") opts.CreateStartMenu = false;
                else if (a == "--startup") opts.LaunchAtStartup = true;
                else if (a == "--launch") opts.LaunchAfterInstall = true;
                else if (a == "--no-shortcuts") opts.NoShortcuts = true;
                else if (a == "--no-registry") opts.NoRegistry = true;
                else if (a == "--purge-data") opts.PurgeData = true;
                else if (a == "--install-dir" && i + 1 < args.Length) { opts.InstallDir = args[++i]; }
                else if (a == "--log" && i + 1 < args.Length) { opts.LogPath = args[++i]; }
                else if (a == "--screenshot" && i + 1 < args.Length) { opts.ScreenshotPath = args[++i]; }
            }
            return opts;
        }
    }
}
