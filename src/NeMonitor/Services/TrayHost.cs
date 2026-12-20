using System;
using System.Drawing;
using System.Windows.Forms;
using NeMonitor.Models;

namespace NeMonitor.Services
{
    public sealed class TrayHost : IDisposable
    {
        private readonly NotifyIcon _notifyIcon;
        private Icon? _currentIcon;
        private Color _lastColor = Color.Empty;
        private int _lastPctBucket = -2;
        private bool _disposed;

        public event Action? LeftMouseDownRequested;
        public event Action? TogglePopoverRequested;
        public event Action<Point>? ContextMenuRequested;

        public TrayHost()
        {
            _currentIcon = IconRenderer.CreateTrayIcon(32, IconRenderer.BrandNeonPink, null);
            _notifyIcon = new NotifyIcon
            {
                Icon = _currentIcon,
                Text = "Neon",
                Visible = true
            };

            _notifyIcon.MouseDown += (_, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    LeftMouseDownRequested?.Invoke();
                }
            };

            _notifyIcon.MouseUp += (_, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    TogglePopoverRequested?.Invoke();
                }
                else if (e.Button == MouseButtons.Right)
                {
                    ContextMenuRequested?.Invoke(Control.MousePosition);
                }
            };
        }

        public void Update(UsageReport report, AppSettings settings)
        {
            if (_disposed) return;
            try
            {
                var primary = settings.TrayPrimaryMetric == "5-hour" ? report.FiveHour : report.Weekly;
                var secondary = settings.TrayPrimaryMetric == "5-hour" ? report.Weekly : report.FiveHour;

                Color accent = primary.HasData ? SeverityToColor(primary.Severity) : IconRenderer.BrandNeonPink;
                double? frac = primary.HasData ? Math.Max(0.0, Math.Min(1.0, primary.RemainingPercent / 100.0)) : (double?)null;
                int pctBucket = frac.HasValue ? (int)Math.Round(frac.Value * 100.0) : -1;

                if (accent != _lastColor || pctBucket != _lastPctBucket)
                {
                    var nextIcon = IconRenderer.CreateTrayIcon(32, accent, frac);
                    _notifyIcon.Icon = nextIcon;
                    _currentIcon?.Dispose();
                    _currentIcon = nextIcon;
                    _lastColor = accent;
                    _lastPctBucket = pctBucket;
                }

                string pText = primary.HasData ? $"{primary.Label} {Formatters.Percent(primary.RemainingPercent, 0)}" : $"{primary.Label} --";
                string sText = secondary.HasData ? $"{secondary.Label} {Formatters.Percent(secondary.RemainingPercent, 0)}" : $"{secondary.Label} --";
                string verdict = primary.HasData ? primary.StatusWord : "Syncing";

                string tip = $"Neon | {pText} left | {sText} left";
                string withVerdict = $"{tip}\n{verdict}";
                if (withVerdict.Length <= 63) tip = withVerdict;
                else if (tip.Length > 63) tip = tip.Substring(0, 63);
                _notifyIcon.Text = tip;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TrayHost", "Tray update failed", ex);
            }
        }

        public static Color SeverityToColor(RunoutSeverity severity)
        {
            switch (severity)
            {
                case RunoutSeverity.GoodToGo: return IconRenderer.BrandGreen;
                case RunoutSeverity.MildTight: return IconRenderer.MildBlue;
                case RunoutSeverity.Watch: return IconRenderer.WatchAmber;
                case RunoutSeverity.HighRisk: return IconRenderer.HighOrange;
                case RunoutSeverity.Critical: return IconRenderer.CriticalRose;
                default: return IconRenderer.BrandNeonPink;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _currentIcon?.Dispose();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TrayHost", "Tray dispose warning", ex);
            }
        }
    }
}
