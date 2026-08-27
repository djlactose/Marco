namespace Marco.Core.Inventory;

/// <summary>How an installed-software version is compared against the operand of a search.
/// <see cref="Any"/> means "no version filter" and always matches.</summary>
public enum VersionOperator
{
    Any = 0,
    LessThan,
    LessOrEqual,
    Equal,
    GreaterOrEqual,
    GreaterThan,
}

/// <summary>
/// Lenient comparison of the version strings that turn up in the uninstall keys and in distro package lists.
/// <see cref="Marco.Core.Update.MarcoVersion"/> deliberately rejects anything it doesn't fully understand — right
/// for deciding whether to install an update, useless here, where the real data looks like "11.0.23.4 (x64)",
/// "2019.1", "1.2.3.4-r2", "1:2.5.1-5ubuntu1" and "24.09". So this reads the leading dotted numeric run (past any
/// Debian epoch) and ignores the rest, and is
/// explicit about failing rather than guessing: a string with no leading digit does not compare at all, and the
/// caller is expected to report how many entries that excluded. Pure, no I/O.
/// </summary>
public static class SoftwareVersion
{
    /// <summary>Enough for any real product version; guards against a pathological string.</summary>
    private const int MaxComponents = 8;

    /// <summary>Reads the leading dotted numeric run: "11.0.23.4 (x64)" → [11, 0, 23, 4]. A leading "v" is
    /// allowed when a digit follows it. False when the string has no leading digit at all ("latest", "", null),
    /// which is the signal that this entry cannot take part in a version comparison.</summary>
    public static bool TryParse(string? text, out int[] parts)
    {
        parts = Array.Empty<int>();
        if (string.IsNullOrWhiteSpace(text)) return false;

        var s = text.AsSpan().Trim();
        if (s.Length > 1 && (s[0] is 'v' or 'V') && char.IsAsciiDigit(s[1])) s = s[1..];

        // Debian/rpm epoch ("1:2.5.1-5ubuntu1"): that leading number is the epoch, not the version. Nobody types
        // an epoch into a search box — they mean the upstream version — so skip it. Comparing against it instead
        // would file every epoch-carrying package under "version < 2".
        int colon = s.IndexOf(':');
        if (colon > 0 && colon + 1 < s.Length && char.IsAsciiDigit(s[colon + 1]))
        {
            bool isEpoch = true;
            for (int k = 0; k < colon; k++) if (!char.IsAsciiDigit(s[k])) { isEpoch = false; break; }
            if (isEpoch) s = s[(colon + 1)..];
        }
        if (s.Length == 0 || !char.IsAsciiDigit(s[0])) return false;

        var list = new List<int>(MaxComponents);
        int i = 0;
        while (i < s.Length && list.Count < MaxComponents && char.IsAsciiDigit(s[i]))
        {
            long value = 0;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                // Saturate rather than overflow: a 20-digit "version" still compares as "very large".
                if (value <= int.MaxValue) value = (value * 10) + (s[i] - '0');
                i++;
            }
            list.Add(value > int.MaxValue ? int.MaxValue : (int)value);

            // Continue only across a dot that is actually followed by another number; "1.2-rc" stops at the dash,
            // "1.2." stops at the trailing dot.
            if (i + 1 < s.Length && s[i] == '.' && char.IsAsciiDigit(s[i + 1])) i++;
            else break;
        }

        parts = list.ToArray();
        return parts.Length > 0;
    }

    /// <summary>Component-wise compare with the shorter side zero-padded, so "11" == "11.0.0". False when either
    /// side has no parseable version — deliberately not "equal" and not "less", because an unknown version is not
    /// evidence of anything.</summary>
    public static bool TryCompare(string? a, string? b, out int result)
    {
        result = 0;
        if (!TryParse(a, out var left) || !TryParse(b, out var right)) return false;

        int length = Math.Max(left.Length, right.Length);
        for (int i = 0; i < length; i++)
        {
            int x = i < left.Length ? left[i] : 0;
            int y = i < right.Length ? right[i] : 0;
            if (x == y) continue;
            result = x < y ? -1 : 1;
            return true;
        }
        return true; // equal; result stays 0
    }

    /// <summary>Whether <paramref name="version"/> satisfies the filter. An unparseable version never satisfies an
    /// active filter (an unparseable <paramref name="operand"/> likewise matches nothing, so a half-typed operand
    /// shows an empty result rather than everything).</summary>
    public static bool Satisfies(string? version, VersionOperator op, string? operand)
    {
        if (op == VersionOperator.Any) return true;
        if (!TryCompare(version, operand, out var cmp)) return false;

        return op switch
        {
            VersionOperator.LessThan => cmp < 0,
            VersionOperator.LessOrEqual => cmp <= 0,
            VersionOperator.Equal => cmp == 0,
            VersionOperator.GreaterOrEqual => cmp >= 0,
            VersionOperator.GreaterThan => cmp > 0,
            _ => true,
        };
    }

    /// <summary>The operator as it reads in the UI and in an exported header ("&lt;", "&gt;=", …).</summary>
    public static string Symbol(VersionOperator op) => op switch
    {
        VersionOperator.LessThan => "<",
        VersionOperator.LessOrEqual => "<=",
        VersionOperator.Equal => "=",
        VersionOperator.GreaterOrEqual => ">=",
        VersionOperator.GreaterThan => ">",
        _ => "",
    };
}
