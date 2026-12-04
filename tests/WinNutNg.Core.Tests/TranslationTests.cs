using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinNutNg.Core.Tests;

/// <summary>
/// Checks the UI text in src/WinNutNg.App/Translations against English, so that a translation edited by hand or on
/// Weblate can't break the app. A missing or empty string is fine: the app shows it in English.
/// </summary>
public sealed partial class TranslationTests
{
    private static readonly string Folder = Path.Combine(RepositoryRoot(), "src", "WinNutNg.App", "Translations");

    private static readonly Dictionary<string, string> English = ReadStrings("en");

    public static TheoryData<string> Cultures()
    {
        var data = new TheoryData<string>();
        foreach (var culture in AllCultures().Where(c => c != "en"))
        {
            data.Add(culture);
        }

        return data;
    }

    public static TheoryData<string> AllLanguages()
    {
        var data = new TheoryData<string>();
        foreach (var culture in AllCultures())
        {
            data.Add(culture);
        }

        return data;
    }

    [Fact]
    public void English_has_every_string()
    {
        Assert.NotEmpty(English);
        Assert.Empty(English.Where(p => string.IsNullOrWhiteSpace(p.Value)).Select(p => p.Key));
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void A_translation_has_only_English_keys_and_the_same_placeholders(string culture)
    {
        var strings = ReadStrings(culture);
        var problems = new List<string>();
        problems.AddRange(strings.Keys.Except(English.Keys).Select(k => $"{k}: not in English"));
        foreach (var (key, text) in strings.Where(p => !string.IsNullOrEmpty(p.Value) && English.ContainsKey(p.Key)))
        {
            var expected = Placeholders(English[key]);
            var actual = Placeholders(text);
            if (!expected.SequenceEqual(actual))
            {
                problems.Add($"{key}: placeholders {string.Join(" ", actual)}, English has {string.Join(" ", expected)}");
            }
        }

        Assert.Empty(problems);
    }

    [Theory]
    [MemberData(nameof(AllLanguages))]
    public void No_string_has_control_characters(string culture)
    {
        // Line breaks are fine; anything else (a stray \x01 from a bad replacement, say) shows as a box or nothing, and
        // Weblate refuses to read the file.
        var problems = ReadStrings(culture)
            .Where(p => p.Value.Any(c => char.IsControl(c) && c != (char)10))
            .Select(p => p.Key);
        Assert.Empty(problems);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void A_translation_names_its_language_and_is_a_real_culture(string culture)
    {
        var name = ReadStrings(culture).GetValueOrDefault("Language_Name");
        Assert.False(string.IsNullOrWhiteSpace(name), "Language_Name is missing");
        Assert.NotEqual(English["Language_Name"], name);

        // The file's name is the culture as .NET writes it (zh-Hans, pt-BR), so the app finds it.
        Assert.Equal(culture, CultureInfo.GetCultureInfo(culture).Name);
    }

    [Fact]
    public void Every_language_is_in_SatelliteResourceLanguages()
    {
        // Without it, .NET's own messages (such as file dialogs' errors) stay in English.
        var project = File.ReadAllText(Path.Combine(Folder, "..", "WinNutNg.App.csproj"));
        var listed = SatelliteLanguages().Match(project).Groups[1].Value.Split(';');
        Assert.Empty(AllCultures().Except(listed));
    }

    [Fact]
    public void Reviewed_languages_and_comments_refer_to_what_exists()
    {
        using var languages = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, "languages.json")));
        var reviewed = languages.RootElement.GetProperty("reviewed").EnumerateArray().Select(e => e.GetString()!);
        Assert.Empty(reviewed.Except(AllCultures()));

        var context = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(Folder, "context.json")))!;
        Assert.Empty(context.Keys.Except(English.Keys));
    }

    private static IEnumerable<string> AllCultures() =>
        Directory.GetFiles(Folder, "strings.*.json").Select(f => Path.GetFileName(f)["strings.".Length..^".json".Length]).Order(StringComparer.Ordinal);

    private static Dictionary<string, string> ReadStrings(string culture)
    {
        var strings = JsonSerializer.Deserialize<Dictionary<string, string?>>(File.ReadAllText(Path.Combine(Folder, $"strings.{culture}.json")));
        Assert.NotNull(strings);
        return strings.ToDictionary(p => p.Key, p => p.Value ?? string.Empty);
    }

    private static List<string> Placeholders(string text) =>
        [.. Placeholder().Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal)];

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WinNutNg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("WinNutNg.slnx not found above the test's folder.");
    }

    // Numbered placeholders for string.Format, and the named ones that Action_Placeholders_Help lists for users to type.
    // Weblate checks the same with the component flag placeholders:r"\{[a-z_0-9]+(:[^}]*)?\}".
    [GeneratedRegex(@"\{[a-z_0-9]+(?::[^}]*)?\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex("<SatelliteResourceLanguages>([^<]*)</SatelliteResourceLanguages>")]
    private static partial Regex SatelliteLanguages();
}
