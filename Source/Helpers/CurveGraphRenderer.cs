using HP_Z440_FanControl.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace HP_Z440_FanControl.Helpers
{
    /// <summary>
    /// Renders a stacked dual-pane rolling hardware monitor on a native WPF Canvas:
    /// Top pane = Auto-scaled CPU Temperature (°C), Bottom pane = Auto-scaled detected Fan RPMs
    /// with smooth monotone curves, anti-overlap line separation, gap-aware segments, and hover scrubbing.
    /// </summary>
    public static class CurveGraphRenderer
    {
        #region Palette & Frozen Resources

        public static readonly Color CpuColor = Color.FromRgb(0xF8, 0x71, 0x71);     // #F87171
        public static readonly Color RearColor = Color.FromRgb(0xFB, 0x92, 0x3C);    // #FB923C
        public static readonly Color FrontColor = Color.FromRgb(0x38, 0xBD, 0xF8);   // #38BDF8
        public static readonly Color Mem1Color = Color.FromRgb(0x34, 0xD3, 0x99);    // #34D399
        public static readonly Color Mem2Color = Color.FromRgb(0x2D, 0xD4, 0xBF);    // #2DD4BF
        public static readonly Color CpuTempColor = Color.FromRgb(0xA7, 0x8B, 0xFA); // #A78BFA

        public static readonly Brush CpuBrush = CreateFrozenBrush(CpuColor);
        public static readonly Brush RearBrush = CreateFrozenBrush(RearColor);
        public static readonly Brush FrontBrush = CreateFrozenBrush(FrontColor);
        public static readonly Brush Mem1Brush = CreateFrozenBrush(Mem1Color);
        public static readonly Brush Mem2Brush = CreateFrozenBrush(Mem2Color);
        public static readonly Brush CpuTempBrush = CreateFrozenBrush(CpuTempColor);

        private static readonly Brush GridLineBrush = CreateFrozenBrush(Color.FromRgb(0x23, 0x23, 0x28));
        private static readonly Brush DividerBrush = CreateFrozenBrush(Color.FromRgb(0x2E, 0x2E, 0x36));
        private static readonly Brush AxisTextBrush = CreateFrozenBrush(Color.FromRgb(0x8E, 0x8E, 0x96));
        private static readonly Brush PaneTitleBrush = CreateFrozenBrush(Color.FromRgb(0x71, 0x71, 0x7A));
        private static readonly Brush TempAxisTextBrush = CreateFrozenBrush(Color.FromRgb(0xA7, 0x8B, 0xFA));
        private static readonly Brush CrosshairBrush = CreateFrozenBrush(Color.FromArgb(0xB8, 0xE4, 0xE4, 0xE7));
        private static readonly Brush DotRingBrush = CreateFrozenBrush(Color.FromRgb(0x12, 0x12, 0x15));
        private static readonly Brush TooltipBgBrush = CreateFrozenBrush(Color.FromArgb(0xEE, 0x18, 0x18, 0x1C));
        private static readonly Brush TooltipBorderBrush = CreateFrozenBrush(Color.FromRgb(0x3F, 0x3F, 0x46));
        private static readonly Brush TooltipTextBrush = CreateFrozenBrush(Color.FromRgb(0xF4, 0xF4, 0xF5));
        private static readonly Brush TooltipSubtleBrush = CreateFrozenBrush(Color.FromRgb(0xA1, 0xA1, 0xAA));

        private static readonly LinearGradientBrush TempAreaBrush = CreateFrozenTempAreaBrush();
        private static readonly DoubleCollection DividerDashPattern = CreateFrozenDashCollection(2.0, 4.0);
        private static readonly DoubleCollection CrosshairDashPattern = CreateFrozenDashCollection(2.0, 2.0);

        #endregion

        #region Constants

        private const double LeftPad = 42.0;          // Room for RPM & °C labels on the left
        private const double RightPad = 10.0;
        private const double TopPad = 8.0;
        private const double PaneGap = 14.0;          // Visual break between Temp and RPM panes
        private const double BottomPad = 18.0;        // Time axis labels
        private const double TimeLabelWidth = 42.0;   // Wide enough for "-600s" without clipping
        private const double MinLineSepPx = 3.0;      // Minimum vertical separation so identical RPMs stay distinct

        private const double MinPlotWidth = 20.0;
        private const double MinUsableHeight = 40.0;
        private const double TempPaneHeightRatio = 0.36;
        private const double MinTempPaneHeight = 34.0;
        private const double MinRpmPaneHeight = 46.0;

        private const double DefaultMinTempC = 30.0;
        private const double DefaultMaxTempC = 50.0;
        private const double MinTempAxisC = 20.0;
        private const double MaxTempAxisC = 100.0;
        private const double MinTempSpanC = 20.0;
        private const double TempAxisStepC = 5.0;

        private const double DefaultMinRpm = 0.0;
        private const double DefaultMaxRpm = 2000.0;
        private const double RpmPadAmount = 150.0;
        private const double HighRpmStepThreshold = 3000.0;
        private const double MinRpmSpan = 600.0;

        private const double EndpointDotSize = 5.0;
        private const double HoverDotSize = 6.5;
        private const double HoverHitMarginPx = 8.0;
        private const double FallbackTooltipWidth = 164.0;
        private const double FallbackTooltipHeight = 44.0;

        #endregion

        #region Nested Types

        private sealed class RpmSeriesData
        {
            public int ChannelOrder;
            public Brush Stroke;
            public double Thickness;
            public double?[] RawY;
            public double?[] AdjustedY;
        }

        #endregion

        #region Public Rendering Entry Point

        /// <summary>
        /// Clears and redraws the dual-pane temperature and fan RPM history chart onto <paramref name="canvas"/>,
        /// keeping the CPU temperature trace active even when zero controllable fans are detected.
        /// </summary>
        public static void RenderHistory(
            Canvas canvas,
            IReadOnlyList<CurveHistorySample> samples,
            bool showCpu,
            bool showRear,
            bool showFront,
            bool showMem1,
            bool showMem2,
            double? hoverX = null)
        {
            if (canvas == null)
                return;

            canvas.Children.Clear();

            double width = canvas.ActualWidth > 0 ? canvas.ActualWidth : canvas.Width;
            double height = canvas.ActualHeight > 0 ? canvas.ActualHeight : canvas.Height;
            if (double.IsNaN(width) ||
                double.IsNaN(height) ||
                width <= LeftPad + RightPad + MinPlotWidth ||
                height <= TopPad + PaneGap + BottomPad + MinUsableHeight)
            {
                return;
            }

            double plotW = width - LeftPad - RightPad;
            double usableH = height - TopPad - PaneGap - BottomPad;
            double tempH = Math.Max(MinTempPaneHeight, Math.Round(usableH * TempPaneHeightRatio));
            double rpmH = Math.Max(MinRpmPaneHeight, usableH - tempH);
            double tempTop = TopPad;
            double rpmTop = tempTop + tempH + PaneGap;

            if (samples == null || samples.Count == 0)
            {
                DrawStackedGrids(canvas, samples, DefaultMinTempC, DefaultMaxTempC, DefaultMinRpm, DefaultMaxRpm, plotW, tempTop, tempH, rpmTop, rpmH);
                AddCenteredMessage(canvas, "Waiting for live telemetry...", plotW, height * 0.5);
                DisableChildHitTesting(canvas);
                return;
            }

            bool hasAnyFan = showCpu || showRear || showFront || showMem1 || showMem2;

            ComputeTempBounds(samples, out double minTemp, out double maxTemp);
            double minRpm = DefaultMinRpm;
            double maxRpm = DefaultMaxRpm;
            if (hasAnyFan)
            {
                ComputeRpmBounds(samples, showCpu, showRear, showFront, showMem1, showMem2, out minRpm, out maxRpm);
            }

            DrawStackedGrids(canvas, samples, minTemp, maxTemp, minRpm, maxRpm, plotW, tempTop, tempH, rpmTop, rpmH);

            int count = samples.Count;
            double[] xCoords = BuildXCoordinates(count, plotW);

            // 1. Top Pane: Smooth solid CPU Temperature curve + gradient fill
            double?[] tempY = new double?[count];
            for (int i = 0; i < count; i++)
            {
                if (samples[i].CpuTempC > 0)
                    tempY[i] = ValueToY(samples[i].CpuTempC, minTemp, maxTemp, tempTop, tempH);
            }
            DrawTempPaneSeries(canvas, xCoords, tempY, tempTop, tempH);

            // 2. Bottom Pane: Detected Fan RPM curves with anti-overlap separation (or empty-state message)
            List<RpmSeriesData> activeSeries;
            if (hasAnyFan)
            {
                activeSeries = BuildRpmSeries(
                    samples,
                    showCpu, showRear, showFront, showMem1, showMem2,
                    minRpm, maxRpm,
                    rpmTop, rpmH);

                ApplyAntiOverlapSeparation(activeSeries, count, rpmTop, rpmH);

                // Draw back-to-front so CPU stays crisp on top
                for (int s = activeSeries.Count - 1; s >= 0; s--)
                {
                    DrawSmoothSeries(canvas, xCoords, activeSeries[s].AdjustedY, activeSeries[s].Stroke, activeSeries[s].Thickness, rpmTop, rpmH);
                }
            }
            else
            {
                activeSeries = new List<RpmSeriesData>(0);
                AddCenteredMessage(canvas, "No controllable fans detected", plotW, rpmTop + (rpmH * 0.5));
            }

            // 3. Interactive unified hover crosshair & readout card across both panes
            if (hoverX.HasValue &&
                hoverX.Value >= LeftPad - HoverHitMarginPx &&
                hoverX.Value <= LeftPad + plotW + HoverHitMarginPx)
            {
                int idx = FindNearestSampleIndex(count, plotW, hoverX.Value);
                DrawHoverOverlay(
                    canvas,
                    samples[idx],
                    xCoords[idx],
                    tempY[idx],
                    activeSeries,
                    idx,
                    showCpu, showRear, showFront, showMem1, showMem2,
                    plotW, tempTop, rpmTop, rpmH);
            }

            DisableChildHitTesting(canvas);
        }

        #endregion

        #region Coordinate & Axis Bounds

        private static double[] BuildXCoordinates(int count, double plotW)
        {
            double[] xs = new double[count];
            if (count == 1)
            {
                xs[0] = LeftPad + plotW;
                return xs;
            }

            double stepX = plotW / (count - 1);
            for (int i = 0; i < count; i++)
                xs[i] = LeftPad + (i * stepX);

            return xs;
        }

        private static int FindNearestSampleIndex(int count, double plotW, double targetX)
        {
            if (count <= 1 || plotW <= 0.0)
                return 0;

            double frac = (targetX - LeftPad) / plotW;
            int idx = (int)Math.Round(frac * (count - 1));
            return ClampInt(idx, 0, count - 1);
        }

        private static List<RpmSeriesData> BuildRpmSeries(
            IReadOnlyList<CurveHistorySample> samples,
            bool showCpu, bool showRear, bool showFront, bool showMem1, bool showMem2,
            double minRpm, double maxRpm,
            double rpmTop, double rpmH)
        {
            var list = new List<RpmSeriesData>(5);
            int count = samples.Count;

            if (showCpu) list.Add(CreateRpmSeries(0, CpuBrush, 2.0, samples, s => s.RpmCpu, minRpm, maxRpm, rpmTop, rpmH, count));
            if (showRear) list.Add(CreateRpmSeries(1, RearBrush, 1.85, samples, s => s.RpmRear, minRpm, maxRpm, rpmTop, rpmH, count));
            if (showFront) list.Add(CreateRpmSeries(2, FrontBrush, 1.85, samples, s => s.RpmFront, minRpm, maxRpm, rpmTop, rpmH, count));
            if (showMem1) list.Add(CreateRpmSeries(3, Mem1Brush, 1.85, samples, s => s.RpmMem1, minRpm, maxRpm, rpmTop, rpmH, count));
            if (showMem2) list.Add(CreateRpmSeries(4, Mem2Brush, 1.8, samples, s => s.RpmMem2, minRpm, maxRpm, rpmTop, rpmH, count));

            return list;
        }

        private static RpmSeriesData CreateRpmSeries(
            int order,
            Brush stroke,
            double thickness,
            IReadOnlyList<CurveHistorySample> samples,
            Func<CurveHistorySample, int?> selector,
            double minRpm, double maxRpm,
            double rpmTop, double rpmH,
            int count)
        {
            double?[] rawY = new double?[count];
            double?[] adjY = new double?[count];

            for (int i = 0; i < count; i++)
            {
                int? rpm = selector(samples[i]);
                if (rpm.HasValue && rpm.Value > 0)
                {
                    double y = ValueToY(rpm.Value, minRpm, maxRpm, rpmTop, rpmH);
                    rawY[i] = y;
                    adjY[i] = y;
                }
            }

            return new RpmSeriesData
            {
                ChannelOrder = order,
                Stroke = stroke,
                Thickness = thickness,
                RawY = rawY,
                AdjustedY = adjY
            };
        }

        /// <summary>
        /// Computes auto-scaled 5 °C-aligned temperature axis bounds with a minimum 20 °C span.
        /// </summary>
        private static void ComputeTempBounds(IReadOnlyList<CurveHistorySample> samples, out double minTemp, out double maxTemp)
        {
            int rawMin = int.MaxValue;
            int rawMax = int.MinValue;

            for (int i = 0; i < samples.Count; i++)
            {
                int t = samples[i].CpuTempC;
                if (t <= 0) continue;
                if (t < rawMin) rawMin = t;
                if (t > rawMax) rawMax = t;
            }

            if (rawMin == int.MaxValue)
            {
                minTemp = DefaultMinTempC;
                maxTemp = DefaultMaxTempC;
                return;
            }

            // Tight auto-scale (minimum 20 °C span, rounded to 5 °C) so idle & load changes are clearly visible
            minTemp = Math.Max(MinTempAxisC, Math.Floor((rawMin - TempAxisStepC) / TempAxisStepC) * TempAxisStepC);
            maxTemp = Math.Min(MaxTempAxisC, Math.Ceiling((rawMax + TempAxisStepC) / TempAxisStepC) * TempAxisStepC);

            if (maxTemp - minTemp < MinTempSpanC)
            {
                double mid = Math.Round(((rawMin + rawMax) * 0.5) / TempAxisStepC) * TempAxisStepC;
                minTemp = Math.Max(MinTempAxisC, mid - (MinTempSpanC * 0.5));
                maxTemp = minTemp + MinTempSpanC;
                if (maxTemp > MaxTempAxisC)
                {
                    maxTemp = MaxTempAxisC;
                    minTemp = MaxTempAxisC - MinTempSpanC;
                }
            }
        }

        /// <summary>
        /// Computes auto-scaled 3-interval RPM axis bounds across all detected fan channels.
        /// </summary>
        private static void ComputeRpmBounds(
            IReadOnlyList<CurveHistorySample> samples,
            bool showCpu, bool showRear, bool showFront, bool showMem1, bool showMem2,
            out double minRpm,
            out double maxRpm)
        {
            int rawMin = int.MaxValue;
            int rawMax = int.MinValue;

            for (int i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                if (showCpu) UpdateMinMax(s.RpmCpu, ref rawMin, ref rawMax);
                if (showRear) UpdateMinMax(s.RpmRear, ref rawMin, ref rawMax);
                if (showFront) UpdateMinMax(s.RpmFront, ref rawMin, ref rawMax);
                if (showMem1) UpdateMinMax(s.RpmMem1, ref rawMin, ref rawMax);
                if (showMem2) UpdateMinMax(s.RpmMem2, ref rawMin, ref rawMax);
            }

            if (rawMin == int.MaxValue || rawMax <= 0)
            {
                minRpm = DefaultMinRpm;
                maxRpm = DefaultMaxRpm;
                return;
            }

            double paddedMin = Math.Max(0.0, rawMin - RpmPadAmount);
            double paddedMax = rawMax + RpmPadAmount;

            double minStep = paddedMax > HighRpmStepThreshold ? 250.0 : 100.0;
            minRpm = Math.Floor(paddedMin / minStep) * minStep;

            double span = Math.Max(MinRpmSpan, paddedMax - minRpm);
            double interval = Math.Ceiling((span / 3.0) / minStep) * minStep;
            maxRpm = minRpm + (interval * 3.0);
        }

        private static void UpdateMinMax(int? val, ref int rawMin, ref int rawMax)
        {
            if (!val.HasValue || val.Value <= 0)
                return;

            if (val.Value < rawMin) rawMin = val.Value;
            if (val.Value > rawMax) rawMax = val.Value;
        }

        #endregion

        #region Anti-Overlap Separation

        /// <summary>
        /// Gently fans out overlapping fan traces at each time step by a few pixels (preserving exact RPM ordering)
        /// so channels running at the same speed stay visually distinct instead of hiding behind one another.
        /// </summary>
        private static void ApplyAntiOverlapSeparation(List<RpmSeriesData> series, int count, double paneTop, double paneH)
        {
            if (series.Count <= 1)
                return;

            double minY = paneTop + 2.0;
            double maxY = paneTop + paneH - 2.0;
            var active = new List<int>(series.Count);

            for (int i = 0; i < count; i++)
            {
                active.Clear();
                for (int s = 0; s < series.Count; s++)
                {
                    if (series[s].RawY[i].HasValue)
                        active.Add(s);
                }

                if (active.Count <= 1)
                    continue;

                // Sort top-to-bottom (highest RPM first, tie-broken deterministically by channel order)
                active.Sort((a, b) =>
                {
                    int cmp = series[a].RawY[i].Value.CompareTo(series[b].RawY[i].Value);
                    return cmp != 0 ? cmp : series[a].ChannelOrder.CompareTo(series[b].ChannelOrder);
                });

                double[] yVals = new double[active.Count];
                for (int k = 0; k < active.Count; k++)
                    yVals[k] = series[active[k]].RawY[i].Value;

                for (int pass = 0; pass < 6; pass++)
                {
                    bool moved = false;
                    for (int k = 0; k < active.Count - 1; k++)
                    {
                        double gap = yVals[k + 1] - yVals[k];
                        if (gap < MinLineSepPx)
                        {
                            double push = (MinLineSepPx - gap) * 0.5;
                            yVals[k] -= push;
                            yVals[k + 1] += push;
                            moved = true;
                        }
                    }

                    for (int k = 0; k < active.Count; k++)
                    {
                        if (yVals[k] < minY) yVals[k] = minY;
                        if (yVals[k] > maxY) yVals[k] = maxY;
                    }

                    if (!moved)
                        break;
                }

                for (int k = 0; k < active.Count; k++)
                    series[active[k]].AdjustedY[i] = yVals[k];
            }
        }

        #endregion

        #region Grid & Series Drawing

        /// <summary>
        /// Draws horizontal axis lines, Y-axis labels, pane corner badges, divider line, and time axis ticks.
        /// </summary>
        private static void DrawStackedGrids(
            Canvas canvas,
            IReadOnlyList<CurveHistorySample> samples,
            double minTemp, double maxTemp,
            double minRpm, double maxRpm,
            double plotW,
            double tempTop, double tempH,
            double rpmTop, double rpmH)
        {
            // Top pane horizontal gridlines (3 ticks: min, mid, max °C)
            for (int i = 0; i <= 2; i++)
            {
                double frac = i / 2.0;
                double y = tempTop + tempH * (1.0 - frac);

                canvas.Children.Add(new Line
                {
                    X1 = LeftPad,
                    X2 = LeftPad + plotW,
                    Y1 = y,
                    Y2 = y,
                    Stroke = GridLineBrush,
                    StrokeThickness = 1.0
                });

                int tempVal = (int)Math.Round(minTemp + (maxTemp - minTemp) * frac);
                var lbl = new TextBlock
                {
                    Text = $"{tempVal.ToString(CultureInfo.InvariantCulture)}°C",
                    FontSize = 9.5,
                    Foreground = TempAxisTextBrush,
                    Width = LeftPad - 6,
                    TextAlignment = TextAlignment.Right
                };
                Canvas.SetLeft(lbl, 0);
                Canvas.SetTop(lbl, y - 6.5);
                canvas.Children.Add(lbl);
            }

            // Right-aligned pane tags in top-right of each sub-chart
            AddPaneTag(canvas, "CPU °C", LeftPad + plotW, tempTop + 1, TempAxisTextBrush);
            AddPaneTag(canvas, "RPM", LeftPad + plotW, rpmTop + 1, PaneTitleBrush);

            // Subtle divider line between Temp and RPM panes
            double midGapY = tempTop + tempH + (PaneGap * 0.5);
            canvas.Children.Add(new Line
            {
                X1 = LeftPad,
                X2 = LeftPad + plotW,
                Y1 = midGapY,
                Y2 = midGapY,
                Stroke = DividerBrush,
                StrokeThickness = 1.0,
                StrokeDashArray = DividerDashPattern
            });

            // Bottom pane horizontal gridlines (4 ticks / 3 clean intervals for RPM)
            for (int i = 0; i <= 3; i++)
            {
                double frac = i / 3.0;
                double y = rpmTop + rpmH * (1.0 - frac);

                canvas.Children.Add(new Line
                {
                    X1 = LeftPad,
                    X2 = LeftPad + plotW,
                    Y1 = y,
                    Y2 = y,
                    Stroke = GridLineBrush,
                    StrokeThickness = 1.0
                });

                int rpmVal = (int)Math.Round(minRpm + (maxRpm - minRpm) * frac);
                var lbl = new TextBlock
                {
                    Text = rpmVal.ToString(CultureInfo.InvariantCulture),
                    FontSize = 9.5,
                    Foreground = AxisTextBrush,
                    Width = LeftPad - 6,
                    TextAlignment = TextAlignment.Right
                };
                Canvas.SetLeft(lbl, 0);
                Canvas.SetTop(lbl, y - 6.5);
                canvas.Children.Add(lbl);
            }

            // Shared vertical time gridlines + dynamic elapsed time labels
            double totalSeconds = 0.0;
            if (samples != null && samples.Count >= 2)
            {
                totalSeconds = Math.Max(
                    1.0,
                    (samples[samples.Count - 1].TimestampUtc - samples[0].TimestampUtc).TotalSeconds);
            }

            for (int i = 0; i <= 3; i++)
            {
                double frac = i / 3.0;
                double x = LeftPad + (plotW * frac);

                canvas.Children.Add(new Line
                {
                    X1 = x,
                    X2 = x,
                    Y1 = tempTop,
                    Y2 = tempTop + tempH,
                    Stroke = GridLineBrush,
                    StrokeThickness = 1.0
                });

                canvas.Children.Add(new Line
                {
                    X1 = x,
                    X2 = x,
                    Y1 = rpmTop,
                    Y2 = rpmTop + rpmH,
                    Stroke = GridLineBrush,
                    StrokeThickness = 1.0
                });

                string labelText;
                if (i == 3)
                {
                    labelText = "Now";
                }
                else if (totalSeconds <= 0.0)
                {
                    labelText = string.Empty;
                }
                else
                {
                    int secAgo = (int)Math.Round(totalSeconds * (1.0 - frac));
                    labelText = FormatSecondsAgo(secAgo);
                }

                if (!string.IsNullOrEmpty(labelText))
                {
                    var timeLbl = new TextBlock
                    {
                        Text = labelText,
                        FontSize = 9.5,
                        Foreground = AxisTextBrush,
                        Width = TimeLabelWidth,
                        TextAlignment = i == 0 ? TextAlignment.Left : (i == 3 ? TextAlignment.Right : TextAlignment.Center)
                    };

                    double left = i == 0
                        ? x
                        : (i == 3 ? x - TimeLabelWidth : x - (TimeLabelWidth * 0.5));
                    Canvas.SetLeft(timeLbl, left);
                    Canvas.SetTop(timeLbl, rpmTop + rpmH + 3);
                    canvas.Children.Add(timeLbl);
                }
            }
        }

        private static void AddPaneTag(Canvas canvas, string text, double rightEdge, double top, Brush foreground)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = 9,
                FontWeight = FontWeights.SemiBold,
                Foreground = foreground,
                Opacity = 0.75
            };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double tagWidth = tb.DesiredSize.Width > 0 ? tb.DesiredSize.Width : 32.0;

            Canvas.SetLeft(tb, Math.Max(LeftPad + 2.0, rightEdge - tagWidth - 2.0));
            Canvas.SetTop(tb, top);
            canvas.Children.Add(tb);
        }

        private static string FormatSecondsAgo(int sec) =>
            sec <= 0 ? "Now" : $"-{sec.ToString(CultureInfo.InvariantCulture)}s";

        /// <summary>
        /// Renders the top CPU temperature polyline with a soft vertical gradient fill and endpoint dot.
        /// </summary>
        private static void DrawTempPaneSeries(Canvas canvas, double[] xCoords, double?[] yCoords, double paneTop, double paneH)
        {
            List<List<Point>> segments = CollectValidSegments(xCoords, yCoords);
            if (segments.Count == 0)
                return;

            PathGeometry strokeGeo = BuildMonotoneCubicGeometry(segments, paneTop, paneTop + paneH, closeToBottom: false);
            PathGeometry fillGeo = BuildMonotoneCubicGeometry(segments, paneTop, paneTop + paneH, closeToBottom: true);

            canvas.Children.Add(new Path
            {
                Fill = TempAreaBrush,
                Data = fillGeo
            });

            canvas.Children.Add(new Path
            {
                Stroke = CpuTempBrush,
                StrokeThickness = 2.0,
                StrokeLineJoin = PenLineJoin.Round,
                Data = strokeGeo
            });

            DrawLastSegmentEndpointDot(canvas, segments, CpuTempBrush);
        }

        /// <summary>
        /// Renders a single smoothed fan RPM polyline and its latest-sample endpoint dot.
        /// </summary>
        private static void DrawSmoothSeries(
            Canvas canvas,
            double[] xCoords,
            double?[] yCoords,
            Brush stroke,
            double thickness,
            double paneTop,
            double paneH)
        {
            List<List<Point>> segments = CollectValidSegments(xCoords, yCoords);
            if (segments.Count == 0)
                return;

            PathGeometry geo = BuildMonotoneCubicGeometry(segments, paneTop, paneTop + paneH, closeToBottom: false);
            canvas.Children.Add(new Path
            {
                Stroke = stroke,
                StrokeThickness = thickness,
                StrokeLineJoin = PenLineJoin.Round,
                Data = geo
            });

            DrawLastSegmentEndpointDot(canvas, segments, stroke);
        }

        private static void DrawLastSegmentEndpointDot(Canvas canvas, List<List<Point>> segments, Brush fill)
        {
            List<Point> lastSegment = segments[segments.Count - 1];
            Point last = lastSegment[lastSegment.Count - 1];
            DrawEndpointDot(canvas, last.X, last.Y, fill);
        }

        /// <summary>
        /// Splits samples into contiguous runs of valid points so 0-RPM stops or sensor dropouts
        /// leave clean gaps instead of drawing misleading interpolated bridges across outages.
        /// </summary>
        private static List<List<Point>> CollectValidSegments(double[] xCoords, double?[] yCoords)
        {
            var segments = new List<List<Point>>();
            List<Point> current = null;

            for (int i = 0; i < xCoords.Length; i++)
            {
                if (yCoords[i].HasValue)
                {
                    if (current == null)
                        current = new List<Point>();

                    current.Add(new Point(xCoords[i], yCoords[i].Value));
                }
                else if (current != null)
                {
                    ExpandSinglePointSegment(current, xCoords.Length == 1);
                    segments.Add(current);
                    current = null;
                }
            }

            if (current != null)
            {
                ExpandSinglePointSegment(current, xCoords.Length == 1);
                segments.Add(current);
            }

            return segments;
        }

        private static void ExpandSinglePointSegment(List<Point> segment, bool isOnlySampleInTimeline)
        {
            if (segment.Count != 1)
                return;

            // On the very first sample, span full plot width; for isolated mid-timeline blips, draw a tiny stub
            double startX = isOnlySampleInTimeline
                ? LeftPad
                : Math.Max(LeftPad, segment[0].X - 1.5);
            segment.Insert(0, new Point(startX, segment[0].Y));
        }

        /// <summary>
        /// Builds a smooth Fritsch-Carlson monotone cubic Bezier geometry across one or more contiguous segments
        /// without ringing or overshooting flat/stepped telemetry changes.
        /// </summary>
        private static PathGeometry BuildMonotoneCubicGeometry(
            List<List<Point>> segments,
            double minY,
            double maxY,
            bool closeToBottom)
        {
            var geometry = new PathGeometry();

            for (int s = 0; s < segments.Count; s++)
            {
                List<Point> pts = segments[s];
                int n = pts.Count;
                if (n == 0)
                    continue;

                var figure = new PathFigure
                {
                    StartPoint = closeToBottom ? new Point(pts[0].X, maxY) : pts[0],
                    IsClosed = closeToBottom,
                    IsFilled = closeToBottom
                };

                if (closeToBottom)
                    figure.Segments.Add(new LineSegment(pts[0], isStroked: false));

                if (n == 2)
                {
                    figure.Segments.Add(new LineSegment(pts[1], isStroked: true));
                }
                else if (n > 2)
                {
                    double[] tangents = ComputeFritschCarlsonTangents(pts);
                    var bezierPoints = new PointCollection((n - 1) * 3);

                    for (int i = 0; i < n - 1; i++)
                    {
                        double thirdDx = (pts[i + 1].X - pts[i].X) / 3.0;
                        double cp1Y = Clamp(pts[i].Y + (tangents[i] * thirdDx), minY, maxY);
                        double cp2Y = Clamp(pts[i + 1].Y - (tangents[i + 1] * thirdDx), minY, maxY);

                        bezierPoints.Add(new Point(pts[i].X + thirdDx, cp1Y));
                        bezierPoints.Add(new Point(pts[i + 1].X - thirdDx, cp2Y));
                        bezierPoints.Add(pts[i + 1]);
                    }

                    figure.Segments.Add(new PolyBezierSegment(bezierPoints, isStroked: true));
                }

                if (closeToBottom)
                    figure.Segments.Add(new LineSegment(new Point(pts[n - 1].X, maxY), isStroked: false));

                geometry.Figures.Add(figure);
            }

            geometry.Freeze();
            return geometry;
        }

        /// <summary>
        /// Computes Fritsch-Carlson monotone slope tangents for a sequence of <paramref name="pts"/> (count &gt;= 3).
        /// </summary>
        private static double[] ComputeFritschCarlsonTangents(List<Point> pts)
        {
            int n = pts.Count;
            double[] m = new double[n - 1];
            for (int i = 0; i < n - 1; i++)
            {
                double dx = pts[i + 1].X - pts[i].X;
                m[i] = dx > 1e-6 ? (pts[i + 1].Y - pts[i].Y) / dx : 0.0;
            }

            double[] t = new double[n];
            t[0] = m[0];
            t[n - 1] = m[n - 2];

            for (int i = 1; i < n - 1; i++)
            {
                t[i] = (m[i - 1] * m[i] <= 0.0)
                    ? 0.0
                    : (m[i - 1] + m[i]) * 0.5;
            }

            for (int i = 0; i < n - 1; i++)
            {
                if (Math.Abs(m[i]) < 1e-6)
                {
                    t[i] = 0.0;
                    t[i + 1] = 0.0;
                }
                else
                {
                    double a = t[i] / m[i];
                    double b = t[i + 1] / m[i];
                    double h = Math.Sqrt((a * a) + (b * b));
                    if (h > 3.0)
                    {
                        double scale = 3.0 / h;
                        t[i] = scale * a * m[i];
                        t[i + 1] = scale * b * m[i];
                    }
                }
            }

            return t;
        }

        private static void DrawEndpointDot(Canvas canvas, double x, double y, Brush fill)
        {
            var dot = new Ellipse
            {
                Width = EndpointDotSize,
                Height = EndpointDotSize,
                Fill = fill,
                Stroke = DotRingBrush,
                StrokeThickness = 1.0
            };
            Canvas.SetLeft(dot, x - (EndpointDotSize * 0.5));
            Canvas.SetTop(dot, y - (EndpointDotSize * 0.5));
            canvas.Children.Add(dot);
        }

        #endregion

        #region Hover Overlay & Helpers

        /// <summary>
        /// Draws the vertical crosshair, active sample markers, and clamped telemetry tooltip at <paramref name="x"/>.
        /// </summary>
        private static void DrawHoverOverlay(
            Canvas canvas,
            CurveHistorySample sample,
            double x,
            double? tempY,
            List<RpmSeriesData> activeSeries,
            int sampleIdx,
            bool showCpu, bool showRear, bool showFront, bool showMem1, bool showMem2,
            double plotW,
            double tempTop,
            double rpmTop, double rpmH)
        {
            // Single vertical crosshair linking CPU Temp (top) directly to Fan RPMs (bottom)
            canvas.Children.Add(new Line
            {
                X1 = x,
                X2 = x,
                Y1 = tempTop,
                Y2 = rpmTop + rpmH,
                Stroke = CrosshairBrush,
                StrokeThickness = 1.0,
                StrokeDashArray = CrosshairDashPattern
            });

            if (tempY.HasValue)
                DrawHoverDot(canvas, x, tempY.Value, CpuTempBrush);

            for (int s = 0; s < activeSeries.Count; s++)
            {
                double? y = activeSeries[s].AdjustedY[sampleIdx];
                if (y.HasValue)
                    DrawHoverDot(canvas, x, y.Value, activeSeries[s].Stroke);
            }

            var stack = new StackPanel();
            string timeText = sample.TimestampUtc != default
                ? sample.TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                : "Live";

            stack.Children.Add(new TextBlock
            {
                Text = timeText,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TooltipSubtleBrush,
                Margin = new Thickness(0, 0, 0, 2)
            });

            if (sample.CpuTempC > 0)
                stack.Children.Add(BuildTooltipRow(CpuTempBrush, $"CPU Temp: {sample.CpuTempC} °C"));

            if (showCpu && sample.RpmCpu.HasValue)
                stack.Children.Add(BuildTooltipRow(CpuBrush, FormatTooltipFan("CPU", sample.RpmCpu.Value, sample.CpuDutyPercent)));

            if (showRear && sample.RpmRear.HasValue)
                stack.Children.Add(BuildTooltipRow(RearBrush, FormatTooltipFan("Rear", sample.RpmRear.Value, sample.RearDutyPercent)));

            if (showFront && sample.RpmFront.HasValue)
                stack.Children.Add(BuildTooltipRow(FrontBrush, FormatTooltipFan("Front", sample.RpmFront.Value, sample.FrontDutyPercent)));

            if (showMem1 && sample.RpmMem1.HasValue)
                stack.Children.Add(BuildTooltipRow(Mem1Brush, FormatTooltipFan("Mem1", sample.RpmMem1.Value, sample.MemDutyPercent)));

            if (showMem2 && sample.RpmMem2.HasValue)
                stack.Children.Add(BuildTooltipRow(Mem2Brush, FormatTooltipFan("Mem2", sample.RpmMem2.Value, sample.MemDutyPercent)));

            var card = new Border
            {
                Background = TooltipBgBrush,
                BorderBrush = TooltipBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 4, 7, 5),
                Child = stack,
                IsHitTestVisible = false
            };

            card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double cardWidth = card.DesiredSize.Width > 0 ? card.DesiredSize.Width : FallbackTooltipWidth;
            double cardHeight = card.DesiredSize.Height > 0 ? card.DesiredSize.Height : FallbackTooltipHeight;

            double minLeft = LeftPad + 4.0;
            double maxLeft = Math.Max(minLeft, LeftPad + plotW - cardWidth - 4.0);
            bool placeLeft = x > LeftPad + (plotW * 0.55);
            double desiredLeft = placeLeft ? (x - cardWidth - 10.0) : (x + 10.0);
            double left = Clamp(desiredLeft, minLeft, maxLeft);

            double minTop = tempTop + 2.0;
            double maxTop = Math.Max(minTop, rpmTop + rpmH - cardHeight - 2.0);
            double top = Clamp(minTop, minTop, maxTop);

            Canvas.SetLeft(card, left);
            Canvas.SetTop(card, top);
            canvas.Children.Add(card);
        }

        private static UIElement BuildTooltipRow(Brush dotBrush, string text)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 0) };
            row.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = dotBrush,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 10,
                Foreground = TooltipTextBrush
            });
            return row;
        }

        private static string FormatTooltipFan(string name, int rpm, int? duty) =>
            duty.HasValue ? $"{name}: {rpm} RPM ({duty.Value}%)" : $"{name}: {rpm} RPM";

        private static void DrawHoverDot(Canvas canvas, double x, double y, Brush fill)
        {
            var dot = new Ellipse
            {
                Width = HoverDotSize,
                Height = HoverDotSize,
                Fill = fill,
                Stroke = DotRingBrush,
                StrokeThickness = 1.3
            };
            Canvas.SetLeft(dot, x - (HoverDotSize * 0.5));
            Canvas.SetTop(dot, y - (HoverDotSize * 0.5));
            canvas.Children.Add(dot);
        }

        private static void AddCenteredMessage(Canvas canvas, string text, double plotW, double centerY)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = 12,
                Foreground = AxisTextBrush
            };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            double textWidth = tb.DesiredSize.Width > 0 ? tb.DesiredSize.Width : 155.0;
            double left = LeftPad + Math.Max(8.0, (plotW - textWidth) * 0.5);

            Canvas.SetLeft(tb, left);
            Canvas.SetTop(tb, centerY - 8.0);
            canvas.Children.Add(tb);
        }

        /// <summary>
        /// Keeps CurveHistoryCanvas as the sole pointer hit target so hovering over plotted paths
        /// or the tooltip card never triggers spurious MouseLeave events.
        /// </summary>
        private static void DisableChildHitTesting(Canvas canvas)
        {
            foreach (UIElement child in canvas.Children)
                child.IsHitTestVisible = false;
        }

        private static double ValueToY(double value, double minVal, double maxVal, double paneTop, double paneH)
        {
            double span = Math.Max(1.0, maxVal - minVal);
            double frac = Clamp((value - minVal) / span, 0.0, 1.0);
            return paneTop + paneH * (1.0 - frac);
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static Brush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static LinearGradientBrush CreateFrozenTempAreaBrush()
        {
            var areaBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            areaBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x4A, CpuTempColor.R, CpuTempColor.G, CpuTempColor.B), 0.0));
            areaBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x06, CpuTempColor.R, CpuTempColor.G, CpuTempColor.B), 1.0));
            areaBrush.Freeze();
            return areaBrush;
        }

        private static DoubleCollection CreateFrozenDashCollection(params double[] dashes)
        {
            var collection = new DoubleCollection(dashes);
            collection.Freeze();
            return collection;
        }

        #endregion
    }
}