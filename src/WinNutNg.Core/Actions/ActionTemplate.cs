using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinNutNg.Core.Actions;

/// <summary>
/// Fills <c>{event}</c>, <c>{ups}</c>, <c>{ups_id}</c>, <c>{status}</c>, <c>{charge}</c>, <c>{runtime}</c>, <c>{time}</c>,
/// <c>{detail}</c>, <c>{message}</c>, <c>{test}</c> and <c>{priority}</c> into a webhook URL, body or header, or an email. A JSON body
/// isn't confused by its own braces: only <c>{word}</c> is a placeholder, and unknown ones are left as they are.
/// <c>{priority:4:3}</c> writes the first value for an urgent event and the second otherwise, for services that number
/// their priorities in their own way (ntfy 1 to 5, Gotify 0 to 10); <c>{test:…:…}</c> works the same way.
/// </summary>
public static partial class ActionTemplate
{
    public static string Expand(string template, ActionContext context, Func<string, string>? escape = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(context);
        var values = context.Values();
        return Placeholder().Replace(template, m =>
        {
            if (!values.TryGetValue(m.Groups[1].Value, out var value))
            {
                return m.Value;
            }

            if (m.Groups[2].Success)
            {
                // {name:yes:no}: only for a value that is on or off.
                if (value is not ("1" or "true" or "0" or "false"))
                {
                    return m.Value;
                }

                value = value is "1" or "true" ? m.Groups[2].Value : m.Groups[3].Value;
            }

            return escape is null ? value : escape(value);
        });
    }

    // Valid JSON that keeps accented and other non-ASCII letters readable; the result is never put into HTML.
    private static readonly JsonSerializerOptions JsonText = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>For inside a JSON string: the value without its surrounding quotes.</summary>
    public static string JsonEscape(string value) => JsonSerializer.Serialize(value, JsonText)[1..^1];

    public static bool IsJson(string contentType) => contentType.Contains("json", StringComparison.OrdinalIgnoreCase);

    // {word}, or {word:yes:no} with two plain values (letters, digits, '.', '+', '-'), possibly empty.
    [GeneratedRegex(@"\{([a-z_]+)(?::([\w.+-]*):([\w.+-]*))?\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
