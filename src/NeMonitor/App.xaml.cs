using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NeMonitor.Models;
using NeMonitor.Services;

namespace NeMonitor
{
    public partial class App : Application
    {
        private Mutex? _singleInstanceMutex;
        private bool _ownsMutex;
        private LocalStore _store = null!;
        private TranscriptScanner _scanner = null!;
        private AgyQuotaClient _agyClient = null!;
        private TrayHost? _trayHost;
        private TrayContextMenuWindow? _trayMenu;
        private MainWindow _mainWindow = null!;
        private AppSettings _settings = new AppSettings();
        private List<QuotaSnapshot> _snapshots = new List<QuotaSnapshot>();
        private Dictionary<string, SessionLedgerEntry> _ledger = new Dictionary<string, SessionLedgerEntry>(StringComparer.OrdinalIgnoreCase);
        private ScanResult _lastScan = new ScanResult();
        private DispatcherTimer? _pollTimer;
        private int _isSyncing;
        private int _isScanning;
        private int _rescanRequested;
        private int _consecutiveUiErrors;
        private DateTimeOffset _lastLocalActivityUtc = DateTimeOffset.UtcNow;
        private string? _lastKnownAgyPath;
        private int _pollIntervalMinutes;
        private bool _needsSignIn;
        private volatile bool _isShuttingDown;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            WireGlobalExceptionHandlers();

            string? fixtureDir = GetArgValue(e.Args, "--fixture");
            string? screenshotDir = GetArgValue(e.Args, "--screenshot-dir");
            string? screenshotLabel = GetArgValue(e.Args, "--screenshot-label");
            string? exportIconPath = GetArgValue(e.Args, "--export-icon");
            bool minimized = HasArg(e.Args, "--minimized");

            if (!string.IsNullOrWhiteSpace(exportIconPath))
            {
                IconRenderer.WriteMultiSizeIco(exportIconPath, IconRenderer.BrandNeonPink);
                Shutdown(0);
                return;
            }

            if (!string.IsNullOrWhiteSpace(screenshotDir))
            {
                AppLogger.Configure(screenshotDir);
                RunScreenshotMode(fixtureDir, screenshotDir, screenshotLabel ?? "state");
                return;
            }

            AppLogger.Configure(null);
            _singleInstanceMutex = new Mutex(true, @"Local\NeUsageMonitorSingleton", out bool createdNew);
            _ownsMutex = createdNew;
            if (!createdNew)
            {
                AppLogger.Info("Startup", "Another Neon instance is already running; exiting duplicate launch");
                Shutdown(0);
                return;
            }

            AppLogger.Info("Startup", $"Neon starting (minimized={minimized}, fixture={!string.IsNullOrWhiteSpace(fixtureDir)})");

            _store = new LocalStore(fixtureDir);
            if (!string.IsNullOrWhiteSpace(fixtureDir)) AppLogger.Configure(fixtureDir);
            _scanner = new TranscriptScanner();
            _agyClient = new AgyQuotaClient();

            _settings = _store.LoadSettings();
            if (!string.IsNullOrWhiteSpace(fixtureDir))
            {
                string brainSub = Path.Combine(fixtureDir, "brain");
                if (Directory.Exists(brainSub)) _settings.TranscriptsRoot = brainSub;
            }
            _snapshots = _store.LoadSnapshots();
            _ledger = _store.LoadLifetimeLedger();
            _lastKnownAgyPath = _agyClient.FindAgyExecutable(_settings.AgyPathOverride);

            _mainWindow = new MainWindow();
            _mainWindow.ApplySettings(_settings);
            _mainWindow.RefreshRequested += () => _ = RefreshAllSafelyAsync(bypassCooldown: true);
            _mainWindow.SettingsChanged += OnSettingsChanged;
            _mainWindow.QuitRequested += ExitApp;

            _trayMenu = new TrayContextMenuWindow();
            _trayMenu.TogglePopoverRequested += () =>
            {
                if (!_isShuttingDown) _mainWindow.TogglePopoverNearTray();
            };
            _trayMenu.RefreshRequested += () => _ = RefreshAllSafelyAsync(bypassCooldown: true);
            _trayMenu.TogglePinRequested += () =>
            {
                if (_isShuttingDown) return;
                _settings.IsPinned = !_settings.IsPinned;
                _store.SaveSettings(_settings);
                _mainWindow.ApplySettings(_settings);
                RecomputeAndBind();
            };
            _trayMenu.QuitRequested += ExitApp;

            _trayHost = new TrayHost();
            _trayHost.LeftMouseDownRequested += () => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isShuttingDown) _mainWindow.NotifyTrayLeftMouseDown();
            }));
            _trayHost.TogglePopoverRequested += () => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isShuttingDown) return;
                if (_trayMenu.IsVisible) _trayMenu.Hide();
                _mainWindow.TogglePopoverNearTray();
            }));
            _trayHost.ContextMenuRequested += cursorPx => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isShuttingDown) return;
                _trayMenu.ShowAtCursor(cursorPx, _mainWindow.IsVisible, _settings.IsPinned);
            }));

            // Initial local scan runs synchronously once so first paint already shows real numbers
            RunLocalScanSync();
            RecomputeAndBind();

            _scanner.StartWatching(_settings.TranscriptsRoot, () =>
            {
                if (!_isShuttingDown)
                {
                    _ = RunLocalScanBackgroundAsync();
                }
            });

            SetupPollTimer();

            if (!minimized)
            {
                _mainWindow.ShowPopoverNearTray();
            }

            if (string.IsNullOrWhiteSpace(fixtureDir))
            {
                _ = TrySyncAgySafelyAsync(bypassCooldown: true);
            }
        }

        private void WireGlobalExceptionHandlers()
        {
            DispatcherUnhandledException += (_, args) =>
            {
                _consecutiveUiErrors++;
                AppLogger.Error("UnhandledUI", $"Dispatcher exception #{_consecutiveUiErrors}", args.Exception);
                if (_consecutiveUiErrors <= 5)
                {
                    args.Handled = true;
                }
                else
                {
                    AppLogger.Error("UnhandledUI", "Too many consecutive UI exceptions; allowing process exit");
                }
            };

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                var ex = args.ExceptionObject as Exception;
                AppLogger.Error("UnhandledDomain", $"AppDomain exception (terminating={args.IsTerminating})", ex);
            };

            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                AppLogger.Error("UnobservedTask", "Background task exception observed", args.Exception);
                args.SetObserved();
            };
        }

        private void RunScreenshotMode(string? fixtureDir, string screenshotDir, string label)
        {
            Directory.CreateDirectory(screenshotDir);

            // Render enlarged icon meter verification matrix once (or on "icons" label)
            if (string.Equals(label, "icons", StringComparison.OrdinalIgnoreCase))
            {
                RenderIconMatrix(screenshotDir);
                Shutdown(0);
                return;
            }

            _store = new LocalStore(fixtureDir);
            _scanner = new TranscriptScanner();

            _settings = _store.LoadSettings();
            if (!string.IsNullOrWhiteSpace(fixtureDir))
            {
                string brainSub = Path.Combine(fixtureDir, "brain");
                if (Directory.Exists(brainSub)) _settings.TranscriptsRoot = brainSub;
            }
            _snapshots = _store.LoadSnapshots();
            _ledger = _store.LoadLifetimeLedger();

            RunLocalScanSync();
            var nowUtc = _snapshots.Count > 0 ? _snapshots[_snapshots.Count - 1].CapturedAtUtc : DateTimeOffset.UtcNow;
            var report = AnalyticsEngine.Compute(_lastScan.Events, _lastScan.Sessions, _snapshots, _ledger, _settings, nowUtc);

            _mainWindow = new MainWindow();
            _mainWindow.SetScreenshotMode(true);
            _mainWindow.ApplySettings(_settings);
            _mainWindow.Left = -3200;
            _mainWindow.Top = -3200;
            _mainWindow.Show();

            bool showSignIn = !report.HasQuotaSnapshots && label.Contains("signin", StringComparison.OrdinalIgnoreCase);
            _mainWindow.BindReport(report, null, showSignInHint: showSignIn);
            PumpDispatcher();
            _mainWindow.UpdateLayout();
            PumpDispatcher();
            RenderElementToPng(_mainWindow, Path.Combine(screenshotDir, $"{label}.png"));

            if (string.Equals(label, "critical", StringComparison.OrdinalIgnoreCase))
            {
                // Simulated hover along projected burn-down curve
                double hoverFrac = Math.Min(0.90, report.Weekly.ElapsedCycleFraction + 0.14);
                _mainWindow.SimulateRunwayHover(hoverFrac);
                PumpDispatcher();
                _mainWindow.UpdateLayout();
                PumpDispatcher();
                RenderElementToPng(_mainWindow, Path.Combine(screenshotDir, "hover_runway.png"));
                _mainWindow.SimulateRunwayHover(null);

                // Calibrated Details view
                _mainWindow.SetDetailsOpen(true);
                PumpDispatcher();
                _mainWindow.UpdateLayout();
                PumpDispatcher();
                RenderElementToPng(_mainWindow, Path.Combine(screenshotDir, "details_calibrated.png"));
                _mainWindow.SetDetailsOpen(false);

                // Inline Settings drawer
                _mainWindow.SetSettingsDrawerOpen(true);
                PumpDispatcher();
                _mainWindow.UpdateLayout();
                PumpDispatcher();
                RenderElementToPng(_mainWindow, Path.Combine(screenshotDir, "settings_open.png"));

                // Dark Neon tray right-click menu
                var menuPreview = new TrayContextMenuWindow();
                menuPreview.SetScreenshotMode(true);
                menuPreview.Left = -3200;
                menuPreview.Top = -3200;
                menuPreview.ApplyState(isMainVisible: false, isPinned: true);
                menuPreview.Show();
                PumpDispatcher();
                menuPreview.UpdateLayout();
                PumpDispatcher();
                RenderElementToPng(menuPreview, Path.Combine(screenshotDir, "tray_menu.png"));
                menuPreview.Close();
            }
            else if (string.Equals(label, "calibrating", StringComparison.OrdinalIgnoreCase))
            {
                _mainWindow.SetDetailsOpen(true);
                PumpDispatcher();
                _mainWindow.UpdateLayout();
                PumpDispatcher();
                RenderElementToPng(_mainWindow, Path.Combine(screenshotDir, "details_calibrating.png"));
            }

            _mainWindow.Close();
            Shutdown(0);
        }

        private static void RenderIconMatrix(string screenshotDir)
        {
            double[] fracs = new[] { 1.00, 0.75, 0.42, 0.18, 0.05 };
            System.Drawing.Color[] colors = new[]
            {
                IconRenderer.BrandGreen,
                IconRenderer.BrandGreen,
                IconRenderer.WatchAmber,
                IconRenderer.HighOrange,
                IconRenderer.CriticalRose
            };
            int[] sizes = new[] { 16, 24, 32, 128 };

            // Individual 128px previews for close inspection
            for (int i = 0; i < fracs.Length; i++)
            {
                int pct = (int)Math.Round(fracs[i] * 100);
                using (var bmp = IconRenderer.RenderNeBitmap(128, colors[i], fracs[i]))
                {
                    bmp.Save(Path.Combine(screenshotDir, $"icon_128_{pct}.png"), ImageFormat.Png);
                }
            }
            using (var appBmp = IconRenderer.RenderNeBitmap(128, IconRenderer.BrandNeonPink, null))
            {
                appBmp.Save(Path.Combine(screenshotDir, "icon_128_app.png"), ImageFormat.Png);
            }

            // Combined contact sheet: 16/24/32/128px zoom check + bottom continuous 10% progression strip
            const int cols = 5;
            const int cellW = 152;
            const int rowH = 148;
            int stripH = 112;
            int sheetW = 90 + cols * cellW;
            int sheetH = 44 + sizes.Length * rowH + stripH;

            using (var sheet = new Bitmap(sheetW, sheetH, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(sheet))
            {
                g.Clear(System.Drawing.Color.FromArgb(14, 18, 26));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var font = new Font("Segoe UI", 12f, System.Drawing.FontStyle.Bold))
                using (var subFont = new Font("Segoe UI", 10f, System.Drawing.FontStyle.Regular))
                using (var textBrush = new SolidBrush(System.Drawing.Color.FromArgb(244, 247, 251)))
                using (var mutedBrush = new SolidBrush(System.Drawing.Color.FromArgb(133, 149, 174)))
                {
                    for (int c = 0; c < cols; c++)
                    {
                        int pct = (int)Math.Round(fracs[c] * 100);
                        g.DrawString($"{pct}% left", font, textBrush, 90 + c * cellW + 40, 12);
                    }

                    for (int r = 0; r < sizes.Length; r++)
                    {
                        int sz = sizes[r];
                        int ry = 44 + r * rowH;
                        g.DrawString($"{sz}px", font, textBrush, 18, ry + 54);
                        g.DrawString(sz < 128 ? "(zoom)" : "(native)", subFont, mutedBrush, 14, ry + 74);

                        for (int c = 0; c < cols; c++)
                        {
                            using (var frame = IconRenderer.RenderNeBitmap(sz, colors[c], fracs[c]))
                            {
                                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                                g.PixelOffsetMode = PixelOffsetMode.Half;
                                int drawSize = sz == 128 ? 120 : 108;
                                int dx = 90 + c * cellW + (cellW - drawSize) / 2;
                                int dy = ry + (rowH - drawSize) / 2 - 4;
                                g.DrawImage(frame, new Rectangle(dx, dy, drawSize, drawSize));
                            }
                        }
                    }

                    // Bottom strip proving smooth continuous 1% perimeter ring (rendered in 10% steps)
                    int sy = 44 + sizes.Length * rowH + 8;
                    g.DrawString("Continuous live ring (1% resolution; shown every 10% plus 5%)", subFont, mutedBrush, 18, sy);
                    double[] steps = new[] { 1.0, 0.9, 0.8, 0.7, 0.6, 0.5, 0.4, 0.3, 0.2, 0.1, 0.05 };
                    int stepW = (sheetW - 36) / steps.Length;
                    for (int i = 0; i < steps.Length; i++)
                    {
                        double f = steps[i];
                        var col = f >= 0.60 ? IconRenderer.BrandGreen : f >= 0.35 ? IconRenderer.WatchAmber : f >= 0.15 ? IconRenderer.HighOrange : IconRenderer.CriticalRose;
                        using (var stepFrame = IconRenderer.RenderNeBitmap(32, col, f))
                        {
                            g.InterpolationMode = InterpolationMode.NearestNeighbor;
                            g.PixelOffsetMode = PixelOffsetMode.Half;
                            int dx = 18 + i * stepW + (stepW - 44) / 2;
                            g.DrawImage(stepFrame, new Rectangle(dx, sy + 24, 44, 44));
                            string lbl = $"{Math.Round(f * 100):0}%";
                            var lsz = g.MeasureString(lbl, subFont);
                            g.DrawString(lbl, subFont, mutedBrush, dx + (44 - lsz.Width) * 0.5f, sy + 72);
                        }
                    }
                }
                sheet.Save(Path.Combine(screenshotDir, "icon_matrix.png"), ImageFormat.Png);
            }
        }

        private static void RenderElementToPng(FrameworkElement element, string outputPath)
        {
            int width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
            int height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(element);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write))
            {
                encoder.Save(fs);
            }
        }

        private void PumpDispatcher()
        {
            Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }

        private void RunLocalScanSync()
        {
            try
            {
                var scan = _scanner.Scan(_settings.TranscriptsRoot);
                _lastScan = scan;
                if (_store.MergeSessionsIntoLedger(_ledger, scan.Sessions))
                {
                    _store.SaveLifetimeLedger(_ledger);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Scan", "Initial local scan failed", ex);
            }
        }

        private async Task RunLocalScanBackgroundAsync()
        {
            if (_isShuttingDown) return;
            if (Interlocked.Exchange(ref _isScanning, 1) == 1)
            {
                Interlocked.Exchange(ref _rescanRequested, 1);
                return;
            }

            try
            {
                do
                {
                    Interlocked.Exchange(ref _rescanRequested, 0);
                    string root = _settings.TranscriptsRoot;
                    var scan = await Task.Run(() => _scanner.Scan(root)).ConfigureAwait(false);
                    if (_isShuttingDown) return;

                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_isShuttingDown) return;
                        if (scan.Events.Count > _lastScan.Events.Count || scan.FilesScanned > 0)
                        {
                            _lastLocalActivityUtc = DateTimeOffset.UtcNow;
                        }
                        _lastScan = scan;
                        if (_store.MergeSessionsIntoLedger(_ledger, scan.Sessions))
                        {
                            PersistLedgerBackground();
                        }
                        RecomputeAndBind();
                    });
                }
                while (!_isShuttingDown && Interlocked.Exchange(ref _rescanRequested, 0) == 1);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Scan", "Background transcript scan failed", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _isScanning, 0);
            }
        }

        private void RecomputeAndBind()
        {
            if (_isShuttingDown) return;
            try
            {
                var report = AnalyticsEngine.Compute(_lastScan.Events, _lastScan.Sessions, _snapshots, _ledger, _settings, DateTimeOffset.UtcNow);
                _mainWindow.BindReport(report, _lastKnownAgyPath, showSignInHint: _needsSignIn);
                _trayHost?.Update(report, _settings);
                _consecutiveUiErrors = 0;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Bind", "Failed to recompute or bind usage report", ex);
            }
        }

        private void SetupPollTimer()
        {
            int intervalMinutes = Math.Max(3, _settings.PollIntervalMinutes);
            if (_pollTimer != null && _pollIntervalMinutes == intervalMinutes)
            {
                return;
            }
            _pollIntervalMinutes = intervalMinutes;
            _pollTimer?.Stop();
            _pollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMinutes(intervalMinutes)
            };
            _pollTimer.Tick += (_, __) =>
            {
                // Activity-aware conservative backoff: when popover is closed and idle >= 15m, poll every 15m instead of 5m
                bool windowVisible = _mainWindow.IsVisible;
                var idleFor = DateTimeOffset.UtcNow - _lastLocalActivityUtc;
                var sinceLastSnap = _snapshots.Count > 0
                    ? DateTimeOffset.UtcNow - _snapshots[_snapshots.Count - 1].CapturedAtUtc
                    : TimeSpan.MaxValue;
                if (!windowVisible && idleFor >= TimeSpan.FromMinutes(15) && sinceLastSnap < TimeSpan.FromMinutes(15))
                {
                    return;
                }
                _ = RefreshAllSafelyAsync(bypassCooldown: false);
            };
            _pollTimer.Start();
        }

        private async Task RefreshAllSafelyAsync(bool bypassCooldown)
        {
            if (_isShuttingDown) return;
            try
            {
                await RunLocalScanBackgroundAsync();
                await TrySyncAgySafelyAsync(bypassCooldown);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Refresh", "Refresh cycle failed", ex);
            }
        }

        private async Task TrySyncAgySafelyAsync(bool bypassCooldown)
        {
            if (_isShuttingDown) return;
            if (Interlocked.Exchange(ref _isSyncing, 1) == 1) return;

            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!_isShuttingDown) _mainWindow.SetSyncState(true);
                });

                AppLogger.Info("AgySync", $"Starting quota fetch (bypassCooldown={bypassCooldown})");
                var result = await _agyClient.FetchUsageAsync(_settings.AgyPathOverride, bypassCooldown).ConfigureAwait(false);
                if (_isShuttingDown) return;

                string? syncNote = null;
                bool? nextNeedsSignIn = null;
                if (result.Success && result.Snapshot != null)
                {
                    AppLogger.Info("AgySync", result.Message);
                    nextNeedsSignIn = false;
                }
                else
                {
                    AppLogger.Warn("AgySync", result.Message);
                    if (result.Message.IndexOf("sign in", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        result.Message.IndexOf("login", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        result.Message.IndexOf("auth", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        nextNeedsSignIn = true;
                        syncNote = "Sync issue: sign in to agy CLI";
                    }
                    else if (!result.RateLimited)
                    {
                        syncNote = "Sync issue: " + result.Message;
                    }
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isShuttingDown) return;
                    if (!string.IsNullOrWhiteSpace(result.AgyPath)) _lastKnownAgyPath = result.AgyPath;
                    if (nextNeedsSignIn.HasValue) _needsSignIn = nextNeedsSignIn.Value;
                    if (result.Success && result.Snapshot != null)
                    {
                        _snapshots.Add(result.Snapshot);
                        if (_snapshots.Count > LocalStore.MaxStoredSnapshots)
                        {
                            _snapshots.Sort((a, b) => a.CapturedAtUtc.CompareTo(b.CapturedAtUtc));
                            _snapshots.RemoveRange(0, _snapshots.Count - LocalStore.MaxStoredSnapshots);
                        }
                        PersistSnapshotsBackground();
                    }
                    _mainWindow.SetSyncState(false, syncNote);
                    RecomputeAndBind();
                });
            }
            catch (Exception ex)
            {
                AppLogger.Error("AgySync", "Unhandled exception during agy sync", ex);
                try
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!_isShuttingDown) _mainWindow.SetSyncState(false, "Sync issue: check app.log");
                    });
                }
                catch { }
            }
            finally
            {
                Interlocked.Exchange(ref _isSyncing, 0);
            }
        }

        private void PersistSnapshotsBackground()
        {
            var copy = new List<QuotaSnapshot>(_snapshots);
            _ = Task.Run(() =>
            {
                try { _store.SaveSnapshots(copy); }
                catch (Exception ex) { AppLogger.Error("Store", "Background snapshot save failed", ex); }
            });
        }

        private void PersistLedgerBackground()
        {
            var copy = new Dictionary<string, SessionLedgerEntry>(_ledger.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _ledger)
            {
                var e = kv.Value;
                copy[kv.Key] = new SessionLedgerEntry
                {
                    SessionId = e.SessionId,
                    Title = e.Title,
                    FirstActivityUtc = e.FirstActivityUtc,
                    LastActivityUtc = e.LastActivityUtc,
                    RequestCount = e.RequestCount,
                    InputTokens = e.InputTokens,
                    CacheReadTokens = e.CacheReadTokens,
                    OutputTokens = e.OutputTokens,
                    PrimaryModel = e.PrimaryModel
                };
            }
            _ = Task.Run(() =>
            {
                try { _store.SaveLifetimeLedger(copy); }
                catch (Exception ex) { AppLogger.Error("Store", "Background ledger save failed", ex); }
            });
        }

        private void OnSettingsChanged(AppSettings updated)
        {
            try
            {
                _settings = updated;
                _store.SaveSettings(_settings);
                SetupPollTimer();
                RecomputeAndBind();
            }
            catch (Exception ex)
            {
                AppLogger.Error("Settings", "Failed to save or apply settings", ex);
            }
        }

        private void ExitApp()
        {
            if (_isShuttingDown) return;
            _isShuttingDown = true;
            AppLogger.Info("Shutdown", "User requested exit");
            CleanupResources();
            Shutdown(0);
        }

        private void CleanupResources()
        {
            try { _pollTimer?.Stop(); } catch { }
            try { _scanner?.Dispose(); } catch { }
            try { _trayMenu?.Close(); } catch { }
            try { _trayHost?.Dispose(); } catch { }
            if (_ownsMutex && _singleInstanceMutex != null)
            {
                try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                _ownsMutex = false;
            }
            try { _singleInstanceMutex?.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _isShuttingDown = true;
            AppLogger.Info("Shutdown", $"Process exiting with code {e.ApplicationExitCode}");
            CleanupResources();
            base.OnExit(e);
        }

        private static string? GetArgValue(string[] args, string flag)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }
            return null;
        }

        private static bool HasArg(string[] args, string flag)
        {
            foreach (string a in args)
            {
                if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
