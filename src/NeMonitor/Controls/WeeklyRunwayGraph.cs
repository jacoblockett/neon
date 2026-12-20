using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NeMonitor.Models;
using NeMonitor.Services;

namespace NeMonitor.Controls
{
    public enum HoverSnapKind
    {
        None,
        Now,
        ProjectedEnd
    }

    public sealed class WeeklyRunwayGraph : FrameworkElement
    {
        private static readonly FontFamily UiFont = new FontFamily("Segoe UI");
        private static readonly Typeface RegType = new Typeface(UiFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface SemiType = new Typeface(UiFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        private static readonly Brush CanvasBg = FreezeBrush(Color.FromRgb(12, 14, 18));
        private static readonly Pen GuidePen = FreezePen(Color.FromRgb(27, 32, 42), 1.0, null);
        private static readonly Pen BaselinePen = FreezePen(Color.FromRgb(38, 45, 59), 1.0, null);
        private static readonly Pen DayTickPen = FreezePen(Color.FromRgb(42, 49, 64), 1.0, null);
        private static readonly Pen CrosshairPen = FreezePen(Color.FromArgb(145, 243, 246, 250), 1.0, new double[] { 2.0, 2.5 });
        private static readonly Brush TooltipBg = FreezeBrush(Color.FromRgb(21, 25, 34));
        private static readonly Pen TooltipBorder = FreezePen(Color.FromRgb(46, 54, 72), 1.0, null);
        private static readonly Brush AxisTextBrush = FreezeBrush(Color.FromRgb(121, 133, 155));
        private static readonly Brush PrimaryTextBrush = FreezeBrush(Color.FromRgb(243, 246, 250));
        private static readonly Brush WhiteBrush = FreezeBrush(Color.FromRgb(255, 255, 255));
        private static readonly Pen HoverRingPen = FreezePen(Color.FromRgb(243, 246, 250), 1.5, null);

        private Color _cachedAccent;
        private bool _hasCachedAccent;
        private Brush _accentBrush = FreezeBrush(Color.FromRgb(0, 229, 153));
        private Brush _floorBrush = FreezeBrush(Color.FromArgb(165, 0, 229, 153));
        private LinearGradientBrush _areaGrad = null!;
        private Pen _linePen = null!;
        private Pen _projPen = null!;
        private Pen _calloutPen = null!;

        public static readonly DependencyProperty ProjectionProperty =
            DependencyProperty.Register(nameof(Projection), typeof(RunoutProjection), typeof(WeeklyRunwayGraph),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty AccentColorProperty =
            DependencyProperty.Register(nameof(AccentColor), typeof(Color), typeof(WeeklyRunwayGraph),
                new FrameworkPropertyMetadata(Color.FromRgb(0, 229, 153), FrameworkPropertyMetadataOptions.AffectsRender));

        private double? _hoverCycleFrac;
        private HoverSnapKind _hoverSnap = HoverSnapKind.None;
        private double _plotLeft = 2.0;
        private double _plotWidth = 100.0;

        public RunoutProjection? Projection
        {
            get => (RunoutProjection?)GetValue(ProjectionProperty);
            set => SetValue(ProjectionProperty, value);
        }

        public Color AccentColor
        {
            get => (Color)GetValue(AccentColorProperty);
            set => SetValue(AccentColorProperty, value);
        }

        public WeeklyRunwayGraph()
        {
            Cursor = Cursors.Arrow;
            MouseMove += OnMouseMove;
            MouseLeave += (_, __) =>
            {
                if (_hoverCycleFrac.HasValue || _hoverSnap != HoverSnapKind.None)
                {
                    _hoverCycleFrac = null;
                    _hoverSnap = HoverSnapKind.None;
                    InvalidateVisual();
                }
            };
        }

        public static (double CycleFraction, HoverSnapKind Snap) ComputeHoverTarget(
            double mouseX, double plotLeft, double plotWidth, double nowFrac, double endFrac, double snapRadiusPx = 10.0)
        {
            double w = Math.Max(1.0, plotWidth);
            double x = Math.Max(plotLeft, Math.Min(plotLeft + w, mouseX));
            double nowX = plotLeft + nowFrac * w;
            double endX = plotLeft + endFrac * w;
            double dNow = Math.Abs(x - nowX);
            double dEnd = Math.Abs(x - endX);

            if (dNow <= snapRadiusPx && dNow <= dEnd)
            {
                return (nowFrac, HoverSnapKind.Now);
            }
            if (dEnd <= snapRadiusPx)
            {
                return (endFrac, HoverSnapKind.ProjectedEnd);
            }
            return ((x - plotLeft) / w, HoverSnapKind.None);
        }

        private static void GetKeyFractions(RunoutProjection proj, out double nowFrac, out bool runsOutEarly, out double endFrac)
        {
            nowFrac = Math.Max(0.015, Math.Min(0.985, proj.ElapsedCycleFraction));
            runsOutEarly = proj.ProjectedRunoutCycleFraction.HasValue && proj.ProjectedRunoutCycleFraction.Value < 0.998;
            endFrac = runsOutEarly ? Math.Max(nowFrac, Math.Min(0.998, proj.ProjectedRunoutCycleFraction!.Value)) : 1.0;
        }

        public void SetSimulatedHoverFraction(double? cycleFraction)
        {
            _hoverCycleFrac = cycleFraction.HasValue
                ? Math.Max(0.0, Math.Min(1.0, cycleFraction.Value))
                : (double?)null;
            _hoverSnap = HoverSnapKind.None;
            InvalidateVisual();
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            var proj = Projection;
            if (proj == null || !proj.HasData || _plotWidth <= 4.0) return;
            var pt = e.GetPosition(this);
            if (pt.X < _plotLeft - 6.0 || pt.X > _plotLeft + _plotWidth + 6.0 || pt.Y < 0.0 || pt.Y > ActualHeight)
            {
                if (_hoverCycleFrac.HasValue || _hoverSnap != HoverSnapKind.None)
                {
                    _hoverCycleFrac = null;
                    _hoverSnap = HoverSnapKind.None;
                    InvalidateVisual();
                }
                return;
            }

            GetKeyFractions(proj, out double nowFrac, out _, out double endFrac);
            var target = ComputeHoverTarget(pt.X, _plotLeft, _plotWidth, nowFrac, endFrac, 10.0);
            _hoverCycleFrac = target.CycleFraction;
            _hoverSnap = target.Snap;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            double w = ActualWidth;
            double h = ActualHeight;
            if (w <= 80 || h <= 64) return;

            // Ensure full widget bounds are hit-testable across unshaded areas too
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            const double padLeft = 2.0;
            const double padRight = 2.0;
            const double padTop = 10.0;
            const double padBottom = 22.0;

            double plotL = padLeft;
            double plotR = w - padRight;
            double plotT = padTop;
            double plotB = h - padBottom;
            double plotW = Math.Max(10.0, plotR - plotL);
            double plotH = Math.Max(10.0, plotB - plotT);
            _plotLeft = plotL;
            _plotWidth = plotW;

            double MapX(double frac) => plotL + Math.Max(0.0, Math.Min(1.0, frac)) * plotW;
            double MapY(double pct) => plotB - (Math.Max(0.0, Math.Min(100.0, pct)) / 100.0) * plotH;

            // Seamless hardware guide rules directly on the unified chassis (zero double container!)
            double y50 = Math.Round(plotT + plotH * 0.5) + 0.5;
            double y0 = Math.Round(plotB) + 0.5;
            dc.DrawLine(GuidePen, new Point(plotL, y50), new Point(plotR, y50));
            dc.DrawLine(BaselinePen, new Point(plotL, y0), new Point(plotR, y0));

            // 7 subtle daily divider ticks along bottom baseline
            for (int d = 0; d <= 7; d++)
            {
                double tx = Math.Round(plotL + (d / 7.0) * plotW) + 0.5;
                dc.DrawLine(DayTickPen, new Point(tx, y0), new Point(tx, y0 + 3.5));
            }

            var proj = Projection;
            if (proj == null || !proj.HasData)
            {
                var emptyFt = new FormattedText("Waiting for live quota", CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, RegType, 12.0, AxisTextBrush, dpi);
                dc.DrawText(emptyFt, new Point((w - emptyFt.Width) * 0.5, (plotT + plotB - emptyFt.Height) * 0.5));
                return;
            }

            GetKeyFractions(proj, out double nowFrac, out bool runsOutEarly, out double impactFrac);
            EnsureAccentResources(AccentColor);
            double nowX = MapX(nowFrac);
            double nowY = MapY(proj.RemainingPercent);
            double impactX = MapX(impactFrac);

            // Subtle floor line after predicted runout (never shade the empty space above 0%)
            if (runsOutEarly && plotR - impactX > 2.0)
            {
                dc.DrawRectangle(_floorBrush, null, new Rect(impactX, plotB - 0.9, plotR - impactX, 1.8));
            }

            // Build history polyline anchored cleanly at (0, 100%) up to Now
            var history = new List<Point>();
            if (proj.RunwayHistory != null && proj.RunwayHistory.Count >= 2)
            {
                foreach (var pt in proj.RunwayHistory)
                {
                    history.Add(new Point(MapX(pt.CycleFraction), MapY(pt.RemainingPercent)));
                }
            }
            else
            {
                history.Add(new Point(plotL, plotT));
                history.Add(new Point(nowX, nowY));
            }

            // Restraint vertical area fill under actual history curve
            var fillGeo = new StreamGeometry();
            using (var ctx = fillGeo.Open())
            {
                ctx.BeginFigure(new Point(history[0].X, plotB), isFilled: true, isClosed: true);
                for (int i = 0; i < history.Count; i++) ctx.LineTo(history[i], true, false);
                ctx.LineTo(new Point(history[history.Count - 1].X, plotB), true, false);
            }
            fillGeo.Freeze();
            dc.DrawGeometry(_areaGrad, null, fillGeo);

            // Actual trajectory line (crisp 2px vector, zero bloated glow blob!)
            var lineGeo = new StreamGeometry();
            using (var ctx = lineGeo.Open())
            {
                ctx.BeginFigure(history[0], isFilled: false, isClosed: false);
                for (int i = 1; i < history.Count; i++) ctx.LineTo(history[i], true, false);
            }
            lineGeo.Freeze();
            dc.DrawGeometry(null, _linePen, lineGeo);

            // Projected dashed curve from Now to either Impact (0%) or Reset (ProjectedRemainingAtResetPercent)
            if (runsOutEarly)
            {
                DrawForecastCurve(dc, _projPen, proj, nowX, nowY, impactX, plotB, MapX, MapY);
                dc.DrawEllipse(_accentBrush, null, new Point(impactX, plotB), 3.2, 3.2);

                // Zero-collision callout positioned cleanly ABOVE the impact point inside the plot
                if (!_hoverCycleFrac.HasValue && proj.ProjectedRunoutUtc.HasValue)
                {
                    string calloutText = Formatters.ShortDayClock(proj.ProjectedRunoutUtc.Value);
                    var callFt = new FormattedText(calloutText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        SemiType, 10.5, _accentBrush, dpi);

                    double stemTopY = plotB - 18.0;
                    double stemX = Math.Round(impactX) + 0.5;
                    dc.DrawLine(_calloutPen,
                        new Point(stemX, plotB - 3.0), new Point(stemX, stemTopY));

                    double pillW = callFt.Width + 10.0;
                    double pillH = 16.0;
                    double pillX = impactX - pillW * 0.5;
                    if (pillX < plotL) pillX = plotL;
                    if (pillX + pillW > plotR) pillX = plotR - pillW;
                    double pillY = stemTopY - pillH;
                    if (pillY < plotT) pillY = plotT;

                    dc.DrawRoundedRectangle(TooltipBg, _calloutPen,
                        new Rect(pillX, pillY, pillW, pillH), 4.0, 4.0);
                    dc.DrawText(callFt, new Point(pillX + 5.0, pillY + (pillH - callFt.Height) * 0.5));
                }
            }
            else if (proj.BurnPercentPerHour > 0.0001 || proj.ResetTimeUtc.HasValue)
            {
                double endPct = proj.ProjectedRemainingAtResetPercent;
                double endY = MapY(endPct);
                DrawForecastCurve(dc, _projPen, proj, nowX, nowY, plotR, endY, MapX, MapY);
                dc.DrawEllipse(_accentBrush, null, new Point(plotR, endY), 3.0, 3.0);

                if (!_hoverCycleFrac.HasValue)
                {
                    string leftLbl = $"~{Math.Round(endPct):0}%";
                    var leftFt = new FormattedText(leftLbl, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        SemiType, 10.5, _accentBrush, dpi);
                    double ly = endY - leftFt.Height - 5.0;
                    if (ly < plotT) ly = endY + 5.0;
                    dc.DrawText(leftFt, new Point(plotR - leftFt.Width, ly));
                }
            }

            // Clean crisp Now beacon dot (zero giant radial gradient fog!)
            dc.DrawEllipse(CanvasBg, null, new Point(nowX, nowY), 5.0, 5.0);
            dc.DrawEllipse(_accentBrush, null, new Point(nowX, nowY), 3.8, 3.8);
            dc.DrawEllipse(WhiteBrush, null, new Point(nowX, nowY), 1.7, 1.7);

            // Consistent bottom X-axis timestamps: exact cycle start and exact reset time (never colliding!)
            double axisY = plotB + 6.5;
            string startStr = proj.ResetTimeUtc.HasValue
                ? Formatters.ShortDayClock(proj.ResetTimeUtc.Value.AddDays(-7))
                : "Start";
            string resetStr = proj.ResetTimeUtc.HasValue
                ? Formatters.ShortDayClock(proj.ResetTimeUtc.Value)
                : "Reset";

            var startFt = new FormattedText(startStr, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, RegType, 10.5, AxisTextBrush, dpi);
            var resetFt = new FormattedText(resetStr, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, RegType, 10.5, AxisTextBrush, dpi);
            dc.DrawText(startFt, new Point(plotL, axisY));
            dc.DrawText(resetFt, new Point(plotR - resetFt.Width, axisY));

            // Interactive crosshair scrubbing tooltip with magnetic snap points on Now and projected end
            if (_hoverCycleFrac.HasValue)
            {
                double hFrac = _hoverCycleFrac.Value;
                double hx;
                double hy;
                string timeText;
                string valText;

                if (_hoverSnap == HoverSnapKind.Now)
                {
                    hx = nowX;
                    hy = nowY;
                    timeText = "Now";
                    valText = $"{Math.Round(proj.RemainingPercent):0}% left";
                    dc.DrawLine(CrosshairPen, new Point(hx, plotT), new Point(hx, plotB));
                    dc.DrawEllipse(null, HoverRingPen, new Point(hx, hy), 5.5, 5.5);
                }
                else if (_hoverSnap == HoverSnapKind.ProjectedEnd)
                {
                    if (runsOutEarly)
                    {
                        hx = impactX;
                        hy = plotB;
                        timeText = proj.ProjectedRunoutUtc.HasValue
                            ? Formatters.ShortDayClock(proj.ProjectedRunoutUtc.Value)
                            : FormatCycleFractionTime(proj, impactFrac);
                        valText = "Runs out";
                    }
                    else
                    {
                        double endPct = proj.ProjectedRemainingAtResetPercent;
                        hx = plotR;
                        hy = MapY(endPct);
                        timeText = proj.ResetTimeUtc.HasValue
                            ? Formatters.ShortDayClock(proj.ResetTimeUtc.Value)
                            : FormatCycleFractionTime(proj, 1.0);
                        valText = $"~{Math.Round(endPct):0}% left";
                    }
                    dc.DrawLine(CrosshairPen, new Point(hx, plotT), new Point(hx, plotB));
                    dc.DrawEllipse(null, HoverRingPen, new Point(hx, hy), 5.0, 5.0);
                }
                else
                {
                    hx = MapX(hFrac);
                    double hPct = SampleCurvePercent(proj, hFrac, nowFrac, runsOutEarly, impactFrac);
                    hy = MapY(hPct);
                    timeText = FormatCycleFractionTime(proj, hFrac);
                    valText = hPct <= 0.2 ? "Empty" : $"{Math.Round(hPct):0}% left";
                    dc.DrawLine(CrosshairPen, new Point(hx, plotT), new Point(hx, plotB));
                    dc.DrawEllipse(CanvasBg, HoverRingPen, new Point(hx, hy), 3.5, 3.5);
                }

                string pillText = $"{timeText}   {valText}";
                var pillFt = new FormattedText(pillText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    SemiType, 10.5, PrimaryTextBrush, dpi);
                double pillW = pillFt.Width + 14.0;
                double pillH = 18.0;
                double pillX = hx - pillW * 0.5;
                if (pillX < plotL) pillX = plotL;
                if (pillX + pillW > plotR) pillX = plotR - pillW;
                double pillY = 0.0;

                dc.DrawRoundedRectangle(TooltipBg, TooltipBorder, new Rect(pillX, pillY, pillW, pillH), 5.0, 5.0);
                dc.DrawText(pillFt, new Point(pillX + 7.0, pillY + (pillH - pillFt.Height) * 0.5));
            }
        }

        private static void DrawForecastCurve(
            DrawingContext dc,
            Pen pen,
            RunoutProjection proj,
            double startX,
            double startY,
            double endX,
            double endY,
            Func<double, double> mapX,
            Func<double, double> mapY)
        {
            if (proj.RunwayForecast != null && proj.RunwayForecast.Count >= 2)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(new Point(mapX(proj.RunwayForecast[0].CycleFraction), mapY(proj.RunwayForecast[0].RemainingPercent)),
                        isFilled: false, isClosed: false);
                    for (int i = 1; i < proj.RunwayForecast.Count; i++)
                    {
                        var p = proj.RunwayForecast[i];
                        ctx.LineTo(new Point(mapX(p.CycleFraction), mapY(p.RemainingPercent)), true, false);
                    }
                }
                geo.Freeze();
                dc.DrawGeometry(null, pen, geo);
            }
            else
            {
                dc.DrawLine(pen, new Point(startX, startY), new Point(endX, endY));
            }
        }

        private void EnsureAccentResources(Color accent)
        {
            if (_hasCachedAccent && _cachedAccent == accent) return;
            _hasCachedAccent = true;
            _cachedAccent = accent;
            _accentBrush = FreezeBrush(accent);
            _floorBrush = FreezeBrush(Color.FromArgb(165, accent.R, accent.G, accent.B));
            var grad = new LinearGradientBrush(
                Color.FromArgb(44, accent.R, accent.G, accent.B),
                Color.FromArgb(2, accent.R, accent.G, accent.B),
                new Point(0, 0), new Point(0, 1));
            grad.Freeze();
            _areaGrad = grad;
            _linePen = FreezePen(accent, 2.1, null);
            _projPen = FreezePen(Color.FromArgb(220, accent.R, accent.G, accent.B), 1.6, new double[] { 4.5, 3.8 });
            _calloutPen = FreezePen(Color.FromArgb(145, accent.R, accent.G, accent.B), 1.0, null);
        }

        private static double? InterpolateSeries(IReadOnlyList<RunwayPoint>? series, double frac, double minResult = double.NegativeInfinity)
        {
            if (series == null || series.Count < 2) return null;
            for (int i = 0; i < series.Count - 1; i++)
            {
                var a = series[i];
                var b = series[i + 1];
                if (frac >= a.CycleFraction && frac <= b.CycleFraction)
                {
                    double span = Math.Max(0.0001, b.CycleFraction - a.CycleFraction);
                    double t = (frac - a.CycleFraction) / span;
                    return Math.Max(minResult, a.RemainingPercent + (b.RemainingPercent - a.RemainingPercent) * t);
                }
            }
            return Math.Max(minResult, series[series.Count - 1].RemainingPercent);
        }

        private static double SampleCurvePercent(RunoutProjection proj, double frac, double nowFrac, bool runsOutEarly, double impactFrac)
        {
            if (frac <= nowFrac)
            {
                return InterpolateSeries(proj.RunwayHistory, frac)
                    ?? (100.0 + (proj.RemainingPercent - 100.0) * (frac / Math.Max(0.01, nowFrac)));
            }

            if (runsOutEarly && frac >= impactFrac) return 0.0;

            double? fcVal = InterpolateSeries(proj.RunwayForecast, frac, 0.0);
            if (fcVal.HasValue) return fcVal.Value;

            if (runsOutEarly)
            {
                double t = (frac - nowFrac) / Math.Max(0.0001, impactFrac - nowFrac);
                return Math.Max(0.0, proj.RemainingPercent * (1.0 - t));
            }

            double remSpan = Math.Max(0.0001, 1.0 - nowFrac);
            double tp = (frac - nowFrac) / remSpan;
            return Math.Max(0.0, proj.RemainingPercent + (proj.ProjectedRemainingAtResetPercent - proj.RemainingPercent) * tp);
        }

        private static string FormatCycleFractionTime(RunoutProjection proj, double frac)
        {
            if (proj.ResetTimeUtc.HasValue)
            {
                var startUtc = proj.ResetTimeUtc.Value.AddDays(-7);
                var atUtc = startUtc.AddHours(frac * 168.0);
                return Formatters.ShortDayClock(atUtc);
            }
            return $"Day {frac * 7.0:0.0}";
        }

        private static Brush FreezeBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        private static Pen FreezePen(Color c, double width, double[]? dashes)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            var p = new Pen(b, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (dashes != null) p.DashStyle = new DashStyle(dashes, 0);
            p.Freeze();
            return p;
        }
    }
}
