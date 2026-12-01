using System.Text.RegularExpressions;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static partial class RegexpSeekability
{
    public static bool RangeHoldsALetter(string pattern)
    {
        for (var index = 1; index < pattern.Length && char.IsAsciiLetterOrDigit(pattern[index]); index++)
        {
            if (index + 1 < pattern.Length && pattern[index + 1] is '?' or '*' or '{')
            {
                return false;
            }

            if (char.IsAsciiLetter(pattern[index]))
            {
                return true;
            }
        }

        return false;
    }

    public static int? MaximumValueLength(SqlType type, string flags)
    {
        if (flags.Any(flag => flag is not ('c' or 'i' or 'm' or 's'))
            || type.Category is not (SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar)
            || type.Collation is not { Name: var collation }
            || !CheckedCollation().IsMatch(collation))
        {
            return null;
        }

        if (type.IsMax)
        {
            return int.MaxValue;
        }

        return type.LengthKnown ? type.Length : null;
    }

    public static RangeEnd RangeEndOf(SqlType type)
    {
        if (type.Collation is not { Name: var collation } || !CaseSensitiveDictionary().IsMatch(collation))
        {
            return RangeEnd.ExcludesNextValue;
        }

        var wide = type.Category is SqlTypeCategory.NChar or SqlTypeCategory.NVarChar
            || collation.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase);
        if (wide)
        {
            return RangeEnd.IncludesNextLowercaseLetter;
        }

        return collation.StartsWith("SQL_", StringComparison.OrdinalIgnoreCase)
            ? RangeEnd.IncludesNextUppercaseLetterAfterLowercasePrefix
            : RangeEnd.IncludesNextLowercaseLetterOrDigitNine;
    }

    public static bool PadsToItsLength(SqlType type) => type.Category is SqlTypeCategory.Char or SqlTypeCategory.NChar;

    [GeneratedRegex(@"^(SQL_Latin1_General_CP1_(CI|CS)_AS|Latin1_General_(100_)?((CI_AS|CS_AS)(_SC(_UTF8)?)?|CI_AI|BIN2?))\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CheckedCollation();

    [GeneratedRegex(@"^(SQL_Latin1_General_CP1_CS_AS|Latin1_General_(100_)?CS_AS(_SC(_UTF8)?)?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CaseSensitiveDictionary();

    public static char? LastCaseFlag(string flags)
    {
        var last = flags.LastIndexOfAny(['c', 'i']);
        return last < 0 ? null : flags[last];
    }
}
