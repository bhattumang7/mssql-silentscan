using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;
using static SilentScan.Core.Predicates.Normalization.NumericLiteralFolding;

namespace SilentScan.Core.Predicates.Normalization;

internal readonly record struct NumericConstraint(CmpOp Op, decimal Value, ScalarExpression Literal);

internal static class ComparedValueRanges
{
    private const decimal DateTimeMargin = 0.000001m;

    private const decimal SmallDateTimeMargin = 0.001m;

    private const int MoneyScale = 4;

    private const int MaxRoundedScale = 28;

    private const int TextToApproximateSlack = 2;

    private readonly record struct Bounds(decimal? Lower, decimal? Upper)
    {
        public NumericValueRangeSet ToRangeSet()
        {
            var atLeast = Lower is { } lower ? NumericValueRangeSet.ForGreaterThanOrEqual(lower) : NumericValueRangeSet.ForIsNotNull();
            return Upper is { } upper ? atLeast.Intersect(NumericValueRangeSet.ForLessThanOrEqual(upper)) : atLeast;
        }
    }

    private enum ValueKind
    {
        Exact,
        Real,
        Float,
        Text,
        DateTime,
        SmallDateTime,
        Other,
    }

    private enum ComparisonDomain
    {
        Exact,
        Real,
        Float,
        Days,
        Unrelated,
        Unknown,
    }

    public static bool Covers(SqlType? type) => KindOf(type) != ValueKind.Other;

    public static bool CannotAllHold(IReadOnlyList<NumericConstraint> constraints, SqlType type) =>
        RangeIn(DomainOf(KindOf(type), KindOf(type)), constraints, type, type).IsEmpty;

    public static bool? CannotMatch(
        IReadOnlyList<NumericConstraint> first, SqlType? firstType, IReadOnlyList<NumericConstraint> second, SqlType? secondType)
    {
        var domain = DomainOf(KindOf(firstType), KindOf(secondType));
        return domain switch
        {
            ComparisonDomain.Unknown => null,
            ComparisonDomain.Unrelated => false,
            _ => RangeIn(domain, first, firstType!, secondType!).Intersect(RangeIn(domain, second, secondType!, firstType!)).IsEmpty,
        };
    }

    private static ValueKind KindOf(SqlType? type) => type?.Category switch
    {
        SqlTypeCategory.Bit or SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.SmallMoney or SqlTypeCategory.Money or SqlTypeCategory.Decimal => ValueKind.Exact,
        SqlTypeCategory.Real => ValueKind.Real,
        SqlTypeCategory.Float => ValueKind.Float,
        SqlTypeCategory.DateTime => ValueKind.DateTime,
        SqlTypeCategory.SmallDateTime => ValueKind.SmallDateTime,
        _ => type is { IsStringFamily: true, IsLegacyLob: false } ? ValueKind.Text : ValueKind.Other,
    };

    private static ComparisonDomain DomainOf(ValueKind first, ValueKind second)
    {
        if (first == ValueKind.Other || second == ValueKind.Other)
        {
            return ComparisonDomain.Unknown;
        }

        if (IsTemporal(first) || IsTemporal(second))
        {
            return first == ValueKind.Text || second == ValueKind.Text ? ComparisonDomain.Unrelated : ComparisonDomain.Days;
        }

        if (first == ValueKind.Float || second == ValueKind.Float)
        {
            return ComparisonDomain.Float;
        }

        return first == ValueKind.Real || second == ValueKind.Real ? ComparisonDomain.Real : ComparisonDomain.Exact;
    }

    private static bool IsTemporal(ValueKind kind) => kind is ValueKind.DateTime or ValueKind.SmallDateTime;

    private static NumericValueRangeSet RangeIn(
        ComparisonDomain domain, IReadOnlyList<NumericConstraint> constraints, SqlType type, SqlType other) =>
        constraints.Aggregate(
            NumericValueRangeSet.Universal,
            (range, constraint) => range.Intersect(domain switch
            {
                ComparisonDomain.Exact => ExactRange(constraint, type, other),
                ComparisonDomain.Days => DaysRange(constraint, type, other),
                _ => ApproximateRange(constraint, type, domain),
            }));

    private static NumericValueRangeSet ExactRange(NumericConstraint constraint, SqlType type, SqlType other)
    {
        if (IsBeyondArithmetic(constraint.Value))
        {
            return NumericValueRangeSet.Universal;
        }

        var isText = KindOf(type) == ValueKind.Text;
        var margin = isText ? ConversionMargin(other) : 0;
        if (constraint.Op == CmpOp.Ne)
        {
            return margin == 0 && (!isText || IsIntegerSpelling(constraint.Literal))
                ? NumericValueRangeSet.ForNotEquals(constraint.Value)
                : NumericValueRangeSet.Universal;
        }

        var own = OwnBounds(constraint, type);
        return new Bounds(own.Lower - margin, own.Upper + margin).ToRangeSet();
    }

    private static Bounds OwnBounds(NumericConstraint constraint, SqlType type)
    {
        if (KindOf(type) != ValueKind.Text)
        {
            return OnGrid(constraint, ScaleOf(type));
        }

        return IsIntegerSpelling(constraint.Literal)
            ? OnGrid(constraint, 0)
            : BeforeRounding(constraint, HalfStep(FractionDigits(constraint.Literal)));
    }

    private static Bounds OnGrid(NumericConstraint constraint, int? scale)
    {
        var (op, value, _) = constraint;
        if (scale is not { } digits || digits > MaxRoundedScale)
        {
            return Widened(constraint, 0);
        }

        var step = StepOf(digits);
        var floor = Math.Round(value, digits, MidpointRounding.ToNegativeInfinity);
        var ceiling = Math.Round(value, digits, MidpointRounding.ToPositiveInfinity);
        return op switch
        {
            CmpOp.Eq => new Bounds(ceiling, floor),
            CmpOp.Gt => new Bounds(floor + step, null),
            CmpOp.Ge => new Bounds(ceiling, null),
            CmpOp.Lt => new Bounds(null, ceiling - step),
            CmpOp.Le => new Bounds(null, floor),
            _ => default,
        };
    }

    private static Bounds BeforeRounding(NumericConstraint constraint, decimal half) => constraint.Op switch
    {
        CmpOp.Eq => new Bounds(constraint.Value - half, constraint.Value + half),
        CmpOp.Gt => new Bounds(constraint.Value + half, null),
        CmpOp.Ge => new Bounds(constraint.Value - half, null),
        CmpOp.Lt => new Bounds(null, constraint.Value - half),
        CmpOp.Le => new Bounds(null, constraint.Value + half),
        _ => default,
    };

    private static Bounds Widened(NumericConstraint constraint, decimal margin) => constraint.Op switch
    {
        CmpOp.Eq => new Bounds(constraint.Value - margin, constraint.Value + margin),
        CmpOp.Gt or CmpOp.Ge => new Bounds(constraint.Value - margin, null),
        CmpOp.Lt or CmpOp.Le => new Bounds(null, constraint.Value + margin),
        _ => default,
    };

    public static NumericValueRangeSet WithinRelativeTolerance(NumericConstraint constraint, decimal tolerance)
    {
        if (tolerance == 0)
        {
            return NumericLiteralFolding.ToRangeSet(constraint.Op, constraint.Value);
        }

        if (constraint.Op == CmpOp.Ne || IsBeyondArithmetic(constraint.Value))
        {
            return NumericValueRangeSet.Universal;
        }

        return Widened(constraint, Math.Abs(constraint.Value) * tolerance).ToRangeSet();
    }

    private static decimal StepOf(int scale) => new(1, 0, 0, false, (byte)scale);

    private static decimal HalfStep(int scale) => scale < MaxRoundedScale ? 5 * StepOf(scale + 1) : StepOf(MaxRoundedScale);

    private static int? ScaleOf(SqlType type) => type.Category switch
    {
        SqlTypeCategory.Decimal => type.Scale,
        SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => MoneyScale,
        _ => 0,
    };

    private static decimal ConversionMargin(SqlType other) =>
        other.Category is SqlTypeCategory.Decimal or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
            ? HalfStep(ScaleOf(other) ?? 0)
            : 0;

    private static bool IsBeyondArithmetic(decimal value) => Math.Abs(value) > decimal.MaxValue / 2;

    private static NumericValueRangeSet ApproximateRange(NumericConstraint constraint, SqlType type, ComparisonDomain domain)
    {
        var kind = KindOf(type);
        if (kind is ValueKind.Float or ValueKind.Real)
        {
            return NumericLiteralFolding.ToRangeSet(constraint.Op, Ordinal(AsStored(constraint.Value, kind)));
        }

        if (constraint.Op == CmpOp.Ne || IsBeyondArithmetic(constraint.Value))
        {
            return NumericValueRangeSet.Universal;
        }

        var own = OwnBounds(constraint, type);
        var slack = kind == ValueKind.Text ? TextToApproximateSlack : 0;
        return new Bounds(
            own.Lower is { } lower ? Images(lower, domain).Min() - slack : null,
            own.Upper is { } upper ? Images(upper, domain).Max() + slack : null).ToRangeSet();
    }

    private static IEnumerable<decimal> Images(decimal value, ComparisonDomain domain)
    {
        var wide = AsStored(value, ValueKind.Float);
        return domain == ComparisonDomain.Float
            ? [Ordinal(wide)]
            : [Ordinal(AsStored(value, ValueKind.Real)), Ordinal((float)wide)];
    }

    private static double AsStored(decimal value, ValueKind kind)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return kind == ValueKind.Real
            ? float.Parse(text, CultureInfo.InvariantCulture)
            : double.Parse(text, CultureInfo.InvariantCulture);
    }

    private static decimal Ordinal(double value)
    {
        var bits = BitConverter.DoubleToInt64Bits(value);
        return bits >= 0 ? bits : -(bits & long.MaxValue);
    }

    private static NumericValueRangeSet DaysRange(NumericConstraint constraint, SqlType type, SqlType other)
    {
        if (constraint.Op == CmpOp.Ne || IsBeyondArithmetic(constraint.Value))
        {
            return NumericValueRangeSet.Universal;
        }

        var kind = KindOf(type);
        var coarse = kind == ValueKind.SmallDateTime || KindOf(other) == ValueKind.SmallDateTime;
        var value = kind is ValueKind.Float or ValueKind.Real ? (decimal)AsStored(constraint.Value, kind) : constraint.Value;
        return Widened(constraint with { Value = value }, coarse ? SmallDateTimeMargin : DateTimeMargin).ToRangeSet();
    }
}
