using System.Globalization;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Engine.Migration;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

public static partial class WriteLossClassifier
{
    static WriteLossClassifier()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static bool IsBinaryOrFixedSizeTruncation(SqlType target, SqlType source, Literal? literal, ScalarExpression? sourceExpression) =>
        IsRowVersionCutToSmallNumber(target, source)
        || IsLongTextCutToGuid(target, literal)
        || (target.Category == SqlTypeCategory.Bit && source.IsBinaryFamily && (source.IsMax || source.Length > 1)
            && !(literal is BinaryLiteral binary && IsBinaryLiteralThatFits(binary, target, 1)))
        || IsBinaryTruncationOfFixedSizeValue(target, source, literal, IsNegated(sourceExpression))
        || IsFixedSizeTruncationOfBinaryValue(target, source, literal)
        || IsStringToBinaryTruncation(target, source, literal)
        || IsIntegerTooLongForString(target, source, literal, IsNegated(sourceExpression));

    public static Predicates.WriteLossKind? Classify(
        SqlType? target, SqlType? source, ScalarExpression? sourceExpression, bool isVariableTarget,
        Func<ScalarExpression, SqlType?>? operandType = null, Collation? defaultCollation = null, int? compatibilityLevel = null) =>
        ClassifyAll(target, source, sourceExpression, isVariableTarget, operandType, defaultCollation, compatibilityLevel) is [var first, ..]
            ? first
            : null;

    public static IReadOnlyList<Predicates.WriteLossKind> ClassifyAll(
        SqlType? target, SqlType? source, ScalarExpression? sourceExpression, bool isVariableTarget,
        Func<ScalarExpression, SqlType?>? operandType = null, Collation? defaultCollation = null, int? compatibilityLevel = null)
    {
        if (target is null || source is null)
        {
            return [];
        }

        var literal = Unwrap(sourceExpression) as Literal;

        var collated = ApplyDefaultCollation(target, defaultCollation);
        var effectiveSource = ApplyDefaultCollation(source, defaultCollation);
        var effectiveOperandType = WrapOperandTypeWithDefaultCollation(operandType, defaultCollation);

        if (IsUnicodeReplacementRisk(collated, effectiveSource, literal)
            && !IsProvablyRepresentable(collated, sourceExpression, effectiveOperandType)
            && !WriteLossDomainBridge.IsProvablySafeFromUnicodeLoss(sourceExpression, collated))
        {
            return IsLengthTruncation(collated, effectiveSource, literal, sourceExpression, isVariableTarget, effectiveOperandType)
                ? [Predicates.WriteLossKind.UnicodeToNonUnicodeReplacement, Predicates.WriteLossKind.LengthTruncation]
                : [Predicates.WriteLossKind.UnicodeToNonUnicodeReplacement];
        }

        if (IsBlankTextConvertedToDefault(collated, literal))
        {
            return [Predicates.WriteLossKind.BlankTextConvertedToDefault];
        }

        if (IsMoneyTextCommaIgnored(collated, literal))
        {
            return [Predicates.WriteLossKind.MoneyTextCommaIgnored];
        }

        if (NumericNarrowingKind(collated, effectiveSource, literal) is { } numericKind)
        {
            return [numericKind];
        }

        if (IsExactToApproximatePrecisionRisk(collated, effectiveSource, literal))
        {
            return [Predicates.WriteLossKind.ExactToApproximatePrecisionLoss];
        }

        if (IsNumericStringLiteralRounded(collated, literal))
        {
            return [Predicates.WriteLossKind.NumericScaleNarrowing];
        }

        if (IsLiteralOffsetDropped(collated, literal))
        {
            return [Predicates.WriteLossKind.TemporalOffsetDropped];
        }

        if (TemporalKind(collated, effectiveSource, sourceExpression, literal, effectiveOperandType, compatibilityLevel) is { } temporalKind)
        {
            return [temporalKind];
        }

        if (IsLengthTruncation(collated, effectiveSource, literal, sourceExpression, isVariableTarget, effectiveOperandType))
        {
            return [Predicates.WriteLossKind.LengthTruncation];
        }

        if (IsNumberToBitRisk(collated, effectiveSource, sourceExpression, effectiveOperandType))
        {
            return [Predicates.WriteLossKind.NumericToBit];
        }

        return IsTextConversionRisk(collated, effectiveSource, sourceExpression, literal, effectiveOperandType)
            ? [Predicates.WriteLossKind.TextConversionPrecisionLoss]
            : [];
    }

    private static bool IsLengthTruncation(
        SqlType collated, SqlType effectiveSource, Literal? literal, ScalarExpression? sourceExpression, bool isVariableTarget,
        Func<ScalarExpression, SqlType?>? effectiveOperandType) =>
        IsBinaryOrFixedSizeTruncation(collated, effectiveSource, literal, sourceExpression)
        || (ExceedsDeclaredLength(collated, effectiveSource, isVariableTarget)
            && !WriteLossDomainBridge.IsProvablyWithinStringLength(sourceExpression, collated))
        || isVariableTarget && ExceedsDeclaredBytes(collated, effectiveSource, sourceExpression, effectiveOperandType);

    private static SqlType ApplyDefaultCollation(SqlType type, Collation? defaultCollation) =>
        type.IsStringFamily && type.Collation is null && defaultCollation is not null
            ? type with { Collation = defaultCollation }
            : type;

    private static Func<ScalarExpression, SqlType?>? WrapOperandTypeWithDefaultCollation(
        Func<ScalarExpression, SqlType?>? operandType,
        Collation? defaultCollation) =>
        operandType is not null && defaultCollation is not null
            ? expr => operandType(expr) is { } resolved ? ApplyDefaultCollation(resolved, defaultCollation) : null
            : operandType;

    [System.Text.RegularExpressions.GeneratedRegex(
        @"\d{1,2}:\d{2}(?::\d{2}(?:\.\d+)?)?\s*[+-](?!00:00)(?:0\d|1[0-4]):[0-5]\d\s*$", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex NonZeroOffsetRegex();

    private static bool IsLiteralOffsetDropped(SqlType target, Literal? literal) =>
        target.Category is SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.DateTime2
        && literal is StringLiteral { Value: { } text }
        && NonZeroOffsetRegex().IsMatch(text);

    private static bool IsRowVersionCutToSmallNumber(SqlType target, SqlType source) =>
        source.Category == SqlTypeCategory.Timestamp
        && target.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.SmallMoney or SqlTypeCategory.Bit;

    private static bool IsBlankTextConvertedToDefault(SqlType target, Literal? literal) =>
        target.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.Bit or SqlTypeCategory.Real or SqlTypeCategory.Float or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
            or SqlTypeCategory.Date or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime2
            or SqlTypeCategory.Time or SqlTypeCategory.DateTimeOffset
        && literal is StringLiteral { Value: var text }
        && (text.All(character => character == ' ')
            || target.Category is SqlTypeCategory.Money or SqlTypeCategory.SmallMoney && MoneyDigitlessRegex().IsMatch(text));

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^ *(?:[+-] *(?:[\p{Sc}\\] *)?|[\p{Sc}\\] *(?:[+-] *)?)?[.,]*\s*$", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex MoneyDigitlessRegex();

    private static bool IsMoneyTextCommaIgnored(SqlType target, Literal? literal) =>
        target.Category is SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
        && literal is StringLiteral { Value: var text }
        && text.Contains(',', StringComparison.Ordinal)
        && MoneyTextShapeRegex().IsMatch(text)
        && !MoneyThousandsGroupingRegex().IsMatch(text);

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^ *(?:[+-] *(?:[\p{Sc}\\] *)?|[\p{Sc}\\] *(?:[+-] *)?)?(?=[\d.,]*\d)[\d,]*\.?[\d,]*\s*$", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex MoneyTextShapeRegex();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^ *(?:[+-] *(?:[\p{Sc}\\] *)?|[\p{Sc}\\] *(?:[+-] *)?)?\d{1,3}(?:,\d{3})+(?:\.\d*)?\s*$", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex MoneyThousandsGroupingRegex();

    private const int GuidTextLength = 36;

    private const int BracedGuidTextLength = GuidTextLength + 2;

    private static bool IsLongTextCutToGuid(SqlType target, Literal? literal) =>
        target.Category == SqlTypeCategory.UniqueIdentifier
        && literal is StringLiteral { Value: var text }
        && GuidTextConsumedLength(text) is { } consumed
        && consumed < text.Length
        && !string.IsNullOrWhiteSpace(text[consumed..]);

    private static int? GuidTextConsumedLength(string text)
    {
        if (text.Length > 0 && text[0] == '{')
        {
            return text.Length >= BracedGuidTextLength
                && text[BracedGuidTextLength - 1] == '}'
                && Guid.TryParseExact(text.AsSpan(1, GuidTextLength), "D", out _)
                ? BracedGuidTextLength
                : null;
        }

        return text.Length >= GuidTextLength && Guid.TryParseExact(text.AsSpan(0, GuidTextLength), "D", out _)
            ? GuidTextLength
            : null;
    }

    private static bool IsBinaryTruncationOfFixedSizeValue(SqlType target, SqlType source, Literal? literal, bool isNegated = false) =>
        target is { IsBinaryFamily: true, IsMax: false, Length: { } targetLength }
        && FixedBinarySize(source) is { } sourceSize
        && sourceSize > targetLength
        && !IsIntegerLiteralThatFits(literal, targetLength, isNegated);

    private static bool IsFixedSizeTruncationOfBinaryValue(SqlType target, SqlType source, Literal? literal) =>
        source.IsBinaryFamily
        && FixedBinarySize(target) is { } targetSize
        && (source.IsMax || source.Length > targetSize)
        && !(literal is BinaryLiteral binary && IsBinaryLiteralThatFits(binary, target, targetSize));

    private static bool IsStringToBinaryTruncation(SqlType target, SqlType source, Literal? literal)
    {
        if (target is not { IsBinaryFamily: true, IsMax: false, Length: { } targetLength } || !source.IsStringFamily)
        {
            return false;
        }

        var bytesPerUnit = source.IsUnicodeString ? 2 : 1;
        if (literal is StringLiteral stringLiteral)
        {
            return stringLiteral.Value.Length * bytesPerUnit > targetLength;
        }

        return source.IsMax || source.IsLegacyLob || (source.Length is { } sourceLength && sourceLength * bytesPerUnit > targetLength);
    }

    private static bool IsBinaryLiteralThatFits(BinaryLiteral literal, SqlType target, int targetSize)
    {
        var digits = literal.Value.AsSpan(HexPrefixLength);
        var excess = ((digits.Length + 1) / HexDigitsPerByte) - targetSize;
        return excess <= 0
            || target.Category != SqlTypeCategory.UniqueIdentifier
            && digits[..(digits.Length - (targetSize * HexDigitsPerByte))].IndexOfAnyExcept('0') < 0;
    }

    internal static bool IntegerOverflowsToAsterisk(SqlType target, SqlType source) =>
        IsIntegerTooLongForString(target, source, literal: null, negated: false);

    internal static bool DefaultTextFormDropsDigits(SqlType source) =>
        source.Category is SqlTypeCategory.Real or SqlTypeCategory.Float
            or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney or SqlTypeCategory.DateTime;

    private static bool IsIntegerTooLongForString(SqlType target, SqlType source, Literal? literal, bool negated) =>
        target is { Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar, IsMax: false, Length: { } targetLength }
        && source.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int
        && IntegerTextLength(source) > targetLength
        && !(literal is IntegerLiteral && literal.Value.Length + (negated ? 1 : 0) <= targetLength);

    private static bool IsNegated(ScalarExpression? expression) => expression switch
    {
        ParenthesisExpression paren => IsNegated(paren.Expression),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } => true,
        _ => false,
    };

    private static int? IntegerTextLength(SqlType source) => source.Category switch
    {
        SqlTypeCategory.TinyInt => TinyIntTextLength,
        SqlTypeCategory.SmallInt => SmallIntTextLength,
        SqlTypeCategory.Int => IntTextLength,
        SqlTypeCategory.BigInt => BigIntTextLength,
        _ => null,
    };

    private const int TinyIntTextLength = 3;

    private const int SmallIntTextLength = 6;

    private const int IntTextLength = 11;

    private const int BigIntTextLength = 20;

    private const int HexPrefixLength = 2;

    private const int HexDigitsPerByte = 2;

    private const int MoneyScale = 4;

    private static bool IsNumericStringLiteralRounded(SqlType target, Literal? literal)
    {
        int? scale = target.Category switch
        {
            SqlTypeCategory.Decimal => target.Scale ?? 0,
            SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => MoneyScale,
            _ => null,
        };

        return scale is { } kept
            && literal is StringLiteral text
            && NumericTextRegex().Match(text.Value) is { Success: true } match
            && match.Groups[1].Value.AsSpan(Math.Min(kept, match.Groups[1].Length)).IndexOfAnyExcept('0') >= 0;
    }

    private static int? FixedBinarySize(SqlType source) => source.Category switch
    {
        SqlTypeCategory.TinyInt => 1,
        SqlTypeCategory.SmallInt => 2,
        SqlTypeCategory.Date => 3,
        SqlTypeCategory.Int or SqlTypeCategory.SmallMoney or SqlTypeCategory.SmallDateTime or SqlTypeCategory.Real => 4,
        SqlTypeCategory.BigInt or SqlTypeCategory.Money or SqlTypeCategory.DateTime or SqlTypeCategory.Timestamp or SqlTypeCategory.Float => 8,
        SqlTypeCategory.Time => VariableScaleBinarySize(source.Scale ?? 7, baseBytes: 3),
        SqlTypeCategory.DateTime2 => VariableScaleBinarySize(source.Scale ?? 7, baseBytes: 6),
        SqlTypeCategory.DateTimeOffset => VariableScaleBinarySize(source.Scale ?? 7, baseBytes: 8),
        SqlTypeCategory.UniqueIdentifier => 16,
        SqlTypeCategory.Decimal => DecimalBinarySize(source.Precision ?? 18),
        _ => null,
    };

    private static int VariableScaleBinarySize(int scale, int baseBytes) => scale switch
    {
        <= 2 => baseBytes,
        <= 4 => baseBytes + 1,
        _ => baseBytes + 2,
    };

    private static int DecimalBinarySize(int precision) => precision switch
    {
        <= 9 => 8,
        <= 19 => 12,
        <= 28 => 16,
        _ => 20,
    };

    private static bool IsIntegerLiteralThatFits(Literal? literal, int targetLength, bool isNegated) =>
        !isNegated
        && literal is IntegerLiteral
        && long.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        && (targetLength >= sizeof(long) || value < 1L << (targetLength * 8));

    private static bool IsNumberToBitRisk(
        SqlType target, SqlType source, ScalarExpression? expression, Func<ScalarExpression, SqlType?>? operandType)
    {
        if (target.Category != SqlTypeCategory.Bit)
        {
            return false;
        }

        if (source.IsNumericFamily)
        {
            return !IsAlreadyAFlag(expression, operandType);
        }

        if (source.IsStringFamily && Unwrap(expression) is StringLiteral stringLiteral)
        {
            var trimmed = stringLiteral.Value.AsSpan().Trim();
            if (trimmed is "+" or "-")
            {
                return true;
            }

            return long.TryParse(trimmed, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var value)
                && value is not (0 or 1);
        }

        return false;
    }

    private static bool IsAlreadyAFlag(ScalarExpression? expression, Func<ScalarExpression, SqlType?>? operandType) => expression switch
    {
        ParenthesisExpression paren => IsAlreadyAFlag(paren.Expression, operandType),
        NullLiteral => true,
        BinaryExpression { BinaryExpressionType: BinaryExpressionType.BitwiseAnd } => true,
        IntegerLiteral literal => literal.Value is "0" or "1",
        FunctionCall { CallTarget: null } predicate when ZeroOrOneFunctions.Contains(predicate.FunctionName.Value) => true,
        SearchedCaseExpression searched => searched.WhenClauses.All(when => IsAlreadyAFlag(when.ThenExpression, operandType))
            && (searched.ElseExpression is null || IsAlreadyAFlag(searched.ElseExpression, operandType)),
        SimpleCaseExpression simple => simple.WhenClauses.All(when => IsAlreadyAFlag(when.ThenExpression, operandType))
            && (simple.ElseExpression is null || IsAlreadyAFlag(simple.ElseExpression, operandType)),
        IIfCall call => IsAlreadyAFlag(call.ThenExpression, operandType) && IsAlreadyAFlag(call.ElseExpression, operandType),
        CoalesceExpression coalesce => coalesce.Expressions.All(item => IsAlreadyAFlag(item, operandType)),
        FunctionCall { CallTarget: null, Parameters.Count: 2 } call
            when call.FunctionName.Value.Equals("ISNULL", StringComparison.OrdinalIgnoreCase) =>
            call.Parameters.All(parameter => IsAlreadyAFlag(parameter, operandType)),
        null => false,
        _ => operandType?.Invoke(expression) is { Category: SqlTypeCategory.Bit },
    };

    private static readonly HashSet<string> ZeroOrOneFunctions = new(StringComparer.OrdinalIgnoreCase) { "ISNUMERIC", "ISDATE", "ISJSON" };

    private const int MoneyTextDecimals = 2;

    private const int ApproximateTextDigits = 6;

    private static bool IsTextConversionRisk(
        SqlType target, SqlType source, ScalarExpression? expression, Literal? literal, Func<ScalarExpression, SqlType?>? operandType)
    {
        if (!target.IsStringFamily)
        {
            return false;
        }

        return source.Category switch
        {
            SqlTypeCategory.Real or SqlTypeCategory.Float =>
                literal is not (IntegerLiteral or NumericLiteral or RealLiteral) || SignificantDigits(literal) > ApproximateTextDigits,
            SqlTypeCategory.Money or SqlTypeCategory.SmallMoney =>
                !IsWithinScaleLiteral(literal, MoneyTextDecimals) && !IsConvertedFromInteger(expression, operandType),
            SqlTypeCategory.DateTime => !IsProvablyMidnight(expression, operandType),
            _ => false,
        };
    }

    private static bool IsConvertedFromInteger(ScalarExpression? expression, Func<ScalarExpression, SqlType?>? operandType) =>
        Unwrap(expression) switch
        {
            CastCall cast => IsIntegerOperand(cast.Parameter, operandType),
            ConvertCall convert => IsIntegerOperand(convert.Parameter, operandType),
            _ => false,
        };

    private static Predicates.WriteLossKind? TemporalKind(
        SqlType target, SqlType source, ScalarExpression? sourceExpression, Literal? literal, Func<ScalarExpression, SqlType?>? operandType,
        int? compatibilityLevel)
    {
        if (IsTemporalPrecisionLossRisk(target, source, literal) && !IsProvablyMidnight(sourceExpression, operandType))
        {
            return Predicates.WriteLossKind.TemporalPrecisionLoss;
        }

        if (IsTemporalOffsetDroppedRisk(target, source))
        {
            return Predicates.WriteLossKind.TemporalOffsetDropped;
        }

        if (IsTemporalScaleNarrowingRisk(target, source, compatibilityLevel) || LiteralLosesFractionalDigits(target, source, literal))
        {
            return Predicates.WriteLossKind.TemporalScaleNarrowing;
        }

        if (IsSmallDateTimeRoundingRisk(target, source, literal) && !IsProvablyMidnight(sourceExpression, operandType))
        {
            return Predicates.WriteLossKind.SmallDateTimeRounding;
        }

        return IsDateDroppedRisk(target, source) || IsLiteralDateDropped(target, literal)
            ? Predicates.WriteLossKind.TemporalPrecisionLoss
            : null;
    }

    private static readonly string[] IsoDateFormats = ["yyyy-MM-dd", "yyyyMMdd"];

    private static bool IsLiteralDateDropped(SqlType target, Literal? literal) =>
        target.Category == SqlTypeCategory.Time
        && literal is StringLiteral { Value: var text }
        && LeadingIsoDateRegex().Match(text) is { Success: true } match
        && DateTime.TryParseExact(match.Groups[1].Value, IsoDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^\s*(\d{4}-\d{2}-\d{2}|\d{8})(?=$|[T\s])", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex LeadingIsoDateRegex();

    public static bool RaisesUnderNumericRoundAbort(Predicates.WriteLossKind kind, SqlType target, SqlType source) =>
        kind == Predicates.WriteLossKind.NumericScaleNarrowing
        && target.Category == SqlTypeCategory.Decimal
        && (source.Category is SqlTypeCategory.Decimal or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
            or SqlTypeCategory.Binary or SqlTypeCategory.VarBinary
            || source.IsStringFamily);

    private static bool IsUnicodeReplacementRisk(SqlType target, SqlType source, Literal? literal)
    {
        if (!target.IsNonUnicodeString || target.Collation is { IsUtf8: true })
        {
            return false;
        }

        var sourceCanExceedTargetCodePage = source.IsUnicodeString
            || source.Collation is { IsUtf8: true }
            || (source.IsNonUnicodeString && HasDifferentCodePage(source, target))
            || source.Category is SqlTypeCategory.Json or SqlTypeCategory.Xml;
        return sourceCanExceedTargetCodePage && !IsRepresentableInTargetCodePage(target, literal);
    }

    private static bool HasDifferentCodePage(SqlType source, SqlType target) =>
        CollationCodePageCatalog.TryGetCodePage(source.Collation?.Name) is { } sourcePage
        && CollationCodePageCatalog.TryGetCodePage(target.Collation?.Name) is { } targetPage
        && sourcePage != targetPage;

    private static Predicates.WriteLossKind? NumericNarrowingKind(SqlType target, SqlType source, Literal? literal)
    {
        if (NumericFamilyNarrowing.Classify(target, source) is not { } result)
        {
            return null;
        }

        if (result.TargetIsExact && IsWithinScaleLiteral(literal, result.TargetScale))
        {
            return null;
        }

        return result.Kind == NumericFamilyNarrowing.Kind.ApproximateToExactTruncation
            ? Predicates.WriteLossKind.ApproximateToExactTruncation
            : Predicates.WriteLossKind.NumericScaleNarrowing;
    }

    private static bool IsExactToApproximatePrecisionRisk(SqlType target, SqlType source, Literal? literal) =>
        target.ApproximateDigitsKept() is { } kept
        && (source.ExactNumericDigits(SqlType.DefaultDecimalPrecision) ?? 0) > kept
        && (literal is null || SignificantDigits(literal) > kept);

    private static int SignificantDigits(Literal literal)
    {
        var text = literal.Value;
        var expIdx = text.IndexOfAny(['e', 'E']);
        var mantissa = expIdx >= 0 ? text.AsSpan(0, expIdx) : text.AsSpan();
        var digits = new char[mantissa.Length];
        var count = 0;
        foreach (var ch in mantissa)
        {
            if (char.IsAsciiDigit(ch))
            {
                digits[count++] = ch;
            }
        }

        return digits.AsSpan(0, count).Trim('0').Length;
    }

    private static bool IsTemporalPrecisionLossRisk(SqlType target, SqlType source, Literal? literal) =>
        target.Category == SqlTypeCategory.Date && (IsWiderTemporal(source.Category) || source.IsStringFamily) && !IsDateOnlyLiteral(literal);

    public static bool IsTemporalOffsetDroppedRisk(SqlType target, SqlType source) =>
        source.Category == SqlTypeCategory.DateTimeOffset
        && target.Category is SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime
            or SqlTypeCategory.Date or SqlTypeCategory.Time;

    private static bool IsDateDroppedRisk(SqlType target, SqlType source) =>
        target.Category == SqlTypeCategory.Time
        && source.Category is SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime2;

    private static bool LiteralLosesFractionalDigits(SqlType target, SqlType source, Literal? literal) =>
        source.IsStringFamily
        && target.IsFractionalSecondsFamily
        && target.Scale is { } scale
        && literal is StringLiteral stringLiteral
        && FractionalDigitsRegex().Match(stringLiteral.Value) is { Success: true } match
        && match.Groups[1].Value.AsSpan(Math.Min(scale, match.Groups[1].Length)).IndexOfAnyExcept('0') >= 0;

    public const int ExactDateTimeConversionCompatibilityLevel = 130;

    private const int DateTimeMillisecondScale = 3;

    private const int FinestFractionalScale = 7;

    public static bool IsTemporalScaleNarrowingRisk(SqlType target, SqlType source, int? compatibilityLevel = null) =>
        target.IsFractionalSecondsFamily && source.IsFractionalSecondsFamily
        && (target.Scale ?? FinestFractionalScale) < (source.Scale ?? FinestFractionalScale)
        || IsDateTimeGridLoss(target, source, compatibilityLevel);

    private static int LosslessDateTimeScale(int? compatibilityLevel) =>
        OptimizerEnvironment.Compare(compatibilityLevel, ExactDateTimeConversionCompatibilityLevel) == Knowledge.No ? DateTimeMillisecondScale : FinestFractionalScale;

    private static bool IsDateTimeGridLoss(SqlType target, SqlType source, int? compatibilityLevel) =>
        target.Category == SqlTypeCategory.DateTime
            && source.Category is SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset
            && (source.Scale ?? FinestFractionalScale) >= 3
        || target.Category == SqlTypeCategory.DateTime
            && source.Category == SqlTypeCategory.Time
            && (source.Scale ?? FinestFractionalScale) >= 3
        || source.Category == SqlTypeCategory.DateTime
            && target.Category is SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset
            && (target.Scale ?? FinestFractionalScale) < LosslessDateTimeScale(compatibilityLevel);

    private static bool IsSmallDateTimeRoundingRisk(SqlType target, SqlType source, Literal? literal) =>
        target.Category == SqlTypeCategory.SmallDateTime
        && (source.Category is SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.Time
            || IsFractionalDayCount(source, literal)
            || source.IsStringFamily && literal is StringLiteral stringLiteral && SecondsComponentRegex().IsMatch(stringLiteral.Value));

    private static bool IsFractionalDayCount(SqlType source, Literal? literal) =>
        (source.Category is SqlTypeCategory.Real or SqlTypeCategory.Float or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
            || source is { Category: SqlTypeCategory.Decimal, Scale: > 0 })
        && !IsWithinScaleLiteral(literal, 0);

    private static bool ExceedsDeclaredLength(SqlType target, SqlType source, bool isVariableTarget) =>
        (isVariableTarget || TemporalTextLength(source) is not null) && IsLengthTruncationRisk(target, source);

    private static bool ExceedsDeclaredBytes(
        SqlType target, SqlType source, ScalarExpression? expression, Func<ScalarExpression, SqlType?>? operandType) =>
        IsMultiByteOverflowRisk(target, source, expression, operandType)
            && !WriteLossDomainBridge.IsProvablyWithinStringLength(expression, target, MultiByteTarget(target)!.Value.BytesPerUnit)
        || IsUtf8CharacterSliceRisk(target, expression, operandType)
            && !WriteLossDomainBridge.IsProvablyWithinStringLength(expression, target, LargestUtf8BytesPerCharacter);

    private const int LargestUtf8BytesPerCharacter = 4;

    private static bool IsUtf8CharacterSliceRisk(SqlType target, ScalarExpression? expression, Func<ScalarExpression, SqlType?>? operandType)
    {
        if (target is not { IsStringFamily: true, IsUnicodeString: false, IsMax: false, Length: { } targetLength })
        {
            return false;
        }

        var (sliced, count) = Unwrap(expression) switch
        {
            LeftFunctionCall { Parameters: [var value, var length] } when Unwrap(length) is IntegerLiteral countLiteral => (value, countLiteral),
            RightFunctionCall { Parameters: [var value, var length] } when Unwrap(length) is IntegerLiteral countLiteral => (value, countLiteral),
            FunctionCall { Parameters: [var value, _, var length] } call
                when call.FunctionName.Value.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase) && Unwrap(length) is IntegerLiteral countLiteral => (value, countLiteral),
            _ => (null, null),
        };

        return sliced is not null
            && int.TryParse(count!.Value, System.Globalization.CultureInfo.InvariantCulture, out var characters)
            && characters <= targetLength
            && operandType?.Invoke(sliced) is { IsStringFamily: true, IsUnicodeString: false, Collation.IsUtf8: true } argument
            && (argument.IsMax || argument.Length > targetLength)
            && (long)characters * LargestUtf8BytesPerCharacter > targetLength;
    }

    private const int LargestUtf8BytesPerUtf16Unit = 3;

    private const int LargestDoubleByteBytesPerUtf16Unit = 2;

    private static (int BytesPerUnit, Encoding Encoding, int? CodePage)? MultiByteTarget(SqlType target)
    {
        if (target.Collation is not { } collation)
        {
            return null;
        }

        if (collation.IsUtf8)
        {
            return (LargestUtf8BytesPerUtf16Unit, Encoding.UTF8, null);
        }

        return CollationCodePageCatalog.TryGetCodePage(collation.Name) is { } codePage && Predicates.LevelSemantics.IsDbcsCodePage(codePage)
            ? (LargestDoubleByteBytesPerUtf16Unit, Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback), codePage)
            : null;
    }

    private static bool CanGrowInMultiByteTarget(SqlType source, int? targetCodePage) =>
        source.IsUnicodeString
        || source.IsNonUnicodeString
            && source.Collation is not { IsUtf8: true }
            && (targetCodePage is null || CollationCodePageCatalog.TryGetCodePage(source.Collation?.Name) is { } sourcePage && sourcePage != targetCodePage);

    private static bool IsMultiByteOverflowRisk(
        SqlType target, SqlType source, ScalarExpression? expression, Func<ScalarExpression, SqlType?>? operandType)
    {
        if (target is not { IsStringFamily: true, IsUnicodeString: false, IsMax: false, Length: { } targetLength }
            || MultiByteTarget(target) is not { } multiByte
            || !CanGrowInMultiByteTarget(source, multiByte.CodePage)
            || !(source.IsMax || source.Length * multiByte.BytesPerUnit > targetLength))
        {
            return false;
        }

        return Unwrap(expression) switch
        {
            StringLiteral literal => LiteralByteCount(multiByte.Encoding, literal.Value) > targetLength,
            CastCall { Parameter: { } operand } => !IsAsciiOnlyTextRendering(operand, operandType),
            ConvertCall { Parameter: { } operand } => !IsAsciiOnlyTextRendering(operand, operandType),
            _ => true,
        };
    }

    private static int LiteralByteCount(Encoding encoding, string value)
    {
        try
        {
            return encoding.GetByteCount(value);
        }
        catch (EncoderFallbackException)
        {
            return 0;
        }
    }

    private static bool IsLengthTruncationRisk(SqlType target, SqlType source)
    {
        if (target.IsMax || target.IsLegacyLob || target.Length is not { } targetLength)
        {
            return false;
        }

        if (target.IsStringFamily && source.IsStringFamily || target.IsBinaryFamily && source.IsBinaryFamily)
        {
            return source.IsMax || source.IsLegacyLob || source.Length > targetLength;
        }

        if (!target.IsStringFamily)
        {
            return false;
        }

        if (source.IsBinaryFamily)
        {
            return source.IsMax || source.Length > (target.IsUnicodeString ? targetLength * 2 : targetLength);
        }

        return TemporalTextLength(source) > targetLength;
    }

    private static int? TemporalTextLength(SqlType source) => source.Category switch
    {
        SqlTypeCategory.Date => DateTextLength,
        SqlTypeCategory.Time => TimeTextLength + FractionTextLength(source),
        SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime => DateTimeTextLength,
        SqlTypeCategory.DateTime2 => DateTimeTextLength + FractionTextLength(source),
        SqlTypeCategory.DateTimeOffset => DateTimeTextLength + FractionTextLength(source) + OffsetTextLength,
        _ => null,
    };

    private static int FractionTextLength(SqlType source) =>
        (source.Scale ?? DefaultFractionalScale) is var scale && scale > 0 ? scale + 1 : 0;

    private const int DateTextLength = 10;

    private const int TimeTextLength = 8;

    private const int DateTimeTextLength = 19;

    private const int OffsetTextLength = 7;

    private const int DefaultFractionalScale = 7;

    private static ScalarExpression? Unwrap(ScalarExpression? expression) => expression switch
    {
        ParenthesisExpression paren => Unwrap(paren.Expression),
        UnaryExpression unary => Unwrap(unary.Expression),
        _ => expression,
    };

    private static bool IsWiderTemporal(SqlTypeCategory category) =>
        category is SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTimeOffset;

    private static bool IsProvablyRepresentable(SqlType target, ScalarExpression? expression, Func<ScalarExpression, SqlType?>? operandType)
    {
        switch (expression)
        {
            case null:
                return false;
            case ParenthesisExpression paren:
                return IsProvablyRepresentable(target, paren.Expression, operandType);
            case StringLiteral stringLiteral:
                return IsRepresentableInTargetCodePage(target, stringLiteral);
            case NullLiteral:
                return true;
            case FunctionCall { Parameters.Count: 2 } nullHandling
                when nullHandling.CallTarget is null && nullHandling.FunctionName.Value.Equals("ISNULL", StringComparison.OrdinalIgnoreCase):
                return nullHandling.Parameters.All(parameter => IsProvablyRepresentable(target, parameter, operandType));
            case CoalesceExpression coalesce:
                return coalesce.Expressions.All(item => IsProvablyRepresentable(target, item, operandType));
            case BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Concat } add:
                return IsProvablyRepresentable(target, add.FirstExpression, operandType)
                    && IsProvablyRepresentable(target, add.SecondExpression, operandType);
            case FunctionCall { Parameters.Count: >= 1 and <= 2 } call
                when call.FunctionName.Value.Equals("QUOTENAME", StringComparison.OrdinalIgnoreCase) && call.CallTarget is null:
                return IsProvablyRepresentable(target, call.Parameters[0], operandType)
                    && (call.Parameters.Count == 1 || call.Parameters[1] is StringLiteral { Value: { Length: 1 } quote } && quote[0] <= 127);
            case CastCall { Parameter: { } castOperand } cast when IsStringCast(cast.DataType):
                return IsAsciiOnlyTextRendering(castOperand, operandType);
            case ConvertCall { Parameter: { } convertOperand } convert when IsStringCast(convert.DataType):
                return IsAsciiOnlyTextRendering(convertOperand, operandType);
            case ColumnReferenceExpression or VariableReference when operandType?.Invoke(expression) is { IsNonUnicodeString: true } leaf:
                return SameCodePage(leaf, target);
            default:
                return false;
        }
    }

    private static bool IsStringCast(DataTypeReference dataType) =>
        dataType is SqlDataTypeReference sqlType && IsStringTarget(sqlType);

    private static bool IsAsciiOnlyTextRendering(ScalarExpression operand, Func<ScalarExpression, SqlType?>? operandType) =>
        Unwrap(operand) is { } inner
        && operandType?.Invoke(inner) is { } type
        && (type.IsNumericFamily || type.Category is SqlTypeCategory.Bit or SqlTypeCategory.UniqueIdentifier);

    private static bool SameCodePage(SqlType leaf, SqlType target)
    {
        var leafName = leaf.Collation?.Name;
        var targetName = target.Collation?.Name;
        if (string.Equals(leafName, targetName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return CollationCodePageCatalog.TryGetCodePage(leafName) is { } leafPage
            && CollationCodePageCatalog.TryGetCodePage(targetName) is { } targetPage
            && leafPage == targetPage;
    }

    private static bool IsRepresentableInTargetCodePage(SqlType target, Literal? literal)
    {
        if (literal is not StringLiteral stringLiteral)
        {
            return false;
        }

        if (stringLiteral.Value.All(c => c <= 127))
        {
            return true;
        }

        if (CollationCodePageCatalog.TryGetCodePage(target.Collation?.Name) is not { } codePage)
        {
            return true;
        }

        var encoding = Encoding.GetEncoding(codePage);
        var value = stringLiteral.Value;
        return encoding.GetString(encoding.GetBytes(value)) == value;
    }

    private static bool IsWithinScaleLiteral(Literal? literal, int targetScale)
    {
        if (literal is IntegerLiteral)
        {
            return true;
        }

        var text = literal switch
        {
            NumericLiteral n => n.Value,
            RealLiteral r => r.Value,
            _ => null,
        };

        if (text is null || text.Contains('e', StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var dot = text.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
        {
            return true;
        }

        var fractional = text[(dot + 1)..];
        return fractional.Length <= targetScale || fractional[targetScale..].All(c => c == '0');
    }

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^\s*[-+]?\s*[$]?[\d,]*\.(\d+)\s*$", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex NumericTextRegex();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"\d[Tt]\d", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex IsoTimeSeparatorRegex();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"[T ]00:00(:00)?(\.0+)?$", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex MidnightTimeOfDayRegex();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"\d{1,2}:\d{2}:\d{2}\.(\d+)", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex FractionalDigitsRegex();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?:^|[T ])\d{1,2}:\d{2}:(?:0[1-9]|[1-9]\d|00\.\d*[1-9])", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex SecondsComponentRegex();

    private static readonly HashSet<string> WholeDateDatePartNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "year", "yy", "yyyy", "quarter", "qq", "q", "month", "mm", "m", "dayofyear", "dy", "y",
        "day", "dd", "d", "week", "wk", "ww", "weekday", "dw", "w",
    };

    internal static bool IsProvablyMidnight(ScalarExpression? expression, Func<ScalarExpression, SqlType?>? operandType)
    {
        switch (expression)
        {
            case ParenthesisExpression paren:
                return IsProvablyMidnight(paren.Expression, operandType);
            case CastCall { DataType: SqlDataTypeReference cast } castCall when IsDateTimeTarget(cast):
                return IsMidnightConversionSource(castCall.Parameter, operandType);
            case ConvertCall { DataType: SqlDataTypeReference convert } convertCall when IsDateTimeTarget(convert):
                return IsMidnightConversionSource(convertCall.Parameter, operandType);
            case FunctionCall { Parameters.Count: 3, CallTarget: null } call
                when call.FunctionName.Value.Equals("DATEADD", StringComparison.OrdinalIgnoreCase)
                    && DatePartName(call.Parameters[0]) is { } datePart
                    && WholeDateDatePartNames.Contains(datePart):
                return IsMidnightDateBase(call.Parameters[2], operandType);
            default:
                return false;
        }
    }

    internal static string? DatePartName(ScalarExpression expression) =>
        expression.ScriptTokenStream is { } tokens && expression.FirstTokenIndex >= 0 && expression.FirstTokenIndex == expression.LastTokenIndex
            ? tokens[expression.FirstTokenIndex].Text
            : null;

    private static bool IsDateTimeTarget(SqlDataTypeReference dataType) =>
        dataType.SqlDataTypeOption is SqlDataTypeOption.DateTime or SqlDataTypeOption.DateTime2 or SqlDataTypeOption.SmallDateTime;

    private static bool IsMidnightDateBase(ScalarExpression expression, Func<ScalarExpression, SqlType?>? operandType)
    {
        return Unwrap(expression) is { } inner
            && (inner is IntegerLiteral
                || IsMidnightConversionSource(inner, operandType)
                || IsProvablyMidnight(inner, operandType));
    }

    private static bool IsMidnightConversionSource(ScalarExpression expression, Func<ScalarExpression, SqlType?>? operandType)
    {
        if (Unwrap(expression) is not { } inner)
        {
            return false;
        }

        switch (inner)
        {
            case StringLiteral:
                return IsDateOnlyLiteral(inner as Literal);
            case CastCall { DataType: SqlDataTypeReference cast } castCall when IsStringTarget(cast):
                return IsIntegerOperand(castCall.Parameter, operandType);
            case ConvertCall { DataType: SqlDataTypeReference convert } convertCall when IsStringTarget(convert):
                return IsIntegerOperand(convertCall.Parameter, operandType);
            default:
                return operandType?.Invoke(inner) is { Category: SqlTypeCategory.Date } || IsProvablyMidnight(inner, operandType);
        }
    }

    private static bool IsStringTarget(SqlDataTypeReference dataType) =>
        dataType.SqlDataTypeOption is SqlDataTypeOption.Char or SqlDataTypeOption.VarChar or SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar;

    private static bool IsIntegerOperand(ScalarExpression expression, Func<ScalarExpression, SqlType?>? operandType) =>
        Unwrap(expression) is { } inner
        && (inner is IntegerLiteral
            || operandType?.Invoke(inner) is { Category: SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt });

    private static bool IsDateOnlyLiteral(Literal? literal)
    {
        if (literal is not StringLiteral stringLiteral)
        {
            return false;
        }

        var value = stringLiteral.Value;
        if (!value.Contains(':', StringComparison.Ordinal) && !IsoTimeSeparatorRegex().IsMatch(value))
        {
            return true;
        }

        return MidnightTimeOfDayRegex().IsMatch(value);
    }
}
