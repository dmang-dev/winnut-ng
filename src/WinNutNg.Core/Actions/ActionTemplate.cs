using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinNutNg.Core.Actions;

/// <summary>
/// Fills <c>{event}</c>, <c>{ups}</c>, <c>{ups_id}</c>, <c>{status}</c>, <c>{charge}</c>, <c>{runtime}</c>, <c>{time}</c>,
/// <c>{detail}</c>, <c>{message}</c>, <c>{test}</c> and <c>{priority}</c> into a webhook URL, body or header, or an email. A JSON body
/// isn't confused by its own braces: only <c>{word}</c> is a placeholder, and unknown ones are left as they are.
/// </summary>
public static partial class ActionTemplate
{
    public static string Expand(string template, ActionContext context, Func<string, string>? escape = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(context);
        var values = context.Values();
        return Placeholder().Replace(template, m =>
            values.TryGetValue(m.Groups[1].Value, out var value) ? (escape is null ? value : escape(value)) : m.Value);
    }

    // Valid JSON that keeps accented and other non-ASCII letters readable; the result is never put into HTML.
    private static readonly JsonSerializerOptions JsonText = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>For inside a JSON string: the value without its surrounding quotes.</summary>
    public static string JsonEscape(string value) => JsonSerializer.Serialize(value, JsonText)[1..^1];

    public static bool IsJson(string contentType) => contentType.Contains("json", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\{([a-z_]+)\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
