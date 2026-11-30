using System.Text.RegularExpressions;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal static partial class SilentBuiltinConditions
{
    private const int DefaultStrLength = 10;

    private const int ExactDigitsThroughFloat = 15;

    private const int IntDigits = 10;

    private const int BigIntDigits = 19;

    public static bool LikeRangeMatchesOtherCharacters(string pattern, SqlType operand, Collation collation)
    {
        if (!operand.IsStringFamily || collation.Name.Contains("_BIN", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var matchesOtherDigits = DigitRangeRegex().IsMatch(pattern)
            && (operand.IsUnicodeString || !collation.Name.StartsWith("SQL_", StringComparison.OrdinalIgnoreCase));
        return matchesOtherDigits || collation.IsCaseSensitive && LetterRangeRegex().IsMatch(pattern);
    }

    public static bool StrCanLoseDigits(SqlType source, int? length)
    {
        var (integerDigits, digits) = source.Category switch
        {
            SqlTypeCategory.Int => (IntDigits, IntDigits),
            SqlTypeCategory.BigInt => (BigIntDigits, BigIntDigits),
            SqlTypeCategory.Decimal => ((source.Precision ?? 18) - (source.Scale ?? 0), source.Precision ?? 18),
            _ => (0, 0),
        };
        var width = length ?? DefaultStrLength;
        return integerDigits > width || integerDigits > ExactDigitsThroughFloat && digits > ExactDigitsThroughFloat;
    }

    public static bool FormatPrintsMinutesForTheMonth(string format) => MinutesBesideADatePartRegex().IsMatch(format);

    [GeneratedRegex(@"\[\^?0-9\]", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex DigitRangeRegex();

    [GeneratedRegex(@"\[\^?(?:a-z|A-Z)\]", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex LetterRangeRegex();

    [GeneratedRegex(@"y[-/. ]?mm(?!m)|(?<![:Hhm]|[Hh][-. ])mm[-/. ]?(?:d|y)", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex MinutesBesideADatePartRegex();
}
