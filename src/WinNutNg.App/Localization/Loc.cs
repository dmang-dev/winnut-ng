using System.Globalization;
using System.Resources;
using System.Windows.Markup;

namespace WinNutNg.App.Localization;

/// <summary>Looks up UI text in Resources/Strings*.resx. The language is fixed at startup.</summary>
public static class Loc
{
    private static readonly ResourceManager Resources = new("WinNutNg.App.Resources.Strings", typeof(Loc).Assembly);

    /// <summary>Languages with a translation, as culture name and native display name.</summary>
    public static IReadOnlyList<(string Culture, string Name)> AvailableLanguages { get; } =
    [
        ("en-US", "English"),
        ("de-DE", "Deutsch"),
        ("fr-FR", "Français"),
        ("ru-RU", "Русский"),
        ("uk-UA", "Українська"),
        ("zh-CN", "简体中文"),
        ("zh-TW", "繁體中文"),
    ];

    public static string Get(string key) =>
        Resources.GetString(key, CultureInfo.CurrentUICulture) ?? $"[{key}]";

    public static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), args);
}

/// <summary>XAML: <c>Text="{loc:Tr Settings_Host}"</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension(string key) : MarkupExtension
{
    public string Key { get; set; } = key;

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.Get(Key);
}
