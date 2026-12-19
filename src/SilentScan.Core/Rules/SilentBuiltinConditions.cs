using System.Text.RegularExpressions;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal readonly record struct LikeComparison(char? Escape, bool NationalOperand);

internal static partial class SilentBuiltinConditions
{
    private const int DefaultStrLength = 10;
    private const int MaxStrLength = 8000;

    private const int MaxStrDecimal = 16;

    private const int ExactDigitsThroughFloat = 15;

    private const int TinyIntDigits = 3;

    private const int SmallIntDigits = 5;

    private const int IntDigits = 10;

    private const int BigIntDigits = 19;

    private const int SmallMoneyIntegerDigits = 6;

    private const int SmallMoneyDigits = 10;

    private const int MoneyIntegerDigits = 15;

    private const int MoneyDigits = 19;

    private const int MoneyScale = 4;

    private const string EbcdicCollationPrefix = "SQL_EBCDIC";

    private const string RomanshCollationPrefix = "Romansh_100_";

    private const int WesternCodePage = 1252;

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
        var takesInAccentedLetters = !collation.IsAccentInsensitive
            && !collation.Name.StartsWith(RomanshCollationPrefix, StringComparison.OrdinalIgnoreCase)
            && (holdsAnyCharacter || HoldsAccentedLetters(collation))
            && sets.Any(set => set.Ranges.Any(SpansTheAlphabet));
        return takesInOtherDigits
            || takesInAccentedLetters
            || collation.IsCaseSensitive && !ordersCasesApart && sets.Any(SpellsOneLetterCase);
    }

    private static bool HoldsAccentedLetters(Collation collation) =>
        CollationCodePageCatalog.TryGetCodePage(collation.Name) == WesternCodePage
        && !collation.Name.StartsWith(EbcdicCollationPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool SpansTheAlphabet(LikeRange range) =>
        char.IsAsciiLetter(range.Low) && char.IsAsciiLetter(range.High)
        && char.ToLowerInvariant(range.Low) == 'a' && char.ToLowerInvariant(range.High) == 'z';

    private static bool IsDigitRange(LikeRange range) => char.IsAsciiDigit(range.Low) && char.IsAsciiDigit(range.High) && range.Low < range.High;

    private static bool CodePageHoldsOtherDigits(Collation collation) =>
        CollationCodePageCatalog.TryGetCodePage(collation.Name) is { } codePage && !CodePagesWithoutOtherDigits.Contains(codePage);

    private static bool SpellsOneLetterCase(LikeSet set) =>
        set.Ranges.Contains(new LikeRange('a', 'z')) != set.Ranges.Contains(new LikeRange('A', 'Z'));

    public static bool FloatCannotHoldEveryValue(SqlType source) =>
        source.Category is SqlTypeCategory.BigInt or SqlTypeCategory.Money
        || (source.Category == SqlTypeCategory.Decimal && (source.Precision ?? 18) > ExactDigitsThroughFloat);

    public static bool StrCanLoseDigits(SqlType source, int? length, int? decimalDigits = null)
    {
        var (integerDigits, digits, scale, isUnsigned) = source.Category switch
        {
            SqlTypeCategory.TinyInt => (TinyIntDigits, TinyIntDigits, 0, true),
            SqlTypeCategory.SmallInt => (SmallIntDigits, SmallIntDigits, 0, false),
            SqlTypeCategory.Int => (IntDigits, IntDigits, 0, false),
            SqlTypeCategory.BigInt => (BigIntDigits, BigIntDigits, 0, false),
            SqlTypeCategory.SmallMoney => (SmallMoneyIntegerDigits, SmallMoneyDigits, MoneyScale, false),
            SqlTypeCategory.Money => (MoneyIntegerDigits, MoneyDigits, MoneyScale, false),
            SqlTypeCategory.Decimal => ((source.Precision ?? 18) - (source.Scale ?? 0), source.Precision ?? 18, source.Scale ?? 0, false),
            _ => (0, 0, 0, false),
        };
        if (digits == 0 || length is < 1 or > MaxStrLength || decimalDigits < 0)
        {
            return false;
        }

        var width = length ?? DefaultStrLength;
        var minWidthForInteger = integerDigits + (isUnsigned ? 0 : 1);
        if (minWidthForInteger > width || digits > ExactDigitsThroughFloat)
        {
            return true;
        }

        if (scale <= 0)
        {
            return false;
        }

        var requestedDecimals = Math.Clamp(decimalDigits ?? 0, 0, MaxStrDecimal);
        var availableDecimals = Math.Max(0, width - minWidthForInteger - 1);
        var keptDecimals = Math.Min(requestedDecimals, availableDecimals);
        return keptDecimals < scale;
    }

    public static bool FormatPrintsMinutesForTheMonth(string format) => MinutesBesideADatePartRegex().IsMatch(format);

    [GeneratedRegex(@"y[-/. ]?mm(?!m)|(?<![:Hhm]|[Hh][-. ])mm[-/. ]?(?:d|y)", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex MinutesBesideADatePartRegex();
}
