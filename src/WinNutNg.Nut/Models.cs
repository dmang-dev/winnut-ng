namespace WinNutNg.Nut;

/// <summary>A UPS as listed by <c>LIST UPS</c>.</summary>
public sealed record UpsDevice(string Name, string Description);

/// <summary>A UPS command as listed by <c>LIST CMD</c>.</summary>
public sealed record UpsCommand(string Name);

/// <summary>What kind of value a variable holds, from <c>GET TYPE</c>.</summary>
public enum VariableKind
{
    /// <summary>A number, with a dot for decimals. Also what a variable without a type is.</summary>
    Number,

    /// <summary>Text (<c>STRING</c>), up to <see cref="VariableType.MaxLength"/> characters.</summary>
    Text,

    /// <summary>One of the values <c>LIST ENUM</c> gives (<c>ENUM</c>).</summary>
    Choice,

    /// <summary>A number within one of the ranges <c>LIST RANGE</c> gives.</summary>
    Range,
}

/// <summary>A variable's type, from <c>GET TYPE</c>.</summary>
public sealed record VariableType(bool IsWritable, VariableKind Kind, int? MaxLength = null)
{
    /// <summary>Reads the type words after <c>TYPE &lt;ups&gt; &lt;var&gt;</c>, such as <c>RW STRING:32</c> or <c>RW ENUM</c>.</summary>
    public static VariableType Parse(IEnumerable<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        var writable = false;
        var kind = VariableKind.Number;
        int? maxLength = null;
        foreach (var word in words)
        {
            var upper = word.ToUpperInvariant();
            if (upper == "RW")
            {
                writable = true;
            }
            else if (upper == "ENUM")
            {
                kind = VariableKind.Choice;
            }
            else if (upper == "RANGE")
            {
                kind = VariableKind.Range;
            }
            else if (upper.StartsWith("STRING", StringComparison.Ordinal))
            {
                kind = VariableKind.Text;
                var colon = upper.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0 && int.TryParse(upper.AsSpan(colon + 1), System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0)
                {
                    maxLength = n;
                }
            }
        }

        return new VariableType(writable, kind, maxLength);
    }
}

/// <summary>One allowed range of a <see cref="VariableKind.Range"/> variable, from <c>LIST RANGE</c>, as upsd wrote it.</summary>
public sealed record ValueRange(string Minimum, string Maximum);

/// <summary>What became of a <c>SET VAR</c> or <c>INSTCMD</c> sent with tracking on, from <c>GET TRACKING &lt;id&gt;</c>.</summary>
public enum TrackingStatus
{
    /// <summary>The driver hasn't answered yet.</summary>
    Pending,

    /// <summary>The driver carried it out.</summary>
    Success,

    /// <summary>The driver reports that it failed.</summary>
    Failed,

    /// <summary>upsd doesn't know the id (any more), or gave an answer this client doesn't know.</summary>
    Unknown,
}
