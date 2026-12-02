using System.Text;

namespace WinNutNg.Nut;

/// <summary>
/// Splits and builds lines of the NUT network protocol. Arguments are separated by spaces; an argument may be
/// enclosed in double quotes to contain spaces, and a backslash escapes the next character (<c>\"</c>, <c>\\</c>).
/// </summary>
public static class NutTokenizer
{
    /// <summary>Splits one protocol line into its arguments, removing quotes and escapes.</summary>
    public static IReadOnlyList<string> Tokenize(string line)
    {
        ArgumentNullException.ThrowIfNull(line);

        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (c == '\\' && i + 1 < line.Length)
            {
                current.Append(line[++i]);
                inToken = true;
            }
            else if (c == '"')
            {
                inQuotes = !inQuotes;
                inToken = true; // "" is a valid, empty argument.
            }
            else if (c == ' ' && !inQuotes)
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
            }
            else
            {
                current.Append(c);
                inToken = true;
            }
        }

        if (inToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    /// <summary>Quotes an argument for sending to upsd when it contains spaces, quotes or backslashes.</summary>
    /// <exception cref="ArgumentException">The argument contains a line break, which would inject a command.</exception>
    public static string Quote(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);

        if (argument.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("NUT arguments cannot contain line breaks.", nameof(argument));
        }

        if (argument.Length > 0 && argument.AsSpan().IndexOfAny(" \"\\\t") < 0)
        {
            return argument;
        }

        var sb = new StringBuilder(argument.Length + 2).Append('"');
        foreach (var c in argument)
        {
            if (c is '"' or '\\')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }

        return sb.Append('"').ToString();
    }

    /// <summary>Builds a command line from a verb and arguments, quoting each argument as needed.</summary>
    public static string BuildCommand(string verb, params ReadOnlySpan<string> arguments)
    {
        var sb = new StringBuilder(verb);
        foreach (var argument in arguments)
        {
            sb.Append(' ').Append(Quote(argument));
        }

        return sb.ToString();
    }
}
