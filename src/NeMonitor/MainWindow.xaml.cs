using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NeMonitor.Models;
using NeMonitor.Services;

namespace NeMonitor
{
    public partial class MainWindow : Window
    {
        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;
        private const int DWMWA_BORDER_COLOR = 34;

        private AppSettings _settings = new AppSettings();
        private UsageReport _currentReport = new UsageReport();
        private string? _agyPath;
        private bool _isScreenshotMode;
        private bool _isSettingsOpen;
        private bool _isDetailsOpen;
        private bool _isSyncing;
        private bool _hasBeenDragged;
        private string? _lastSyncMessage;
        private DateTime _suppressDeactivateUntilUtc = DateTime.MinValue;
        private DateTime _lastDeactivatedHideUtc = DateTime.MinValue;
        private bool _suppressNextTrayLeftUp;

        public event Action? RefreshRequested;
        public event Action<AppSettings>? SettingsChanged;
        public event Action? QuitRequested;

        public MainWindow()
        {
            InitializeComponent();
            SourceInitialized += (_, __) => ApplyDwmChrome();
            SizeChanged += (_, __) =>
            {
                if (IsVisible && !_hasBeenDragged && !_isScreenshotMode)
                {
                    PositionNearTray();
                }
            };
        }

        private void ApplyDwmChrome()
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                int roundPref = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPref, sizeof(int));
                int borderColor = 0x002A201B; // #1B202A in BGR
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("MainWindow", "DWM attribute apply failed", ex);
            }
        }

        public void SetScreenshotMode(bool enabled)
        {
            _isScreenshotMode = enabled;
        }

        public void SetDetailsOpen(bool open)
        {
            _isDetailsOpen = open;
            PrimaryView.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
            DetailsView.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            DetailsToggleBtn.Content = open ? "Overview" : "Details";
            DetailsToggleBtn.ToolTip = open ? "Back to main overview" : "View pace math, local tokens, and hourly drain";
        }

        public void SimulateRunwayHover(double? cycleFraction)
        {
            RunwayGraph.SetSimulatedHoverFraction(cycleFraction);
        }

        public void SetSettingsDrawerOpen(bool open)
        {
            _isSettingsOpen = open;
            SettingsOverlay.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            _suppressDeactivateUntilUtc = DateTime.UtcNow.AddMilliseconds(250);
            GearBtn.Background = open ? GetBrush("BgElevated") : Brushes.Transparent;
        }

        public void SetSyncState(bool isSyncing, string? statusMessage = null)
        {
            _isSyncing = isSyncing;
            _lastSyncMessage = statusMessage;
            RefreshBtn.IsEnabled = !isSyncing;
            UpdateHeaderState();
        }

        public void ApplySettings(AppSettings settings)
        {
            _settings = settings;
            SwitchPin.IsChecked = settings.IsPinned;
            SwitchStartup.IsChecked = settings.LaunchAtStartup;
            RadioTrayWeekly.IsChecked = settings.TrayPrimaryMetric != "5-hour";
            RadioTrayFive.IsChecked = settings.TrayPrimaryMetric == "5-hour";
            UpdateHeaderState();
        }

        public void BindReport(UsageReport report, string? agyPath, bool showSignInHint = false)
        {
            _currentReport = report;
            if (!string.IsNullOrWhiteSpace(agyPath)) _agyPath = agyPath;

            var primary = _settings.TrayPrimaryMetric == "5-hour" ? report.FiveHour : report.Weekly;
            var iconAccent = primary.HasData ? TrayHost.SeverityToColor(primary.Severity) : IconRenderer.BrandNeonPink;
            double? iconFrac = primary.HasData ? Math.Max(0.0, Math.Min(1.0, primary.RemainingPercent / 100.0)) : (double?)null;
            HeaderIconImage.Source = IconRenderer.CreateWpfBadgeSource(64, iconAccent, iconFrac);

            // Hide model group switcher unless 2+ groups actually have recorded usage
            DrawerGroupSection.Visibility = report.HasMultipleActiveGroups ? Visibility.Visible : Visibility.Collapsed;
            if (report.HasMultipleActiveGroups)
            {
                bool isGemini = string.Equals(report.SelectedGroupId, "gemini-models", StringComparison.OrdinalIgnoreCase);
                RadioGroupGemini.IsChecked = isGemini;
                RadioGroupOther.IsChecked = !isGemini;
                string? otherId = report.AvailableGroupIds.FirstOrDefault(id => !string.Equals(id, "gemini-models", StringComparison.OrdinalIgnoreCase));
                if (otherId != null && report.AvailableGroupLabels.TryGetValue(otherId, out string? otherDesc))
                {
                    RadioGroupOther.Content = Formatters.ShortGroupName(otherDesc);
                }
            }
            DrawerSignInBtn.Visibility = showSignInHint ? Visibility.Visible : Visibility.Collapsed;

            BindPrimaryFace(report, showSignInHint);
            BindDetailsView(report);
            UpdateHeaderState();
        }

        private void BindPrimaryFace(UsageReport report, bool showSignInHint)
        {
            var w = report.Weekly;
            var f = report.FiveHour;

            if (!w.HasData)
            {
                HeroPctText.Text = "--";
                HeroPctSuffix.Visibility = Visibility.Collapsed;
                HeroStatusText.Text = showSignInHint ? "Sign in needed" : "Syncing";
                HeroStatusText.Foreground = GetBrush("BrandNeon");
                HeroResetText.Text = string.Empty;
                RunwayGraph.Projection = null;
                RunwayGraph.AccentColor = ToMediaColor(IconRenderer.BrandNeonPink);
                SignInBanner.Visibility = showSignInHint ? Visibility.Visible : Visibility.Collapsed;
                ActionRow.Visibility = Visibility.Collapsed;
            }
            else
            {
                SignInBanner.Visibility = Visibility.Collapsed;
                ActionRow.Visibility = Visibility.Visible;

                var accentColor = ToMediaColor(TrayHost.SeverityToColor(w.Severity));
                var accentBrush = SeverityBrush(w.Severity);

                HeroPctText.Text = Formatters.Percent(w.RemainingPercent, 0);
                HeroPctSuffix.Visibility = Visibility.Visible;
                HeroStatusText.Text = w.ShortStatusHeadline;
                HeroStatusText.Foreground = accentBrush;
                HeroResetText.Text = w.ResetTimeUtc.HasValue
                    ? $"Resets {Formatters.ShortDayClock(w.ResetTimeUtc.Value)}"
                    : string.Empty;

                RunwayGraph.AccentColor = accentColor;
                RunwayGraph.Projection = w;

                PaceLeftLabel.Text = w.PaceLeftLabel;
                PaceLeftValue.Text = w.PaceLeftValue;
                ActionLabel.Text = w.ActionLabel;
                ActionValue.Text = w.ActionValue;
                ActionValue.Foreground = accentBrush;
            }

            if (!f.HasData)
            {
                FiveHourPctText.Text = "--";
                FiveHourResetText.Text = "Waiting for sync";
                FiveHourMeter.HasData = false;
                FiveHourMeter.RemainingPercent = 0;
            }
            else
            {
                FiveHourPctText.Text = Formatters.Percent(f.RemainingPercent, 0);
                FiveHourMeter.HasData = true;
                FiveHourMeter.RemainingPercent = f.RemainingPercent;
                FiveHourMeter.AccentColor = RemainingPercentColor(f.RemainingPercent);
                FiveHourResetText.Text = f.ResetTimeUtc.HasValue
                    ? $"Resets {f.ResetTimeUtc.Value.ToLocalTime().ToString("h:mm tt", CultureInfo.InvariantCulture)}"
                    : "Unused";
            }
        }

        private void BindDetailsView(UsageReport report)
        {
            var w = report.Weekly;
            if (w.HasData && w.BurnPercentPerHour > 0.0001)
            {
                DetBurnRate.Text = $"{w.DailyBurnPercent:0.0}% / day ({w.BurnPercentPerHour:0.00}% / hr)";
                DetSafeBudget.Text = w.SafeDailyBudgetPercent.HasValue ? $"{w.SafeDailyBudgetPercent.Value:0.0}% / day" : "--";
            }
            else
            {
                DetBurnRate.Text = "--";
                DetSafeBudget.Text = "--";
            }

            var s = report.TokenSplit;
            DetWeeklyCost.Text = s.IsIndependentEstimate && s.EffectiveTokensPerPercent.HasValue
                ? $"{Formatters.CompactTokens(s.EffectiveTokensPerPercent.Value)} tokens per 1% weekly"
                : "Calibrating";

            // In / Cached / Out table
            DetTodayIn.Text = Formatters.CompactTokens(report.TodayTokens.InputTokens);
            DetTodayCache.Text = Formatters.CompactTokens(report.TodayTokens.CacheReadTokens);
            DetTodayOut.Text = Formatters.CompactTokens(report.TodayTokens.OutputTokens);

            DetAvgIn.Text = Formatters.CompactTokens(report.WeightedDailyInputTokens);
            DetAvgCache.Text = Formatters.CompactTokens(report.WeightedDailyCacheTokens);
            DetAvgOut.Text = Formatters.CompactTokens(report.WeightedDailyOutputTokens);

            Det7dIn.Text = Formatters.CompactTokens(report.SevenDayTokens.InputTokens);
            Det7dCache.Text = Formatters.CompactTokens(report.SevenDayTokens.CacheReadTokens);
            Det7dOut.Text = Formatters.CompactTokens(report.SevenDayTokens.OutputTokens);

            Det30dIn.Text = Formatters.CompactTokens(report.ThirtyDayTokens.InputTokens);
            Det30dCache.Text = Formatters.CompactTokens(report.ThirtyDayTokens.CacheReadTokens);
            Det30dOut.Text = Formatters.CompactTokens(report.ThirtyDayTokens.OutputTokens);

            DetLifeIn.Text = Formatters.CompactTokens(report.LifetimeTokens.InputTokens);
            DetLifeCache.Text = Formatters.CompactTokens(report.LifetimeTokens.CacheReadTokens);
            DetLifeOut.Text = Formatters.CompactTokens(report.LifetimeTokens.OutputTokens);

            // Normalized hourly drain (task-size adjusted: weekly quota % per 1M effective tokens)
            if (report.CanCompareDrainByHour && report.LowestCostActiveHour.HasValue && report.HighestCostActiveHour.HasValue)
            {
                DrainCalibratedPanel.Visibility = Visibility.Visible;
                DrainCalibratingRow.Visibility = Visibility.Collapsed;
                DetLightestHour.Text = $"{Formatters.Hour12(report.LowestCostActiveHour.Value)} ({report.LowestCostMultiplier:0.0}x avg)";
                DetHeaviestHour.Text = $"{Formatters.Hour12(report.HighestCostActiveHour.Value)} ({report.HighestCostMultiplier:0.0}x avg)";
            }
            else
            {
                DrainCalibratedPanel.Visibility = Visibility.Collapsed;
                DrainCalibratingRow.Visibility = Visibility.Visible;
                int have = Math.Min(6, report.ActiveDrainSampleCount);
                DetDrainStatus.Text = $"Calibrating ({have} of 6 active hours)";
            }
        }

        private void UpdateHeaderState()
        {
            bool hasIssue = !string.IsNullOrWhiteSpace(_lastSyncMessage) &&
                            _lastSyncMessage!.StartsWith("Sync issue:", StringComparison.OrdinalIgnoreCase);

            if (hasIssue)
            {
                SyncWarningBanner.Visibility = Visibility.Visible;
                SyncWarningText.Text = _lastSyncMessage;
            }
            else if (_currentReport.LastSnapshotUtc.HasValue && (_currentReport.ComputedAtUtc - _currentReport.LastSnapshotUtc.Value).TotalMinutes >= 30.0)
            {
                var age = _currentReport.ComputedAtUtc - _currentReport.LastSnapshotUtc.Value;
                SyncWarningBanner.Visibility = Visibility.Visible;
                SyncWarningText.Text = $"Last synced {Formatters.DurationShort(age)} ago";
            }
            else
            {
                SyncWarningBanner.Visibility = Visibility.Collapsed;
            }

            if (_isSyncing)
            {
                HeaderStateText.Text = "Syncing";
            }
            else if (_settings.IsPinned)
            {
                HeaderStateText.Text = "Pinned";
            }
            else if (_currentReport.LastSnapshotUtc.HasValue)
            {
                var age = _currentReport.ComputedAtUtc - _currentReport.LastSnapshotUtc.Value;
                HeaderStateText.Text = age.TotalMinutes >= 2.0 ? $"{Formatters.DurationShort(age)} ago" : string.Empty;
            }
            else
            {
                HeaderStateText.Text = string.Empty;
            }
        }

        public void NotifyTrayLeftMouseDown()
        {
            if (IsVisible)
            {
                SetSettingsDrawerOpen(false);
                Hide();
                _suppressNextTrayLeftUp = true;
                AppLogger.Info("Window", "Hidden via tray click");
            }
            else if ((DateTime.UtcNow - _lastDeactivatedHideUtc).TotalMilliseconds < 350)
            {
                _suppressNextTrayLeftUp = true;
            }
            else
            {
                _suppressNextTrayLeftUp = false;
            }
        }

        public void TogglePopoverNearTray()
        {
            if (_suppressNextTrayLeftUp)
            {
                _suppressNextTrayLeftUp = false;
                return;
            }
            if (IsVisible)
            {
                SetSettingsDrawerOpen(false);
                Hide();
                AppLogger.Info("Window", "Hidden via tray click");
                return;
            }
            ShowPopoverNearTray();
        }

        public void ShowPopoverNearTray()
        {
            _suppressDeactivateUntilUtc = DateTime.UtcNow.AddMilliseconds(350);
            PositionNearTray();
            Show();
            UpdateLayout();
            PositionNearTray();
            Activate();
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
            AppLogger.Info("Window", "Shown near tray");
        }

        public void PositionNearTray()
        {
            var work = SystemParameters.WorkArea;
            double h = ActualHeight > 100 ? ActualHeight : Height;
            if (double.IsNaN(h) || h < 100) h = 360;
            Left = work.Right - Width - 12;
            Top = work.Bottom - h - 12;
            if (Left < work.Left + 4) Left = work.Left + 4;
            if (Top < work.Top + 4) Top = work.Top + 4;
        }

        private void OnDetailsToggleClick(object sender, RoutedEventArgs e)
        {
            _suppressDeactivateUntilUtc = DateTime.UtcNow.AddMilliseconds(250);
            SetDetailsOpen(!_isDetailsOpen);
        }

        private void OnGearClick(object sender, RoutedEventArgs e)
        {
            SetSettingsDrawerOpen(!_isSettingsOpen);
        }

        private void OnCloseDrawerClick(object sender, RoutedEventArgs e)
        {
            SetSettingsDrawerOpen(false);
        }

        private void OnOverlayScrimClick(object sender, MouseButtonEventArgs e)
        {
            SetSettingsDrawerOpen(false);
        }

        private void OnSelectGeminiGroup(object sender, RoutedEventArgs e)
        {
            _settings.SelectedGroupId = "gemini-models";
            SettingsChanged?.Invoke(_settings);
        }

        private void OnSelectOtherGroup(object sender, RoutedEventArgs e)
        {
            string? other = _currentReport.AvailableGroupIds
                .FirstOrDefault(id => !string.Equals(id, "gemini-models", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(other))
            {
                _settings.SelectedGroupId = other!;
                SettingsChanged?.Invoke(_settings);
            }
        }

        private void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            _suppressDeactivateUntilUtc = DateTime.UtcNow.AddMilliseconds(300);
            RefreshRequested?.Invoke();
        }

        private void OnTogglePinClick(object sender, RoutedEventArgs e)
        {
            _settings.IsPinned = SwitchPin.IsChecked == true;
            if (!_settings.IsPinned) _hasBeenDragged = false;
            UpdateHeaderState();
            SettingsChanged?.Invoke(_settings);
        }

        private void OnTrayWeeklyClick(object sender, RoutedEventArgs e)
        {
            _settings.TrayPrimaryMetric = "weekly";
            SettingsChanged?.Invoke(_settings);
        }

        private void OnTrayFiveClick(object sender, RoutedEventArgs e)
        {
            _settings.TrayPrimaryMetric = "5-hour";
            SettingsChanged?.Invoke(_settings);
        }

        private void OnToggleStartupClick(object sender, RoutedEventArgs e)
        {
            _settings.LaunchAtStartup = SwitchStartup.IsChecked == true;
            LocalStore.SetLaunchAtStartup(_settings.LaunchAtStartup);
            SettingsChanged?.Invoke(_settings);
        }

        private void OnSignInClick(object sender, RoutedEventArgs e)
        {
            try
            {
                string exe = string.IsNullOrWhiteSpace(_agyPath) ? "agy" : _agyPath!;
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/k \"\"{exe}\" login\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppLogger.Warn("MainWindow", "Failed to launch agy login", ex);
            }
        }

        private void OnQuitClick(object sender, RoutedEventArgs e)
        {
            QuitRequested?.Invoke();
        }

        private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left && e.LeftButton == MouseButtonState.Pressed && _settings.IsPinned)
            {
                try
                {
                    DragMove();
                    _hasBeenDragged = true;
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        private void OnWindowDeactivated(object sender, EventArgs e)
        {
            bool keepOpen = _settings.IsPinned || _isScreenshotMode || DateTime.UtcNow < _suppressDeactivateUntilUtc;
            if (keepOpen) return;

            if (IsVisible)
            {
                AppLogger.Info("Window", $"Deactivated (settingsOpen={_isSettingsOpen}, syncing={_isSyncing}); hiding popover");
                SetSettingsDrawerOpen(false);
                Hide();
                _lastDeactivatedHideUtc = DateTime.UtcNow;
            }
        }

        private void OnWindowKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (_isSettingsOpen)
                {
                    SetSettingsDrawerOpen(false);
                    e.Handled = true;
                }
                else if (_isDetailsOpen)
                {
                    SetDetailsOpen(false);
                    e.Handled = true;
                }
                else if (!_settings.IsPinned)
                {
                    Hide();
                    e.Handled = true;
                }
            }
        }

        private Brush SeverityBrush(RunoutSeverity sev)
        {
            switch (sev)
            {
                case RunoutSeverity.GoodToGo: return GetBrush("AccentGood");
                case RunoutSeverity.MildTight: return GetBrush("AccentMild");
                case RunoutSeverity.Watch: return GetBrush("AccentWatch");
                case RunoutSeverity.HighRisk: return GetBrush("AccentHigh");
                case RunoutSeverity.Critical: return GetBrush("AccentCritical");
                default: return GetBrush("BrandNeon");
            }
        }

        private static Color RemainingPercentColor(double remainingPercent)
        {
            if (remainingPercent >= 50.0) return Color.FromRgb(0, 229, 153);   // Green (#00E599)
            if (remainingPercent >= 25.0) return Color.FromRgb(251, 191, 36);  // Yellow (#FBBF24)
            if (remainingPercent >= 10.0) return Color.FromRgb(251, 146, 60);  // Orange (#FB923C)
            return Color.FromRgb(255, 59, 107);                                // Red (#FF3B6B)
        }

        private static Color ToMediaColor(System.Drawing.Color c) => Color.FromRgb(c.R, c.G, c.B);

        private Brush GetBrush(string key)
        {
            return TryFindResource(key) is Brush b ? b : Brushes.Gray;
        }
    }
}
