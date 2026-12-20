using System;
using System.Windows;
using System.Windows.Media;

namespace NeMonitor.Controls
{
    public sealed class ContinuousMeterBar : FrameworkElement
    {
        private static readonly Brush TrackBrush = FreezeBrush(Color.FromRgb(28, 34, 46));
        private Color _cachedAccentColor;
        private Brush? _cachedFillBrush;

        public static readonly DependencyProperty RemainingPercentProperty =
            DependencyProperty.Register(nameof(RemainingPercent), typeof(double), typeof(ContinuousMeterBar),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty HasDataProperty =
            DependencyProperty.Register(nameof(HasData), typeof(bool), typeof(ContinuousMeterBar),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty AccentColorProperty =
            DependencyProperty.Register(nameof(AccentColor), typeof(Color), typeof(ContinuousMeterBar),
                new FrameworkPropertyMetadata(Color.FromRgb(0, 229, 153), FrameworkPropertyMetadataOptions.AffectsRender));

        public double RemainingPercent
        {
            get => (double)GetValue(RemainingPercentProperty);
            set => SetValue(RemainingPercentProperty, value);
        }

        public bool HasData
        {
            get => (bool)GetValue(HasDataProperty);
            set => SetValue(HasDataProperty, value);
        }

        public Color AccentColor
        {
            get => (Color)GetValue(AccentColorProperty);
            set => SetValue(AccentColorProperty, value);
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            double w = ActualWidth;
            double h = ActualHeight;
            if (w <= 8 || h <= 4) return;

            double barH = Math.Min(6.0, h);
            double y = (h - barH) * 0.5;
            double r = barH * 0.5;

            dc.DrawRoundedRectangle(TrackBrush, null, new Rect(0, y, w, barH), r, r);

            if (!HasData) return;
            double frac = Math.Max(0.0, Math.Min(1.0, RemainingPercent / 100.0));
            if (frac <= 0.001) return;

            double fillW = Math.Min(w, Math.Max(barH, w * frac));
            var accent = AccentColor;
            if (_cachedFillBrush == null || _cachedAccentColor != accent)
            {
                _cachedAccentColor = accent;
                _cachedFillBrush = FreezeBrush(accent);
            }
            dc.DrawRoundedRectangle(_cachedFillBrush, null, new Rect(0, y, fillW, barH), r, r);
        }

        private static Brush FreezeBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    }
}
