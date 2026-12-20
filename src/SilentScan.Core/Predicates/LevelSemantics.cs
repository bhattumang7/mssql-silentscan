using System.Globalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class LevelSemantics
{
    public const int BoundaryLevel = 130;

    private const int DefaultTemporalScale = 7;

    private const int MillisecondScale = 3;

    private const int MinimumTiePronePrecision = 18;

    private const int MinimumTieProneScale = 4;

    private const long TicksPerMillisecond = 10_000;

    private const long TicksPerTenMilliseconds = 100_000;

    private const long TicksPerSecond = 10_000_000;

    private const int LegacyFirstTickFraction3 = 90_000;

    private const int ExactFirstTickFraction3 = 100_000;

    private const int LegacySecondTickFraction3 = 210_000;

    private const int ExactSecondTickFraction3 = 200_000;

    private static readonly HashSet<SqlTypeCategory> NumericTargets =
    [
        SqlTypeCategory.TinyInt, SqlTypeCategory.SmallInt, SqlTypeCategory.Int, SqlTypeCategory.BigInt, SqlTypeCategory.Bit,
        SqlTypeCategory.Decimal, SqlTypeCategory.Money, SqlTypeCategory.SmallMoney, SqlTypeCategory.Real, SqlTypeCategory.Float,
    ];

    private static readonly HashSet<SqlTypeCategory> BinaryTargets = [SqlTypeCategory.Binary, SqlTypeCategory.VarBinary];

    private static readonly HashSet<SqlTypeCategory> StringSources =
        [SqlTypeCategory.Char, SqlTypeCategory.VarChar, SqlTypeCategory.NChar, SqlTypeCategory.NVarChar];

    private static readonly HashSet<SqlTypeCategory> IntegerTargets =
        [SqlTypeCategory.TinyInt, SqlTypeCategory.SmallInt, SqlTypeCategory.Int, SqlTypeCategory.BigInt];

    private static readonly HashSet<SqlTypeCategory> BinarySourceTargets =
    [
        SqlTypeCategory.TinyInt, SqlTypeCategory.SmallInt, SqlTypeCategory.Int, SqlTypeCategory.BigInt, SqlTypeCategory.Bit,
        SqlTypeCategory.Decimal, SqlTypeCategory.Money, SqlTypeCategory.SmallMoney, SqlTypeCategory.UniqueIdentifier,
        SqlTypeCategory.Binary, SqlTypeCategory.VarBinary,
    ];

    public static bool NullStyleGated(SqlType source, SqlType target) =>
        NullStyleGatedByPair(source, target) || NullStyleGatedToLongOrBinaryTarget(source, target);

    private static bool NullStyleGatedToLongOrBinaryTarget(SqlType source, SqlType target) => target.Category switch
    {
        SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar when target.IsMax => (StringSources.Contains(source.Category)
                && (source.IsMax || source.IsUnicodeString == target.IsUnicodeString))
            || source.Category is SqlTypeCategory.Text or SqlTypeCategory.NText
            || BinaryTargets.Contains(source.Category),
        SqlTypeCategory.Text => source.Category is SqlTypeCategory.Text or SqlTypeCategory.NText
            || (source.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar && source.IsMax)
            || (source.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar
                && (source.Collation is null || target.Collation is null || source.Collation.EqualsForType(target.Collation, isUnicode: false))),
        SqlTypeCategory.NText => source.Category is SqlTypeCategory.Text or SqlTypeCategory.NText
            or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar
            || (source.Category == SqlTypeCategory.VarChar && source.IsMax),
        SqlTypeCategory.Image => source.Category is SqlTypeCategory.Image or SqlTypeCategory.Binary
            or SqlTypeCategory.VarBinary or SqlTypeCategory.Timestamp or SqlTypeCategory.Char or SqlTypeCategory.VarChar,
        SqlTypeCategory.VarBinary when target.IsMax => StringSources.Contains(source.Category)
            || source.Category is SqlTypeCategory.Image
            || source.Category is SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset,
        SqlTypeCategory.Binary or SqlTypeCategory.VarBinary => source.Category is SqlTypeCategory.Date
            or SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset,
        _ => false,
    };

    private static bool NullStyleGatedByPair(SqlType source, SqlType target) => source.Category switch
    {
        SqlTypeCategory.DateTime => NumericTargets.Contains(target.Category) || BinaryTargets.Contains(target.Category)
            || target.Category is SqlTypeCategory.Date or SqlTypeCategory.DateTime,
        SqlTypeCategory.SmallDateTime => NumericTargets.Contains(target.Category) || BinaryTargets.Contains(target.Category)
            || target.Category is SqlTypeCategory.Date or SqlTypeCategory.SmallDateTime,
        SqlTypeCategory.Date => target.Category is SqlTypeCategory.Date or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime,
        SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset => IdenticalType(source, target),
        SqlTypeCategory.UniqueIdentifier => BinaryTargets.Contains(target.Category) || target.Category == SqlTypeCategory.UniqueIdentifier,
        SqlTypeCategory.Binary or SqlTypeCategory.VarBinary => !(source.IsMax && !target.IsMax) && BinarySourceTargets.Contains(target.Category),
        SqlTypeCategory.Timestamp => NumericTargets.Contains(target.Category) || BinaryTargets.Contains(target.Category),
        SqlTypeCategory.SqlVariant => target.Category is SqlTypeCategory.UniqueIdentifier
            or SqlTypeCategory.Date or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime
            or SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.Real or SqlTypeCategory.Float
            or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney or SqlTypeCategory.Decimal
            or SqlTypeCategory.Bit
            or SqlTypeCategory.Binary or SqlTypeCategory.VarBinary,
        SqlTypeCategory.Json => target.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar
            or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar or SqlTypeCategory.Json,
        SqlTypeCategory.Vector => IdenticalType(source, target),
        var category when StringSources.Contains(category) =>
            (!source.IsMax && (NumericTargets.Contains(target.Category) || target.Category == SqlTypeCategory.UniqueIdentifier))
            || IdenticalType(source, target)
            || (source.IsMax && target.IsMax && target.Category == SqlTypeCategory.VarBinary)
            || (source.IsMax && source.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar && target.Category == SqlTypeCategory.Json)
            || (source.IsMax && source.Category is SqlTypeCategory.VarChar or SqlTypeCategory.NVarChar && target.Category == SqlTypeCategory.Vector
                && source.Collation?.IsUtf8 != true)
            || (target.Category == SqlTypeCategory.Json && source.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar
                && source.Collation?.IsUtf8 == true),
        var category when NumericTargets.Contains(category) => NumericTargets.Contains(target.Category) || BinaryTargets.Contains(target.Category),
        _ => false,
    };

    public static bool IsIntegerTarget(SqlType target) => IntegerTargets.Contains(target.Category);

    public static bool ExactNumericTargetDiffers(SqlType target) => target.Category switch
    {
        SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => true,
        SqlTypeCategory.Decimal => (target.Scale ?? 0) >= MinimumTieProneScale,
        _ => false,
    };

    public static bool TimeCarries(SqlType source, SqlType target)
    {
        var sourceScale = source.Scale ?? DefaultTemporalScale;
        return target.Category switch
        {
            SqlTypeCategory.SmallDateTime => true,
            SqlTypeCategory.DateTime => sourceScale >= MillisecondScale,
            SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset => sourceScale > (target.Scale ?? DefaultTemporalScale),
            _ => false,
        };
    }

    public static bool FloatDigitsDiffer(SqlType source, SqlType target) =>
        source.Category is SqlTypeCategory.Float or SqlTypeCategory.Real
        && ((target.Category == SqlTypeCategory.Decimal
            && (target.Precision ?? MinimumTiePronePrecision) >= MinimumTiePronePrecision)
            || target.Category is SqlTypeCategory.Money or SqlTypeCategory.SmallMoney);

    public static bool IdenticalType(SqlType first, SqlType second) =>
        first.Category == second.Category
        && first.Length == second.Length
        && first.IsMax == second.IsMax
        && first.Precision == second.Precision
        && (first.Scale ?? DefaultScaleOf(first)) == (second.Scale ?? DefaultScaleOf(second));

    private static int DefaultScaleOf(SqlType type) =>
        type.Category is SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset ? DefaultTemporalScale : 0;

    public static bool SubsecondPartUnit(string unit, out bool millisecond)
    {
        millisecond = unit.Equals("millisecond", StringComparison.OrdinalIgnoreCase) || unit.Equals("ms", StringComparison.OrdinalIgnoreCase);
        return millisecond
            || unit.Equals("microsecond", StringComparison.OrdinalIgnoreCase) || unit.Equals("mcs", StringComparison.OrdinalIgnoreCase)
            || unit.Equals("nanosecond", StringComparison.OrdinalIgnoreCase) || unit.Equals("ns", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryParseDateTimeLiteral(string text, out DateTime value) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

    public static int? TickResidue(DateTime value)
    {
        if (value.Ticks % TicksPerMillisecond != 0)
        {
            return null;
        }

        return (value.Millisecond % 10) switch
        {
            0 => 0,
            3 => 1,
            7 => 2,
            _ => null,
        };
    }

    public static bool IsNoonRoundingWindow(DateTime value) =>
        value.TimeOfDay == new TimeSpan(0, 11, 59, 59, 997)
        || (value.Date < new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified) && value.TimeOfDay == new TimeSpan(12, 0, 0));

    public static bool TryFractionWithinTenMilliseconds(string text, int scale, out long fraction)
    {
        fraction = 0;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return false;
        }

        var unit = (long)Math.Pow(10, DefaultTemporalScale - Math.Min(scale, DefaultTemporalScale));
        var rounded = (long)Math.Round((double)(parsed.Ticks % TicksPerSecond) / unit, MidpointRounding.AwayFromZero) * unit;
        fraction = rounded % TicksPerTenMilliseconds;
        return true;
    }

    public static bool ComparisonDiffers(ComparisonKind comparison, long fraction)
    {
        var literal3 = 3 * fraction;
        return Differs(comparison, LegacyFirstTickFraction3, ExactFirstTickFraction3, literal3)
            || Differs(comparison, LegacySecondTickFraction3, ExactSecondTickFraction3, literal3);
    }

    private static bool Differs(ComparisonKind comparison, long legacy3, long exact3, long literal3) =>
        Holds(comparison, legacy3, literal3) != Holds(comparison, exact3, literal3);

    private static bool Holds(ComparisonKind comparison, long stored3, long literal3) => comparison switch
    {
        ComparisonKind.Equal => stored3 == literal3,
        ComparisonKind.NotEqual => stored3 != literal3,
        ComparisonKind.Less => stored3 < literal3,
        ComparisonKind.LessOrEqual => stored3 <= literal3,
        ComparisonKind.Greater => stored3 > literal3,
        ComparisonKind.GreaterOrEqual => stored3 >= literal3,
        _ => false,
    };

    public static bool StringToBitDiffers(string text) => ParsesAsBit(text, correctSemantics: true) && !ParsesAsBit(text, correctSemantics: false);

    private static bool ParsesAsBit(string text, bool correctSemantics)
    {
        var rest = text.TrimEnd(' ');
        if (correctSemantics)
        {
            rest = rest.TrimStart(' ');
        }

        if (rest.Equals("true", StringComparison.OrdinalIgnoreCase) || rest.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (correctSemantics && rest.Length > 0 && rest[0] is '+' or '-')
        {
            rest = rest[1..].TrimStart(' ');
        }

        return rest.All(char.IsAsciiDigit);
    }

    public static int BoundaryLevelOf(LevelSemanticsKind kind) => kind switch
    {
        LevelSemanticsKind.XmlExistNullPolarity
            or LevelSemanticsKind.DbcsSubstringEmptyVsNull
            or LevelSemanticsKind.OpenXmlAliasDecimalScale
            or LevelSemanticsKind.SoundexAlgorithmChange => 110,
        LevelSemanticsKind.DateToStringLanguage
            or LevelSemanticsKind.MergeActionCollation => 120,
        _ => BoundaryLevel,
    };

    public static bool IsDbcsCodePage(int? codePage) => codePage is 932 or 936 or 949 or 950;

    public static bool IsMonthNameDateStyle(long style) => style is 0 or 6 or 7 or 9 or 13 or 100 or 106 or 107 or 109 or 113;

    public static bool SoundexDiffers(string text, out string legacyCode, out string modernCode)
    {
        legacyCode = ComputeSoundex(text, modern: false);
        modernCode = ComputeSoundex(text, modern: true);
        return !string.Equals(legacyCode, modernCode, StringComparison.Ordinal);
    }

    private static string ComputeSoundex(string text, bool modern)
    {
        if (string.IsNullOrEmpty(text) || SoundexDigit(text[0]) is not { } firstDigit)
        {
            return "0000";
        }

        Span<char> output = ['0', '0', '0', '0'];
        output[0] = char.ToUpperInvariant(text[0]);
        var writeIndex = 1;
        var previousCode = modern ? firstDigit : output[0];

        for (var i = 1; i < text.Length && writeIndex < 4; i++)
        {
            var ch = text[i];
            if (SoundexDigit(ch) is not { } code)
            {
                break;
            }

            if (code == '0')
            {
                previousCode = KeepSoundexCodeAcrossZero(ch, modern, previousCode);
                continue;
            }

            if (code != previousCode)
            {
                output[writeIndex++] = code;
                previousCode = code;
            }
        }

        return new string(output);
    }

    private static char KeepSoundexCodeAcrossZero(char ch, bool modern, char previousCode) =>
        modern && (ch == 'H' || ch == 'W') ? previousCode : '0';

    private static char? SoundexDigit(char ch) => char.ToUpperInvariant(ch) switch
    {
        'A' or 'E' or 'H' or 'I' or 'O' or 'U' or 'W' or 'Y' => '0',
        'B' or 'F' or 'P' or 'V' => '1',
        'C' or 'G' or 'J' or 'K' or 'Q' or 'S' or 'X' or 'Z' => '2',
        'D' or 'T' => '3',
        'L' => '4',
        'M' or 'N' => '5',
        'R' => '6',
        _ => null,
    };

    public static bool SmallmoneyProductFlips(long firstRaw, long secondRaw)
    {
        var product = firstRaw * secondRaw;
        return product is >= 5_000 and <= 9_999;
    }
}

internal enum ComparisonKind
{
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
}
