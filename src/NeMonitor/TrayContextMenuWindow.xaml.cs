using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NeMonitor.Services;

namespace NeMonitor
{
    public partial class TrayContextMenuWindow : Window
    {
        private bool _isScreenshotMode;
        private DateTime _suppressDeactivateUntilUtc = DateTime.MinValue;

        public event Action? TogglePopoverRequested;
        public event Action? RefreshRequested;
        public event Action? TogglePinRequested;
        public event Action? QuitRequested;

        public TrayContextMenuWindow()
        {
            InitializeComponent();
            SourceInitialized += (_, __) => WindowChromeHelper.ApplyRoundedDarkBorder(this, "TrayMenu");
        }

        public void SetScreenshotMode(bool enabled)
        {
            _isScreenshotMode = enabled;
        }

        public void ApplyState(bool isMainVisible, bool isPinned)
        {
            ToggleItemText.Text = isMainVisible ? "Hide Neon" : "Open Neon";
            PinActiveDot.Visibility = isPinned ? Visibility.Visible : Visibility.Collapsed;
        }

        public void ShowAtCursor(System.Drawing.Point cursorPx, bool isMainVisible, bool isPinned)
        {
            ApplyState(isMainVisible, isPinned);
            _suppressDeactivateUntilUtc = DateTime.UtcNow.AddMilliseconds(150);

            var screen = System.Windows.Forms.Screen.FromPoint(cursorPx);
            var work = screen.WorkingArea;

            Show();
            UpdateLayout();

            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            double cx = cursorPx.X / scaleX;
            double cy = cursorPx.Y / scaleY;
            double workLeft = work.Left / scaleX;
            double workTop = work.Top / scaleY;
            double workRight = work.Right / scaleX;
            double workBottom = work.Bottom / scaleY;

            double w = ActualWidth > 20 ? ActualWidth : Width;
            double h = ActualHeight > 20 ? ActualHeight : 150;

            double left = Math.Max(workLeft + 8, Math.Min(cx, workRight - w - 8));
            double top = cy - h - 8;
            if (top < workTop + 8) top = cy + 8;
            top = Math.Max(workTop + 8, Math.Min(top, workBottom - h - 8));

            Left = left;
            Top = top;

            WindowChromeHelper.BringToForeground(this);
        }

        private void OnToggleClick(object sender, RoutedEventArgs e)
        {
            Hide();
            TogglePopoverRequested?.Invoke();
        }

        private void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            Hide();
            RefreshRequested?.Invoke();
        }

        private void OnPinClick(object sender, RoutedEventArgs e)
        {
            Hide();
            TogglePinRequested?.Invoke();
        }

        private void OnQuitClick(object sender, RoutedEventArgs e)
        {
            Hide();
            QuitRequested?.Invoke();
        }

        private void OnMenuDeactivated(object sender, EventArgs e)
        {
            if (_isScreenshotMode || DateTime.UtcNow < _suppressDeactivateUntilUtc) return;
            if (IsVisible) Hide();
        }

        private void OnMenuKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Hide();
                e.Handled = true;
            }
        }
    }
}
