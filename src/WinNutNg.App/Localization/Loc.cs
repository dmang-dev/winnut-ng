using System.Globalization;
using System.Resources;
using System.Windows.Markup;

namespace WinNutNg.App.Localization;

/// <summary>Looks up UI text in Resources/Strings*.resx. The language is fixed at startup.</summary>
public static partial class Loc
{
    private static readonly ResourceManager Resources = new("WinNutNg.App.Resources.Strings", typeof(Loc).Assembly);

    public static string Get(string key) =>
        Resources.GetString(key, CultureInfo.CurrentUICulture) ?? $"[{key}]";

    /// <summary>A translated sentence with values put in; see <see cref="Isolate"/> for right-to-left languages.</summary>
    public static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), IsRightToLeft ? [.. args.Select(Isolate)] : args);
}

/// <summary>XAML: <c>Text="{loc:Tr Settings_Host}"</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension(string key) : MarkupExtension
{
    public string Key { get; set; } = key;

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.Get(Key);
}
