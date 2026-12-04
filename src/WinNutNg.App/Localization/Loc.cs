using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Markup;

namespace WinNutNg.App.Localization;

/// <summary>
/// UI text, from Translations/strings.&lt;culture&gt;.json embedded in the app. A culture without a file of its own uses
/// its parent's (de-AT uses de, zh-HK uses zh-Hant), and a string a translation lacks or leaves empty is in English.
/// The language is fixed at startup.
/// </summary>
public static partial class Loc
{
    private const string ResourcePrefix = "WinNutNg.App.Translations.";
    private const string English = "en";

    private static readonly Dictionary<string, string> EnglishTable = Read(English)
        ?? throw new InvalidOperationException("The English strings are missing from the app.");

    private static readonly ConcurrentDictionary<string, Dictionary<string, string>> Tables = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Lazy<IReadOnlyList<(string Culture, string Name, bool Reviewed)>> Languages = new(FindLanguages);

    public static string Get(string key) =>
        TableFor(CultureInfo.CurrentUICulture).TryGetValue(key, out var text) || EnglishTable.TryGetValue(key, out text)
            ? text
            : $"[{key}]";

    /// <summary>A translated sentence with values put in; see <see cref="Isolate"/> for right-to-left languages.</summary>
    public static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), IsRightToLeft ? [.. args.Select(Isolate)] : args);

    /// <summary>
    /// Languages with a translation, as culture name, the language's own name, and whether a native speaker has reviewed
    /// it (Translations/languages.json). English first. Neutral names let Windows set to any country's variant (de-AT,
    /// fr-CA, zh-HK) find the translation.
    /// </summary>
    public static IReadOnlyList<(string Culture, string Name, bool Reviewed)> AvailableLanguages => Languages.Value;

    private static Dictionary<string, string> TableFor(CultureInfo culture) =>
        Tables.GetOrAdd(culture.Name, _ => Resolve(culture));

    private static Dictionary<string, string> Resolve(CultureInfo culture)
    {
#if DEBUG
        if (culture.Name.Equals(PseudoCulture, StringComparison.OrdinalIgnoreCase))
        {
            return EnglishTable.ToDictionary(p => p.Key, p => Pseudo(p.Value), StringComparer.Ordinal);
        }
#endif
        for (var c = culture; !c.Equals(CultureInfo.InvariantCulture); c = c.Parent)
        {
            if (Read(c.Name) is { } table)
            {
                return table;
            }
        }

        return EnglishTable;
    }

    /// <summary>The strings of one translation file, without empty ones; null if there's no file for the culture.</summary>
    private static Dictionary<string, string>? Read(string culture)
    {
        using var stream = typeof(Loc).Assembly.GetManifestResourceStream($"{ResourcePrefix}strings.{culture}.json");
        if (stream is null)
        {
            return null;
        }

        var strings = JsonSerializer.Deserialize<Dictionary<string, string?>>(stream) ?? [];
        return strings.Where(p => !string.IsNullOrEmpty(p.Value)).ToDictionary(p => p.Key, p => p.Value!, StringComparer.Ordinal);
    }

    private static List<(string Culture, string Name, bool Reviewed)> FindLanguages()
    {
        var reviewed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var stream = typeof(Loc).Assembly.GetManifestResourceStream($"{ResourcePrefix}languages.json"))
        using (var json = stream is null ? null : JsonDocument.Parse(stream))
        {
            if (json is not null && json.RootElement.TryGetProperty("reviewed", out var list))
            {
                reviewed.UnionWith(list.EnumerateArray().Select(e => e.GetString() ?? string.Empty));
            }
        }

        const string Start = ResourcePrefix + "strings.";
        return typeof(Loc).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Start, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal))
            .Select(n => n[Start.Length..^".json".Length])
            .OrderBy(c => c == English ? string.Empty : c, StringComparer.Ordinal)
            .Select(c => (c, Read(c)?.GetValueOrDefault("Language_Name") ?? c, c == English || reviewed.Contains(c)))
            .ToList();
    }

#if DEBUG
    /// <summary>
    /// A pseudo-translation for checking layouts, in Debug builds only: English with accented letters, 40 % longer and in
    /// brackets, so that text that is cut off, or not translated at all, shows. Choose it with "language": "qps-ploc".
    /// </summary>
    public const string PseudoCulture = "qps-ploc";

    private const string Plain = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Accented = "àƀçđéƒĝĥîĵķĺɱñöþǫŕšţûṽŵẋýžÀƁÇĐÉƑĜĤÎĴĶĹṀÑÖÞǪŔŠŢÛṼŴẊÝŽ";

    private static string Pseudo(string text)
    {
        var parts = Placeholder().Split(text);
        var accented = string.Concat(parts.Select(part => Placeholder().IsMatch(part)
            ? part
            : new string([.. part.Select(c => Plain.IndexOf(c, StringComparison.Ordinal) is var i and >= 0 ? Accented[i] : c)])));
        return $"[{accented} {new string('·', Math.Max(1, (int)Math.Round(text.Length * 0.4)))}]";
    }

    [GeneratedRegex(@"(\{\d+(?::[^}]*)?\})")]
    private static partial Regex Placeholder();
#endif
}

/// <summary>XAML: <c>Text="{loc:Tr Settings_Host}"</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension(string key) : MarkupExtension
{
    public string Key { get; set; } = key;

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.Get(Key);
}
