using System.Text.RegularExpressions;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal readonly record struct LikeComparison(char? Escape, bool NationalOperand);

internal static partial class SilentBuiltinConditions
{
    private const int DefaultStrLength = 10;

    private const int ExactDigitsThroughFloat = 15;

    private const int IntDigits = 10;

    private const int BigIntDigits = 19;

    private const string EbcdicCollationPrefix = "SQL_EBCDIC";

    private static readonly int[] CodePagesWithoutOtherDigits = [1250, 1251];

    public static bool LikeRangeMatchesOtherCharacters(string pattern, SqlType operand, Collation collation, LikeComparison comparison)
    {
        if (!operand.IsStringFamily || collation.Name.Contains("_BIN", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var holdsAnyCharacter = operand.IsUnicodeString || collation.IsUtf8;
        var comparesAsUnicode = holdsAnyCharacter || comparison.NationalOperand;
        if (LikePatternSets.OfAPatternThatCanMatch(pattern, comparison.Escape, collation.IsSqlFamily && !comparesAsUnicode) is not { } sets)
        {
            return false;
        }

        var takesInOtherDigits = holdsAnyCharacter
            ? sets.Any(set => !set.ListsNonAsciiCharacters && set.Ranges.Any(IsDigitRange))
            : (comparesAsUnicode || !collation.IsSqlFamily)
                && CodePageHoldsOtherDigits(collation)
                && sets.Any(set => !set.ListsNonAsciiCharacters && set.Ranges.Contains(new LikeRange('0', '9')));
        var ordersCasesApart = !comparesAsUnicode && collation.Name.StartsWith(EbcdicCollationPrefix, StringComparison.OrdinalIgnoreCase);
        return takesInOtherDigits || collation.IsCaseSensitive && !ordersCasesApart && sets.Any(SpellsOneLetterCase);
    }

    private static bool IsDigitRange(LikeRange range) => char.IsAsciiDigit(range.Low) && char.IsAsciiDigit(range.High) && range.Low < range.High;

    private static bool CodePageHoldsOtherDigits(Collation collation) =>
        CollationCodePageCatalog.TryGetCodePage(collation.Name) is { } codePage && !CodePagesWithoutOtherDigits.Contains(codePage);

    private static bool SpellsOneLetterCase(LikeSet set) =>
        set.Ranges.Contains(new LikeRange('a', 'z')) != set.Ranges.Contains(new LikeRange('A', 'Z'));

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

    [GeneratedRegex(@"y[-/. ]?mm(?!m)|(?<![:Hhm]|[Hh][-. ])mm[-/. ]?(?:d|y)", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex MinutesBesideADatePartRegex();
}
