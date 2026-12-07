using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using WinNutNg.Core.History;

namespace WinNutNg.App.Controls;

/// <summary>A stretch of time picked on a chart to zoom into.</summary>
public sealed record ChartZoom(DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// One value of a UPS over time, as a line: the time on battery shaded, gaps where nothing was recorded left open, and
/// a hover line that several charts can share through <see cref="HoverTime"/>. Dragging across it picks a stretch to
/// zoom into (<see cref="ZoomCommand"/>), shaded on every chart that shares <see cref="SelectionStart"/>; a double-click
/// zooms out (<see cref="ResetZoomCommand"/>).
/// </summary>
public sealed class TimeChart : FrameworkElement
{
    private const double TitleHeight = 22;
    private const double AxisHeight = 18;
    private const double LeftMargin = 56;
    private const double RightMargin = 10;
    private const double FontSize = 11;

    public static readonly DependencyProperty SeriesProperty = Register(nameof(Series), typeof(SampleSeries), null);
    public static readonly DependencyProperty FromProperty = Register(nameof(From), typeof(DateTimeOffset), default(DateTimeOffset));
    public static readonly DependencyProperty ToProperty = Register(nameof(To), typeof(DateTimeOffset), default(DateTimeOffset));
    public static readonly DependencyProperty ValueOfProperty = Register(nameof(ValueOf), typeof(Func<Sample, double?>), null);
    public static readonly DependencyProperty FormatValueProperty = Register(nameof(FormatValue), typeof(Func<double, string>), null);
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), typeof(double?), null);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), typeof(double?), null);
    public static readonly DependencyProperty TitleProperty = Register(nameof(Title), typeof(string), string.Empty);
    public static readonly DependencyProperty ShowTimeAxisProperty = Register(nameof(ShowTimeAxis), typeof(bool), true);
    public static readonly DependencyProperty LineBrushProperty = Register(nameof(LineBrush), typeof(Brush), Brushes.DodgerBlue);
    public static readonly DependencyProperty OutageBrushProperty = Register(nameof(OutageBrush), typeof(Brush), Brushes.Orange);
    public static readonly DependencyProperty GridBrushProperty = Register(nameof(GridBrush), typeof(Brush), Brushes.LightGray);
    public static readonly DependencyProperty SecondaryBrushProperty = Register(nameof(SecondaryBrush), typeof(Brush), Brushes.Gray);

    public static readonly DependencyProperty HoverTimeProperty = DependencyProperty.Register(nameof(HoverTime), typeof(DateTimeOffset?),
        typeof(TimeChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty SelectionStartProperty = DependencyProperty.Register(nameof(SelectionStart), typeof(DateTimeOffset?),
        typeof(TimeChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty ZoomCommandProperty = Register(nameof(ZoomCommand), typeof(ICommand), null);
    public static readonly DependencyProperty ResetZoomCommandProperty = Register(nameof(ResetZoomCommand), typeof(ICommand), null);
    public static readonly DependencyProperty SelectionBrushProperty = Register(nameof(SelectionBrush), typeof(Brush),
        new SolidColorBrush(Color.FromArgb(0x40, 0x1E, 0x90, 0xFF)));

    /// <summary>Where a drag started, while one is under way; the other end is <see cref="HoverTime"/>.</summary>
    public DateTimeOffset? SelectionStart { get => (DateTimeOffset?)GetValue(SelectionStartProperty); set => SetValue(SelectionStartProperty, value); }

    /// <summary>Given a <see cref="ChartZoom"/> when a drag ends.</summary>
    public ICommand? ZoomCommand { get => (ICommand?)GetValue(ZoomCommandProperty); set => SetValue(ZoomCommandProperty, value); }

    /// <summary>Run on a double-click.</summary>
    public ICommand? ResetZoomCommand { get => (ICommand?)GetValue(ResetZoomCommandProperty); set => SetValue(ResetZoomCommandProperty, value); }

    public Brush SelectionBrush { get => (Brush)GetValue(SelectionBrushProperty); set => SetValue(SelectionBrushProperty, value); }

    public SampleSeries? Series { get => (SampleSeries?)GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }

    public DateTimeOffset From { get => (DateTimeOffset)GetValue(FromProperty); set => SetValue(FromProperty, value); }

    public DateTimeOffset To { get => (DateTimeOffset)GetValue(ToProperty); set => SetValue(ToProperty, value); }

    /// <summary>Which value of a sample this chart shows.</summary>
    public Func<Sample, double?>? ValueOf { get => (Func<Sample, double?>?)GetValue(ValueOfProperty); set => SetValue(ValueOfProperty, value); }

    /// <summary>A value with its unit, for the axis and the hover label.</summary>
    public Func<double, string>? FormatValue { get => (Func<double, string>?)GetValue(FormatValueProperty); set => SetValue(FormatValueProperty, value); }

    /// <summary>The bottom of the value axis; null fits it to the data.</summary>
    public double? Minimum { get => (double?)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }

    /// <summary>The top of the value axis; null fits it to the data.</summary>
    public double? Maximum { get => (double?)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public bool ShowTimeAxis { get => (bool)GetValue(ShowTimeAxisProperty); set => SetValue(ShowTimeAxisProperty, value); }

    public Brush LineBrush { get => (Brush)GetValue(LineBrushProperty); set => SetValue(LineBrushProperty, value); }

    public Brush OutageBrush { get => (Brush)GetValue(OutageBrushProperty); set => SetValue(OutageBrushProperty, value); }

    public Brush GridBrush { get => (Brush)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }

    public Brush SecondaryBrush { get => (Brush)GetValue(SecondaryBrushProperty); set => SetValue(SecondaryBrushProperty, value); }

    /// <summary>The time under the mouse, in this chart or another bound to the same value.</summary>
    public DateTimeOffset? HoverTime { get => (DateTimeOffset?)GetValue(HoverTimeProperty); set => SetValue(HoverTimeProperty, value); }

    private Rect Plot => new(LeftMargin, TitleHeight, Math.Max(1, ActualWidth - LeftMargin - RightMargin),
        Math.Max(1, ActualHeight - TitleHeight - (ShowTimeAxis ? AxisHeight : 4)));

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 140 : availableSize.Height);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnMouseMove(e);
        var x = e.GetPosition(this).X;

        // While dragging, the end follows the mouse but stays on the chart.
        HoverTime = IsMouseCaptured ? TimeAt(Math.Clamp(x, Plot.Left, Plot.Right)) : TimeAt(x);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!IsMouseCaptured)
        {
            HoverTime = null;
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount == 2)
        {
            SelectionStart = null;
            if (ResetZoomCommand is { } reset && reset.CanExecute(null))
            {
                reset.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (TimeAt(e.GetPosition(this).X) is { } start && CaptureMouse())
        {
            _dragFromX = e.GetPosition(this).X;
            SelectionStart = start;
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnMouseLeftButtonUp(e);
        if (!IsMouseCaptured)
        {
            return;
        }

        var start = SelectionStart;
        var x = e.GetPosition(this).X;
        var end = TimeAt(Math.Clamp(x, Plot.Left, Plot.Right));
        ReleaseMouseCapture();

        // A click, or a drag of a few pixels, isn't a zoom.
        if (start is { } a && end is { } b && Math.Abs(x - _dragFromX) >= 8 && ZoomCommand is { } zoom)
        {
            var picked = new ChartZoom(a < b ? a : b, a < b ? b : a);
            if (zoom.CanExecute(picked))
            {
                zoom.Execute(picked);
            }
        }

        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        SelectionStart = null;
    }

    private double _dragFromX;

    /// <summary>The time at <paramref name="x"/>, or null off the plot.</summary>
    private DateTimeOffset? TimeAt(double x)
    {
        var plot = Plot;
        return x < plot.Left || x > plot.Right || To <= From
            ? null
            : From + TimeSpan.FromTicks((long)((To - From).Ticks * ((x - plot.Left) / plot.Width)));
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        var dc = drawingContext;
        var plot = Plot;
        if (ActualWidth < LeftMargin + 40 || ActualHeight < TitleHeight + 30 || To <= From)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var family = TextElement.GetFontFamily(this);
        var foreground = TextElement.GetForeground(this) ?? Brushes.Black;
        var given = FormatValue ?? (v => v.ToString("0.#", CultureInfo.CurrentCulture));

        // A tick computed as -0.0000001 would read "-0".
        string FormatTick(double v) => given(Math.Abs(v) < 1e-6 ? 0 : v);
        var grid = new Pen(GridBrush, 1);
        if (grid.CanFreeze)
        {
            grid.Freeze();
        }

        // Hit testing needs a background; transparent keeps the card's colour.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        dc.DrawText(Text(Title, family, FontWeights.SemiBold, 12, foreground, dpi), new Point(0, 2));

        var samples = Series?.Samples ?? [];
        var pick = ValueOf ?? (_ => null);
        var values = samples.Select(pick).Where(v => v is { } d && double.IsFinite(d)).Select(v => v!.Value).ToList();
        var (low, high) = Range(values);
        double X(DateTimeOffset t) => plot.Left + (plot.Width * ((t - From).Ticks / (double)(To - From).Ticks));
        double Y(double v) => plot.Bottom - (plot.Height * ((v - low) / (high - low)));

        // Time on battery, shaded: each sample on battery covers its bucket.
        var half = (Series?.Resolution ?? TimeSpan.FromMinutes(1)) / 2;
        for (var i = 0; i < samples.Count; i++)
        {
            if (!samples[i].OnBattery)
            {
                continue;
            }

            var start = samples[i].Time - half;
            var end = samples[i].Time + half;
            while (i + 1 < samples.Count && samples[i + 1].OnBattery && !Series!.IsGap(samples[i], samples[i + 1]))
            {
                end = samples[++i].Time + half;
            }

            // At least 2 pixels, so a short outage still shows in a month.
            var left = Math.Max(plot.Left, X(start));
            var right = Math.Min(plot.Right, Math.Max(X(end), left + 2));
            if (right > left)
            {
                dc.DrawRectangle(OutageBrush, null, new Rect(left, plot.Top, right - left, plot.Height));
            }
        }

        // Value grid and labels.
        foreach (var tick in Ticks(low, high, Math.Max(2, (int)(plot.Height / 28))))
        {
            var y = Math.Round(Y(tick)) + 0.5;
            dc.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = Text(FormatTick(tick), family, FontWeights.Normal, FontSize, SecondaryBrush, dpi);
            dc.DrawText(label, new Point(plot.Left - 6 - label.Width, y - (label.Height / 2)));
        }

        // Time grid and labels.
        var (step, ticks) = TimeTicks(From, To, plot.Width);
        foreach (var t in ticks)
        {
            var x = Math.Round(X(t)) + 0.5;
            dc.DrawLine(grid, new Point(x, plot.Top), new Point(x, plot.Bottom));
            if (ShowTimeAxis)
            {
                var local = t.ToLocalTime();
                var text = step >= TimeSpan.FromDays(1) || local.TimeOfDay == TimeSpan.Zero
                    ? local.ToString("M", CultureInfo.CurrentCulture)
                    : local.ToString("t", CultureInfo.CurrentCulture);
                var label = Text(text, family, FontWeights.Normal, FontSize, SecondaryBrush, dpi);
                var lx = Math.Clamp(x - (label.Width / 2), plot.Left, ActualWidth - label.Width);
                dc.DrawText(label, new Point(lx, plot.Bottom + 3));
            }
        }

        // The line, broken where nothing was recorded or the value is unknown.
        var pen = new Pen(LineBrush, 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        if (pen.CanFreeze)
        {
            pen.Freeze();
        }

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            var open = false;
            Sample? previous = null;
            foreach (var s in samples)
            {
                if (pick(s) is not { } v || !double.IsFinite(v))
                {
                    open = false;
                    previous = null;
                    continue;
                }

                var point = new Point(X(s.Time), Y(v));
                if (!open || (previous is not null && Series!.IsGap(previous, s)))
                {
                    g.BeginFigure(point, false, false);
                    g.LineTo(point, true, true); // A lone point still shows as a dot with round caps.
                    open = true;
                }
                else
                {
                    g.LineTo(point, true, true);
                }

                previous = s;
            }
        }

        geometry.Freeze();
        dc.PushClip(new RectangleGeometry(new Rect(plot.Left, plot.Top - 2, plot.Width, plot.Height + 4)));
        dc.DrawGeometry(null, pen, geometry);
        dc.Pop();

        if (values.Count == 0)
        {
            return;
        }

        // The stretch being picked, on every chart that shares the selection.
        if (SelectionStart is { } selected && HoverTime is { } other)
        {
            var left = X(selected < other ? selected : other);
            var right = X(selected < other ? other : selected);
            dc.DrawRectangle(SelectionBrush, null, new Rect(new Point(Math.Max(plot.Left, left), plot.Top), new Point(Math.Min(plot.Right, right), plot.Bottom)));
        }

        // The hover line, and the value of the nearest sample in its title row.
        if (HoverTime is { } hover && hover >= From && hover <= To)
        {
            var x = Math.Round(X(hover)) + 0.5;
            dc.DrawLine(new Pen(SecondaryBrush, 1), new Point(x, plot.Top), new Point(x, plot.Bottom));
            var nearest = Nearest(samples, hover, pick);
            var reach = (Series?.Resolution ?? TimeSpan.FromMinutes(1)) * 1.5;
            if (nearest is { } n && pick(n) is { } v && (n.Time - hover).Duration() <= reach)
            {
                dc.DrawEllipse(LineBrush, null, new Point(X(n.Time), Y(Math.Clamp(v, low, high))), 3.5, 3.5);
                var local = n.Time.ToLocalTime();
                var when = local.ToString(To - From > TimeSpan.FromDays(1) ? "g" : "t", CultureInfo.CurrentCulture);
                var label = Text($"{FormatTick(v)}  ·  {when}", family, FontWeights.SemiBold, FontSize, foreground, dpi);
                dc.DrawText(label, new Point(Math.Max(plot.Left, plot.Right - label.Width), 3));
            }
        }
    }

    private (double Low, double High) Range(List<double> values)
    {
        double low = Minimum ?? (values.Count > 0 ? values.Min() : 0);
        double high = Maximum ?? (values.Count > 0 ? values.Max() : 1);
        if (Minimum is null && Maximum is null && values.Count > 0)
        {
            // Some room above and below, so a flat line isn't stuck to an edge.
            var pad = Math.Max((high - low) * 0.1, Math.Max(Math.Abs(high) * 0.02, 1));
            low -= pad;
            high += pad;
        }
        else if (Maximum is null && values.Count > 0)
        {
            high += Math.Max((high - low) * 0.1, 1);
        }

        if (high - low < 1e-9)
        {
            high = low + 1;
        }

        // Round outwards to the ticks, so the grid lines sit at the edges.
        var step = NiceStep((high - low) / 4);
        if (Minimum is null)
        {
            low = Math.Floor(low / step) * step;
        }

        if (Maximum is null)
        {
            high = Math.Ceiling(high / step) * step;
        }

        return (low, high);
    }

    private static IEnumerable<double> Ticks(double low, double high, int most)
    {
        var step = NiceStep((high - low) / Math.Min(most, 5));
        for (var t = Math.Ceiling(low / step) * step; t <= high + (step * 1e-6); t += step)
        {
            yield return Math.Round(t, 6);
        }
    }

    private static double NiceStep(double rough)
    {
        if (rough <= 0 || !double.IsFinite(rough))
        {
            return 1;
        }

        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        var f = rough / magnitude;
        return magnitude * (f <= 1 ? 1 : f <= 2 ? 2 : f <= 2.5 ? 2.5 : f <= 5 ? 5 : 10);
    }

    private static readonly TimeSpan[] TimeSteps =
    [
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(3), TimeSpan.FromHours(6), TimeSpan.FromHours(12),
        TimeSpan.FromDays(1), TimeSpan.FromDays(2), TimeSpan.FromDays(7),
    ];

    /// <summary>Round local times about every 90 pixels.</summary>
    private static (TimeSpan Step, List<DateTimeOffset> Ticks) TimeTicks(DateTimeOffset from, DateTimeOffset to, double width)
    {
        var wanted = TimeSpan.FromTicks((long)((to - from).Ticks / Math.Max(1, width / 90)));
        var step = TimeSteps.FirstOrDefault(s => s >= wanted, TimeSteps[^1]);
        var local = from.ToLocalTime();
        DateTime first;
        if (step >= TimeSpan.FromDays(1))
        {
            first = local.Date.AddDays(1);
            if (step == TimeSpan.FromDays(7))
            {
                // Mondays.
                while (first.DayOfWeek != DayOfWeek.Monday)
                {
                    first = first.AddDays(1);
                }
            }
        }
        else
        {
            var since = local.DateTime - local.Date;
            first = local.Date + TimeSpan.FromTicks(((since.Ticks / step.Ticks) + 1) * step.Ticks);
        }

        var ticks = new List<DateTimeOffset>();
        for (var t = first; ticks.Count < 200; t = t.Add(step))
        {
            // Local midnight and round hours stay round across a change to or from summer time.
            var at = new DateTimeOffset(t, TimeZoneInfo.Local.GetUtcOffset(t));
            if (at >= to)
            {
                break;
            }

            ticks.Add(at);
        }

        return (step, ticks);
    }

    private static Sample? Nearest(IReadOnlyList<Sample> samples, DateTimeOffset time, Func<Sample, double?> pick)
    {
        Sample? best = null;
        var bestDistance = TimeSpan.MaxValue;
        foreach (var s in samples)
        {
            if (pick(s) is null)
            {
                continue;
            }

            var d = (s.Time - time).Duration();
            if (d < bestDistance)
            {
                best = s;
                bestDistance = d;
            }
        }

        return best;
    }

    private static FormattedText Text(string text, FontFamily family, FontWeight weight, double size, Brush brush, double dpi) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal), size, brush, dpi);

    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(TimeChart), new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));
}
