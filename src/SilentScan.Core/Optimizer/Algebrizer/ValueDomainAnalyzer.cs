using System.Globalization;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public enum ValueLossVerdict
{
    Safe,
    PotentialTruncation,
    GuaranteedTruncation,
    ScaleOrPrecisionLoss,
    OffsetDropped,
    UnicodeReplacement,
}

public sealed record ValueDomainInfo(
    SqlType? Type,
    int? MaxCharLength,
    int? MinCharLength,
    bool AsciiOnlyProvenance,
    decimal? NumericMin,
    decimal? NumericMax,
    int? MaxDecimalScale,
    int? MaxTemporalScale,
    bool HasTimeZoneOffset,
    bool CanBeNull)
{
    public static ValueDomainInfo Unknown(SqlType? type, bool canBeNull = true) =>
        new(type, type?.Length, null, false, null, null, type?.Scale, type?.Scale, type?.Category == SqlTypeCategory.DateTimeOffset, canBeNull);
}

public static class ValueDomainAnalyzer
{
    public static ValueDomainInfo Analyze(
        ScalarOp expr,
        ColRefTable colRefs,
        ConstraintProperty? constraints = null)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(colRefs);

        switch (expr)
        {
            case ScaColRef col:
                return AnalyzeColRef(col.ColRef, colRefs, constraints);

            case ScaConst c:
                return AnalyzeConst(c);

            case ScaConvert cv:
            {
                var childDom = Analyze(cv.Child, colRefs, constraints);
                var targetLen = cv.TargetType.Length;
                var maxLen = childDom.MaxCharLength.HasValue && targetLen.HasValue
                    ? Math.Min(childDom.MaxCharLength.Value, targetLen.Value)
                    : targetLen ?? childDom.MaxCharLength;
                var asciiOnly = childDom.AsciiOnlyProvenance || IsNonUnicodeCategory(cv.TargetType.Category);
                return new ValueDomainInfo(
                    cv.TargetType,
                    maxLen,
                    childDom.MinCharLength,
                    asciiOnly,
                    childDom.NumericMin,
                    childDom.NumericMax,
                    cv.TargetType.Scale ?? childDom.MaxDecimalScale,
                    cv.TargetType.Scale ?? childDom.MaxTemporalScale,
                    cv.TargetType.Category == SqlTypeCategory.DateTimeOffset,
                    childDom.CanBeNull);
            }

            case ScaIntrinsic fn:
                return AnalyzeIntrinsic(fn, colRefs, constraints);

            case ScaCase cs:
                return AnalyzeCase(cs, colRefs, constraints);

            default:
                return ValueDomainInfo.Unknown(ScalarTypeBinder.InferType(expr, colRefs));
        }
    }

    public static ValueLossVerdict EvaluateAssignment(
        ValueDomainInfo source,
        SqlType targetType)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(targetType);

        if (source.Type?.Category == SqlTypeCategory.DateTimeOffset
            && targetType.Category is SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.SmallDateTime or SqlTypeCategory.Date or SqlTypeCategory.Time)
        {
            return ValueLossVerdict.OffsetDropped;
        }

        if (IsUnicodeCategory(source.Type?.Category) && IsNonUnicodeCategory(targetType.Category) && !source.AsciiOnlyProvenance)
        {
            return ValueLossVerdict.UnicodeReplacement;
        }

        if (IsCharacterCategory(targetType.Category) && !targetType.IsMax && targetType.Length is { } tgtLen)
        {
            if (source.MinCharLength is { } minLen && minLen > tgtLen)
            {
                return ValueLossVerdict.GuaranteedTruncation;
            }

            if (source.MaxCharLength is { } maxLen)
            {
                return maxLen <= tgtLen ? ValueLossVerdict.Safe : ValueLossVerdict.PotentialTruncation;
            }

            if (IsIntegerCategory(source.Type?.Category))
            {
                var maxIntChars = MaxStringLengthForInteger(source.Type!.Category);
                return maxIntChars <= tgtLen ? ValueLossVerdict.Safe : ValueLossVerdict.PotentialTruncation;
            }

            return ValueLossVerdict.PotentialTruncation;
        }

        if (targetType.Category == SqlTypeCategory.Decimal && source.MaxDecimalScale is { } srcScale && targetType.Scale is { } tgtScale && srcScale > tgtScale)
        {
            return ValueLossVerdict.ScaleOrPrecisionLoss;
        }

        if (IsTemporalWithScale(targetType.Category) && source.MaxTemporalScale is { } srcTScale && targetType.Scale is { } tgtTScale && srcTScale > tgtTScale)
        {
            return ValueLossVerdict.ScaleOrPrecisionLoss;
        }

        return ValueLossVerdict.Safe;
    }

    private static ValueDomainInfo AnalyzeColRef(ColRefId colRef, ColRefTable colRefs, ConstraintProperty? constraints)
    {
        var meta = colRefs.Get(colRef);
        var type = meta.Type;
        decimal? minNum = null;
        decimal? maxNum = null;
        var canBeNull = meta.IsNullable;

        if (constraints is not null)
        {
            var dom = constraints.GetDomain(colRef);
            canBeNull = canBeNull && dom.AllowsNull;
            if (!dom.IsContradiction && dom.Intervals.Count > 0)
            {
                if (dom.Intervals[0].Low.NumericValue is { } lo)
                {
                    minNum = lo;
                }

                if (dom.Intervals[^1].High.NumericValue is { } hi)
                {
                    maxNum = hi;
                }
            }
        }

        var maxLen = type?.IsMax == true ? int.MaxValue : type?.Length;
        var asciiOnly = IsNonUnicodeCategory(type?.Category);
        if (IsIntegerCategory(type?.Category))
        {
            maxLen = MaxStringLengthForInteger(type!.Category);
            asciiOnly = true;
        }

        return new ValueDomainInfo(
            type,
            maxLen,
            null,
            asciiOnly,
            minNum,
            maxNum,
            type?.Scale,
            type?.Scale,
            type?.Category == SqlTypeCategory.DateTimeOffset,
            canBeNull);
    }

    private static ValueDomainInfo AnalyzeConst(ScaConst c)
    {
        if (c.IsNull)
        {
            return new ValueDomainInfo(c.Type, 0, 0, true, null, null, 0, 0, false, true);
        }

        if (c.Value is string s)
        {
            var asciiOnly = s.All(ch => ch <= 0x7F);
            return new ValueDomainInfo(c.Type, s.Length, s.Length, asciiOnly, null, null, null, null, false, false);
        }

        if (c.Value is decimal d)
        {
            var str = d.ToString(CultureInfo.InvariantCulture);
            var scale = BitConverter.GetBytes(decimal.GetBits(d)[3])[2];
            return new ValueDomainInfo(c.Type, str.Length, str.Length, true, d, d, scale, null, false, false);
        }

        if (c.Value is long or int or short or byte)
        {
            var num = Convert.ToDecimal(c.Value, CultureInfo.InvariantCulture);
            var len = num.ToString(CultureInfo.InvariantCulture).Length;
            return new ValueDomainInfo(c.Type, len, len, true, num, num, 0, null, false, false);
        }

        return ValueDomainInfo.Unknown(c.Type, canBeNull: false);
    }

    private static ValueDomainInfo AnalyzeIntrinsic(ScaIntrinsic fn, ColRefTable colRefs, ConstraintProperty? constraints)
    {
        if ((fn.FunctionName.Equals("LEFT", StringComparison.OrdinalIgnoreCase)
                || fn.FunctionName.Equals("RIGHT", StringComparison.OrdinalIgnoreCase))
            && fn.Arguments.Count == 2
            && fn.Arguments[1] is ScaConst { Value: long or int } lenConst)
        {
            var src = Analyze(fn.Arguments[0], colRefs, constraints);
            var bound = Convert.ToInt32(lenConst.Value, CultureInfo.InvariantCulture);
            var maxLen = src.MaxCharLength.HasValue ? Math.Min(src.MaxCharLength.Value, Math.Max(0, bound)) : Math.Max(0, bound);
            return src with { MaxCharLength = maxLen };
        }

        if (fn.FunctionName.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase)
            && fn.Arguments.Count == 3
            && fn.Arguments[2] is ScaConst { Value: long or int } subLenConst)
        {
            var src = Analyze(fn.Arguments[0], colRefs, constraints);
            var bound = Convert.ToInt32(subLenConst.Value, CultureInfo.InvariantCulture);
            var maxLen = src.MaxCharLength.HasValue ? Math.Min(src.MaxCharLength.Value, Math.Max(0, bound)) : Math.Max(0, bound);
            return src with { MaxCharLength = maxLen };
        }

        if (fn.FunctionName.Equals("ISNULL", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count == 2)
        {
            var a = Analyze(fn.Arguments[0], colRefs, constraints);
            var b = Analyze(fn.Arguments[1], colRefs, constraints);
            return MergeDomains(a, b) with { CanBeNull = b.CanBeNull };
        }

        var unknown = ValueDomainInfo.Unknown(ScalarTypeBinder.InferType(fn, colRefs));
        return fn.FunctionName.Equals("NCHAR", StringComparison.OrdinalIgnoreCase)
            && fn.Arguments is [ScaConst { Value: long or int } code]
            && Convert.ToInt64(code.Value, CultureInfo.InvariantCulture) > SupplementaryCharacters.LargestBasicPlaneCode
                ? unknown with { MaxCharLength = SupplementaryCharacters.SurrogatePairLength }
                : unknown;
    }

    private static ValueDomainInfo AnalyzeCase(ScaCase cs, ColRefTable colRefs, ConstraintProperty? constraints)
    {
        var acc = cs.Else is not null ? Analyze(cs.Else, colRefs, constraints) : ValueDomainInfo.Unknown(null);
        foreach (var branch in cs.Branches)
        {
            var bDom = Analyze(branch.Then, colRefs, constraints);
            acc = MergeDomains(acc, bDom);
        }

        return acc;
    }

    private static ValueDomainInfo MergeDomains(ValueDomainInfo a, ValueDomainInfo b) => new(
        a.Type ?? b.Type,
        a.MaxCharLength.HasValue && b.MaxCharLength.HasValue ? Math.Max(a.MaxCharLength.Value, b.MaxCharLength.Value) : null,
        a.MinCharLength.HasValue && b.MinCharLength.HasValue ? Math.Min(a.MinCharLength.Value, b.MinCharLength.Value) : null,
        a.AsciiOnlyProvenance && b.AsciiOnlyProvenance,
        a.NumericMin.HasValue && b.NumericMin.HasValue ? Math.Min(a.NumericMin.Value, b.NumericMin.Value) : null,
        a.NumericMax.HasValue && b.NumericMax.HasValue ? Math.Max(a.NumericMax.Value, b.NumericMax.Value) : null,
        a.MaxDecimalScale.HasValue && b.MaxDecimalScale.HasValue ? Math.Max(a.MaxDecimalScale.Value, b.MaxDecimalScale.Value) : a.MaxDecimalScale ?? b.MaxDecimalScale,
        a.MaxTemporalScale.HasValue && b.MaxTemporalScale.HasValue ? Math.Max(a.MaxTemporalScale.Value, b.MaxTemporalScale.Value) : a.MaxTemporalScale ?? b.MaxTemporalScale,
        a.HasTimeZoneOffset || b.HasTimeZoneOffset,
        a.CanBeNull || b.CanBeNull);

    private static int MaxStringLengthForInteger(SqlTypeCategory category) => category switch
    {
        SqlTypeCategory.Bit => 1,
        SqlTypeCategory.TinyInt => 3,
        SqlTypeCategory.SmallInt => 6,
        SqlTypeCategory.Int => 11,
        SqlTypeCategory.BigInt => 20,
        _ => 30,
    };

    private static bool IsIntegerCategory(SqlTypeCategory? category) => category is
        SqlTypeCategory.Bit or SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt;

    private static bool IsUnicodeCategory(SqlTypeCategory? category) => category is
        SqlTypeCategory.NChar or SqlTypeCategory.NVarChar or SqlTypeCategory.NText;

    private static bool IsNonUnicodeCategory(SqlTypeCategory? category) => category is
        SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.Text;

    private static bool IsCharacterCategory(SqlTypeCategory? category) =>
        IsUnicodeCategory(category) || IsNonUnicodeCategory(category);

    private static bool IsTemporalWithScale(SqlTypeCategory category) => category is
        SqlTypeCategory.DateTime2 or SqlTypeCategory.Time or SqlTypeCategory.DateTimeOffset;
}
