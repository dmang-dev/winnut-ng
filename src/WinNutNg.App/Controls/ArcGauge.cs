using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace WinNutNg.App.Controls;

/// <summary>A 240° arc gauge that draws itself and follows the theme brushes it is given.</summary>
public sealed class ArcGauge : FrameworkElement
{
    private const double StartAngle = 150;
    private const double Sweep = 240;

    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), typeof(double?), null);
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), typeof(double), 0.0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), typeof(double), 100.0);
    public static readonly DependencyProperty UnitProperty = Register(nameof(Unit), typeof(string), string.Empty);
    public static readonly DependencyProperty LabelProperty = Register(nameof(Label), typeof(string), string.Empty);
    public static readonly DependencyProperty FormatProperty = Register(nameof(Format), typeof(string), "0");
    public static readonly DependencyProperty DetailProperty = Register(nameof(Detail), typeof(string), null);
    public static readonly DependencyProperty SeverityProperty = Register(nameof(Severity), typeof(GaugeSeverity), GaugeSeverity.Normal);
    public static readonly DependencyProperty TrackBrushProperty = Register(nameof(TrackBrush), typeof(Brush), Brushes.LightGray);
    public static readonly DependencyProperty ValueBrushProperty = Register(nameof(ValueBrush), typeof(Brush), Brushes.DodgerBlue);
    public static readonly DependencyProperty CautionBrushProperty = Register(nameof(CautionBrush), typeof(Brush), Brushes.Orange);
    public static readonly DependencyProperty CriticalBrushProperty = Register(nameof(CriticalBrush), typeof(Brush), Brushes.Red);
    public static readonly DependencyProperty SecondaryBrushProperty = Register(nameof(SecondaryBrush), typeof(Brush), Brushes.Gray);

    public double? Value { get => (double?)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }

    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }

    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }

    public string Format { get => (string)GetValue(FormatProperty); set => SetValue(FormatProperty, value); }

    /// <summary>Optional second line under the value, e.g. "207 W".</summary>
    public string? Detail { get => (string?)GetValue(DetailProperty); set => SetValue(DetailProperty, value); }

    public GaugeSeverity Severity { get => (GaugeSeverity)GetValue(SeverityProperty); set => SetValue(SeverityProperty, value); }

    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }

    public Brush ValueBrush { get => (Brush)GetValue(ValueBrushProperty); set => SetValue(ValueBrushProperty, value); }

    public Brush CautionBrush { get => (Brush)GetValue(CautionBrushProperty); set => SetValue(CautionBrushProperty, value); }

    public Brush CriticalBrush { get => (Brush)GetValue(CriticalBrushProperty); set => SetValue(CriticalBrushProperty, value); }

    public Brush SecondaryBrush { get => (Brush)GetValue(SecondaryBrushProperty); set => SetValue(SecondaryBrushProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 160 : availableSize.Width;
        var h = double.IsInfinity(availableSize.Height) ? 140 : availableSize.Height;
        return new Size(Math.Min(w, 220), Math.Min(h, 190));
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        var dc = drawingContext;
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 40 || h < 40)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var family = TextElement.GetFontFamily(this);
        var foreground = TextElement.GetForeground(this) ?? Brushes.Black;
        var culture = CultureInfo.CurrentCulture;

        // The arc spans 240°, so its height is r + r·sin(30°) = 1.5r. Below it go the end values, then the label on a
        // line of its own, so that a long label (German, Hungarian) never runs into the end values. Their sizes follow
        // the radius, so measure them at a first guess and fit the radius to that.
        var thickness = Math.Max(6, Math.Min(w, h) * 0.07);
        double RadiusFor(double labelSpace) => Math.Max(1, Math.Min((w - thickness) / 2, (h - labelSpace - thickness - 2) / 1.5));
        double SmallSize(double r) => Math.Max(9, r * 0.13);
        double LabelSize(double r) => Math.Clamp(r * 0.17, 11, 14);
        var guess = RadiusFor(22);
        var radius = RadiusFor(Text("0", family, FontWeights.Normal, SmallSize(guess), SecondaryBrush, dpi).Height
            + Text(Label, family, FontWeights.Normal, LabelSize(guess), foreground, dpi).Height);
        var center = new Point(w / 2, (thickness / 2) + radius);

        var track = new Pen(TrackBrush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        dc.DrawGeometry(null, track, Arc(center, radius, StartAngle, Sweep));

        var range = Maximum - Minimum;
        if (Value is { } value && range > 0)
        {
            var fraction = Math.Clamp((value - Minimum) / range, 0, 1);
            if (fraction > 0.002)
            {
                var brush = Severity switch
                {
                    GaugeSeverity.Caution => CautionBrush,
                    GaugeSeverity.Critical => CriticalBrush,
                    _ => ValueBrush,
                };
                var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                dc.DrawGeometry(null, pen, Arc(center, radius, StartAngle, Sweep * fraction));
            }
        }

        var valueText = Value is { } v ? v.ToString(Format, culture) : "—";
        var big = Text(valueText, family, FontWeights.SemiBold, radius * 0.42, foreground, dpi);
        var unit = Text(Unit, family, FontWeights.Normal, radius * 0.2, SecondaryBrush, dpi);
        var totalWidth = big.Width + (Unit.Length > 0 && Value is not null ? 3 + unit.Width : 0);
        var baseY = center.Y - (big.Height * 0.55);
        dc.DrawText(big, new Point(center.X - (totalWidth / 2), baseY));
        if (Unit.Length > 0 && Value is not null)
        {
            dc.DrawText(unit, new Point(center.X - (totalWidth / 2) + big.Width + 3, baseY + big.Baseline - unit.Baseline));
        }

        if (!string.IsNullOrEmpty(Detail))
        {
            var detail = Text(Detail, family, FontWeights.Normal, radius * 0.17, SecondaryBrush, dpi);
            dc.DrawText(detail, new Point(center.X - (detail.Width / 2), baseY + big.Height));
        }

        var small = SmallSize(radius);
        var min = Text(Minimum.ToString("0.##", culture), family, FontWeights.Normal, small, SecondaryBrush, dpi);
        var max = Text(Maximum.ToString("0.##", culture), family, FontWeights.Normal, small, SecondaryBrush, dpi);
        var endY = center.Y + (radius * 0.5) + (thickness / 2) + 2;
        dc.DrawText(min, new Point(PointOn(center, radius, StartAngle).X - (min.Width / 2), endY));
        dc.DrawText(max, new Point(PointOn(center, radius, StartAngle + Sweep).X - (max.Width / 2), endY));

        var label = Text(Label, family, FontWeights.Normal, LabelSize(radius), foreground, dpi);
        label.MaxTextWidth = w;
        label.MaxLineCount = 1;
        label.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(label, new Point((w - label.Width) / 2, Math.Min(h - label.Height, endY + min.Height)));
    }

    private static FormattedText Text(string text, FontFamily family, FontWeight weight, double size, Brush brush, double dpi) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal), Math.Max(1, size), brush, dpi);

    private static Point PointOn(Point center, double radius, double degrees)
    {
        var rad = degrees * Math.PI / 180;
        return new Point(center.X + (radius * Math.Cos(rad)), center.Y + (radius * Math.Sin(rad)));
    }

    private static StreamGeometry Arc(Point center, double radius, double start, double sweep)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(PointOn(center, radius, start), isFilled: false, isClosed: false);
            ctx.ArcTo(PointOn(center, radius, start + sweep), new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        }

        geometry.Freeze();
        return geometry;
    }

    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(ArcGauge), new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));
}

public enum GaugeSeverity
{
    Normal,
    Caution,
    Critical,
}
