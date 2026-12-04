using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;

namespace WinNutNg.App.Localization;

/// <summary>
/// Right-to-left layout for Arabic and Hebrew. Windows, menus, tooltips and message boxes follow the UI language; values
/// such as host names, addresses and certificate hashes stay left-to-right inside sentences.
/// </summary>
public static partial class Loc
{
    // WPF's text layout ignores embeddings and isolates (U+202A-U+202E, U+2066-U+2069), but honours this mark.
    private const char LeftToRightMark = '\u200E';

    private static bool _directionApplied;

    public static bool IsRightToLeft => CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft;

    public static FlowDirection FlowDirection => IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    /// <summary>
    /// Sets every window, context menu and tooltip to the UI language's direction. Once, at startup, before any window
    /// is created.
    /// </summary>
    public static void ApplyDirection()
    {
        if (!IsRightToLeft || _directionApplied)
        {
            return;
        }

        _directionApplied = true;

        // Window registers FlowDirection metadata of its own in its static constructor (to mirror the title bar), so it
        // can't be overridden for Window itself: that would crash the first window. Let Window register first, then
        // override it for each of the app's windows, which keeps Window's handling.
        RuntimeHelpers.RunClassConstructor(typeof(Window).TypeHandle);
        foreach (var type in typeof(Loc).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(Window))))
        {
            FrameworkElement.FlowDirectionProperty.OverrideMetadata(type, new FrameworkPropertyMetadata(FlowDirection.RightToLeft));
        }

        // A default isn't inherited, so the windows' content would still lay out left to right: set it on each window
        // too, when it loads, before its first frame.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => ((FrameworkElement)sender).FlowDirection = FlowDirection.RightToLeft));

        // Menus and tooltips open in popups of their own, outside the window's tree.
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
            new RoutedEventHandler((sender, _) => ((FrameworkElement)sender).FlowDirection = FlowDirection.RightToLeft));
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent,
            new RoutedEventHandler((sender, _) => ((FrameworkElement)sender).FlowDirection = FlowDirection.RightToLeft));
    }

    /// <summary>
    /// A value put into a right-to-left sentence: kept left-to-right when it is written left to right, so that
    /// "ups@192.168.1.10" or ".NET 10.0.1" isn't reordered around its punctuation. A left-to-right mark on each side
    /// makes the punctuation at its ends belong to it. Values in Arabic or Hebrew, and every value in a left-to-right
    /// language, are left as they are.
    /// </summary>
    internal static object? Isolate(object? value)
    {
        // Numbers, dates and durations keep their format ({1:00}); the culture lays them out.
        if (!IsRightToLeft || value is null or IFormattable)
        {
            return value;
        }

        var text = value.ToString() ?? string.Empty;
        return text.Length == 0 || HasRightToLeftLetter(text) ? text : $"{LeftToRightMark}{text}{LeftToRightMark}";
    }

    private static bool HasRightToLeftLetter(string text)
    {
        foreach (var c in text)
        {
            // Hebrew, Arabic, Syriac, Thaana, N'Ko and their presentation forms.
            if (c is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF')
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Message boxes that read right to left in Arabic and Hebrew.</summary>
public static class Dialog
{
    public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var options = Loc.IsRightToLeft ? MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign : MessageBoxOptions.None;
        return owner is null
            ? MessageBox.Show(text, caption, button, icon, defaultResult, options)
            : MessageBox.Show(owner, text, caption, button, icon, defaultResult, options);
    }
}
