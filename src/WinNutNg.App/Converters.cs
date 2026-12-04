using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using WinNutNg.App.ViewModels;
using WinNutNg.Core.Platform;

namespace WinNutNg.App;

/// <summary>Maps a <see cref="Severity"/> to a color that reads on both light and dark backgrounds.</summary>
public sealed class SeverityToBrushConverter : IValueConverter
{
    private static readonly Dictionary<Severity, Color> Colors = new()
    {
        [Severity.Neutral] = Color.FromRgb(0x8A, 0x8A, 0x8A),
        [Severity.Success] = Color.FromRgb(0x2E, 0xA0, 0x43),
        [Severity.Caution] = Color.FromRgb(0xD9, 0x8E, 0x04),
        [Severity.Critical] = Color.FromRgb(0xD8, 0x3B, 0x3B),
    };

    /// <summary>0–255; set below 255 for tinted backgrounds.</summary>
    public byte Alpha { get; set; } = 255;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var color = Colors[value is Severity s ? s : Severity.Neutral];
        var brush = new SolidColorBrush(Color.FromArgb(Alpha, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Visible when the value is true / non-null / a non-empty string / a non-zero count. ConverterParameter=Invert flips it.</summary>
public sealed class VisibleWhenConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var truthy = value switch
        {
            null => false,
            bool b => b,
            string s => s.Length > 0,
            int i => i != 0,
            System.Collections.ICollection c => c.Count > 0,
            _ => true,
        };
        if (parameter is "Invert")
        {
            truthy = !truthy;
        }

        return truthy ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>For a <see cref="PowerAction"/>: a warning if this computer can't do it, else an empty string.</summary>
public sealed class PowerActionWarningConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        PowerAction.Sleep when !PowerActions.IsAvailable(PowerAction.Sleep) => Localization.Loc.Get("Power_SleepUnavailable"),
        PowerAction.Hibernate when !PowerActions.IsAvailable(PowerAction.Hibernate) => Localization.Loc.Get("Power_HibernateUnavailable"),
        _ => string.Empty,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Bool negation, for IsEnabled bindings.</summary>
public sealed class NotConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}
