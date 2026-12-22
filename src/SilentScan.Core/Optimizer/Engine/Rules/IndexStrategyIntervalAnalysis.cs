using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategySeekability(
    int Result,
    ColRefId? Column,
    int ComparisonType,
    bool HasConvert,
    bool NeedsRange,
    bool NeedsRuntimeRange,
    IndexStrategyOperand? Other)
{
    public const int Seekable = 0;

    public const int SeekableWithResidual = 1;

    public const int NotSeekable = 2;

    public static IndexStrategySeekability Rejected { get; } = new(NotSeekable, null, 0, false, false, false, null);
}

public static class IndexStrategyIntervalAnalysis
{
    private const int ComparisonOperator = 0x64;
    private const int ColumnReferenceOperator = 0x63;
    private const int ConstantOperator = 0x62;
    private const int ConversionOperator = 0x60;
    private const int LogicalOperator = 0x59;
    private const int IntrinsicOperator = 0x58;
    private const int AndKind = 0;
    private const int OrKind = 2;
    private const int LikeIntrinsic = 0x1ad;
    private const int RegexpLikeIntrinsic = 0x28f;
    private const int TransparentIntrinsic = 0x8a;
    private const int RegexpSwitch = 421;
    private const int LessKind = 1;
    private const int LessOrEqualKind = 3;
    private const int GreaterKind = 4;
    private const int GreaterOrEqualKind = 6;
    private const int UnusableKind = 1;
    private const int EqualityKind = 2;
    private const int GreaterRangeKind = 3;
    private const int LessRangeKind = 4;
    private const int RangePointKind = 5;
    private const int SeekKind = 9;
    private const byte VirtualClass = 0x2f;
    private const int LowerBoundFlag = 4;
    private const int UpperBoundFlag = 8;
    private const int InclusiveLowerFlag = 0x10;
    private const int InclusiveUpperFlag = 0x20;
    private const int LikeColumnChild = 0;
    private const int LikePatternChild = 1;
    private const int LikeLowerChild = 3;
    private const int LikeUpperChild = 4;
    private const int LikeFlagsChild = 5;
    private const int LikeChildCount = 6;
    private const long MinimumPages = 2;
    private const double RowsPerDisjunct = 10.0;

    public static IndexStrategyPredicateInfo IntervalPredicate(
        IndexStrategyContext context,
        IndexStrategyTableFacts table,
        IndexStrategyConjunct conjunct,
        IndexStrategyColumnRef column,
        IndexStrategyPredicateInfo info)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(conjunct);
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(info);

        if (conjunct.OperatorId == IntrinsicOperator && conjunct.IntrinsicId == LikeIntrinsic)
        {
            return PatternPredicate(context, table, conjunct, column, info, regexp: false);
        }

        if (context.FeatureSwitch(RegexpSwitch)
            && conjunct.OperatorId == IntrinsicOperator
            && conjunct.IntrinsicId == RegexpLikeIntrinsic)
        {
            return PatternPredicate(context, table, conjunct, column, info, regexp: true);
        }

        if (conjunct.OperatorId == LogicalOperator && conjunct.LogicalKind is AndKind or OrKind)
        {
            return AndOrPredicate(context, table, conjunct, column, info);
        }

        return IndexStrategyConjunctAnalysis.IsNotNullTest(conjunct)
            ? NotNullPredicate(conjunct, column, info)
            : ComparisonPredicate(context, table, conjunct, column, info);
    }

    public static IndexStrategyConjunct? BoundsFromLike(IndexStrategyConjunct like)
    {
        ArgumentNullException.ThrowIfNull(like);

        if (like.Values.Count < LikeChildCount
            || like.Values[LikePatternChild].OperatorId != ConstantOperator
            || like.Values[LikeLowerChild].OperatorId != ConstantOperator
            || like.Values[LikeUpperChild].OperatorId != ConstantOperator
            || like.Values[LikeFlagsChild].OperatorId != ConstantOperator)
        {
            return null;
        }

        var column = like.Values[LikeColumnChild];
        var flags = like.Values[LikeFlagsChild].ConstantNumber;
        var bounds = new List<IndexStrategyConjunct>();
        if ((flags & LowerBoundFlag) != 0)
        {
            var type = (flags & InclusiveLowerFlag) != 0 ? GreaterOrEqualKind : GreaterKind;
            bounds.Add(Comparison(like, type, column, like.Values[LikeLowerChild]));
        }

        if ((flags & UpperBoundFlag) != 0)
        {
            var type = (flags & InclusiveUpperFlag) != 0 ? LessOrEqualKind : LessKind;
            bounds.Add(Comparison(like, type, column, like.Values[LikeUpperChild]));
        }

        return bounds.Count switch
        {
            0 => null,
            1 => bounds[0],
            _ => new IndexStrategyConjunct
            {
                OperatorId = LogicalOperator,
                LogicalKind = AndKind,
                Operands = bounds,
                UsedColumns = like.UsedColumns,
            },
        };
    }

    public static IndexStrategySeekability SeekableCompareThroughConvert(
        IndexStrategyContext context,
        IndexStrategyTableFacts table,
        IndexStrategyConjunct conjunct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(conjunct);

        if (conjunct.OperatorId != ComparisonOperator
            || conjunct.ComparisonType is not (1 or 2 or 3 or 4 or 6 or OperatorTypeCallbacks.IsKind)
            || conjunct.Values.Count < 2)
        {
            return IndexStrategySeekability.Rejected;
        }

        var comparisonType = conjunct.ComparisonType.Value;
        var columnSide = conjunct.Values[0];
        var other = conjunct.Values[1];
        if (TableColumn(table, columnSide) is null)
        {
            (columnSide, other) = (other, columnSide);
            comparisonType = IndexStrategySimpleCompare.Reverse(comparisonType);
        }

        if (TableColumn(table, columnSide) is not { } column)
        {
            return IndexStrategySeekability.Rejected;
        }

        var converted = columnSide.OperatorId == ConversionOperator ? columnSide : null;
        if (converted is { StyledConvert: true } && context.CorrectConversionSemantics
            || !other.UsedColumns.Intersect(table.Columns).IsEmpty)
        {
            return IndexStrategySeekability.Rejected;
        }

        var (result, needsRange, runtimeRange) = Classify(
            context,
            (converted?.Source ?? columnSide).Type,
            converted?.Type,
            other.Type);
        if ((runtimeRange || result == IndexStrategySeekability.SeekableWithResidual) && IsMemoryOptimized(table))
        {
            return IndexStrategySeekability.Rejected;
        }

        return new IndexStrategySeekability(result, column, comparisonType, converted is not null, needsRange, runtimeRange, other);
    }

    private static (int Result, bool NeedsRange, bool NeedsRuntimeRange) Classify(
        IndexStrategyContext context,
        SqlType? columnType,
        SqlType? convertType,
        SqlType? otherType)
    {
        if (columnType is null || otherType is null)
        {
            return (IndexStrategySeekability.NotSeekable, false, false);
        }

        if (ConversionType.From(columnType, unknownLengthIsEmpty: true) is not { } column
            || ConversionType.From(otherType, unknownLengthIsEmpty: true) is not { } other)
        {
            return (columnType.Category == otherType.Category
                ? IndexStrategySeekability.Seekable
                : IndexStrategySeekability.NotSeekable, false, false);
        }

        var compared = column;
        var result = IndexStrategySeekability.Seekable;
        var runtimeRange = false;
        if (convertType is not null)
        {
            if (ConversionType.From(convertType, unknownLengthIsEmpty: true) is not { } target)
            {
                return (IndexStrategySeekability.NotSeekable, false, false);
            }

            compared = target with { Collation = target.Collation ?? column.Collation };
            int? level = context.CompatibilityLevel == 0 ? null : context.CompatibilityLevel;
            if (ConversionModel.ThroughConvert(column, compared, level) is not { } through)
            {
                return (IndexStrategySeekability.NotSeekable, false, false);
            }

            result = Seekability(through.Seek);
            runtimeRange = through.NeedsRuntimeRange;
        }

        var needsRange = ConversionModel.AreMismatchedTypes(compared, other);
        if (result != IndexStrategySeekability.NotSeekable && needsRange)
        {
            var mismatched = ConversionModel.WithMismatchedTypes(compared, other);
            runtimeRange |= mismatched.NeedsRuntimeRange;
            if (mismatched.Seek != ConvertSeek.Kept)
            {
                result = Seekability(mismatched.Seek);
            }
        }

        return (result, needsRange, runtimeRange);
    }

    private static int Seekability(ConvertSeek seek) => seek switch
    {
        ConvertSeek.Kept => IndexStrategySeekability.Seekable,
        ConvertSeek.Dynamic => IndexStrategySeekability.SeekableWithResidual,
        _ => IndexStrategySeekability.NotSeekable,
    };

    private static ColRefId? TableColumn(IndexStrategyTableFacts table, IndexStrategyOperand operand)
    {
        var inner = operand.OperatorId == ConversionOperator ? operand.Source : operand;
        return inner is { OperatorId: ColumnReferenceOperator, Column: { } column } && table.Columns.Contains(column.Column)
            ? column.Column
            : null;
    }

    private static bool IsMemoryOptimized(IndexStrategyTableFacts table) => (table.FlagsD2 & 2) != 0;

    private static IndexStrategyConjunct Comparison(
        IndexStrategyConjunct source,
        int comparisonType,
        IndexStrategyOperand first,
        IndexStrategyOperand second) =>
        new()
        {
            OperatorId = ComparisonOperator,
            ComparisonType = comparisonType,
            Values = [first, second],
            UsedColumns = source.UsedColumns,
        };

    private static IndexStrategyPredicateInfo ComparisonPredicate(
        IndexStrategyContext context,
        IndexStrategyTableFacts table,
        IndexStrategyConjunct conjunct,
        IndexStrategyColumnRef column,
        IndexStrategyPredicateInfo info)
    {
        var seek = SeekableCompareThroughConvert(context, table, conjunct);
        var second = (byte)(info.SecondMarks & ~IndexStrategyPredicateInfo.ConvertedSecondMark);
        if (seek.HasConvert)
        {
            second |= IndexStrategyPredicateInfo.ConvertedSecondMark;
        }

        info = info with { Kind = UnusableKind, SecondMarks = second };
        if (seek.Result == IndexStrategySeekability.NotSeekable
            || seek.Column != column.Column
            || column.IsVirtualColumn && seek.ComparisonType is not (EqualityKind or OperatorTypeCallbacks.IsKind))
        {
            return info;
        }

        var kind = seek.ComparisonType switch
        {
            EqualityKind or OperatorTypeCallbacks.IsKind => seek.NeedsRuntimeRange ? SeekKind : EqualityKind,
            LessKind or LessOrEqualKind => LessRangeKind,
            _ => GreaterRangeKind,
        };
        var marks = info.Marks;
        var other = seek.Other!;
        if (kind == EqualityKind)
        {
            second |= IndexStrategyPredicateInfo.EqualitySecondMark;
            marks = (byte)(marks & ~IndexStrategyPredicateInfo.AddsSecondEquality);
            if (other.OperatorId == ConstantOperator || other.OperatorId == ColumnReferenceOperator && other.IsParameterOrVariable)
            {
                marks |= IndexStrategyPredicateInfo.AddsSecondEquality;
            }
        }

        var memoryOptimized = IsMemoryOptimized(table);
        var converted = seek.NeedsRange || seek.HasConvert;
        if (!memoryOptimized && converted && kind != EqualityKind)
        {
            marks |= IndexStrategyPredicateInfo.RangeKindMark;
        }

        var unknownValue = !memoryOptimized && converted
            || other.OperatorId != ConstantOperator
            || other.IsNullConstant;
        if (unknownValue)
        {
            marks |= IndexStrategyPredicateInfo.UnknownValueMark;
        }

        return info with
        {
            Kind = kind,
            Column = column.Column.Value,
            Marks = marks,
            SecondMarks = second,
            HasIndexResidual = info.HasIndexResidual || seek.Result == IndexStrategySeekability.SeekableWithResidual,
        };
    }

    private static IndexStrategyPredicateInfo NotNullPredicate(
        IndexStrategyConjunct conjunct,
        IndexStrategyColumnRef column,
        IndexStrategyPredicateInfo info)
    {
        info = info with { Kind = UnusableKind };
        var tested = conjunct.Values.Take(2).FirstOrDefault(static value => value.OperatorId == ColumnReferenceOperator);
        return tested?.Column?.Column == column.Column
            ? info with { Kind = SeekKind, Column = column.Column.Value }
            : info;
    }

    private static IndexStrategyPredicateInfo PatternPredicate(
        IndexStrategyContext context,
        IndexStrategyTableFacts table,
        IndexStrategyConjunct conjunct,
        IndexStrategyColumnRef column,
        IndexStrategyPredicateInfo info,
        bool regexp)
    {
        info = info with
        {
            Kind = UnusableKind,
            Marks = (byte)(info.Marks & 0x0f),
            SecondMarks = (byte)(info.SecondMarks & ~IndexStrategyPredicateInfo.EqualitySecondMark),
        };
        if (conjunct.Values.Count < 2
            || conjunct.Values[LikeColumnChild].Type is not { } firstType
            || !ConversionModel.IsSelfComparableCategory(firstType.Category))
        {
            return info;
        }

        var first = conjunct.Values[LikeColumnChild];
        var pattern = conjunct.Values[LikePatternChild];
        if (first.OperatorId == IntrinsicOperator)
        {
            if (first.IntrinsicId != TransparentIntrinsic || first.Source is not { } inner)
            {
                return info;
            }

            first = inner;
        }

        if (!first.UsedColumns.Contains(column.Column) || pattern.UsedColumns.Contains(column.Column))
        {
            return info;
        }

        if (pattern.OperatorId != ConstantOperator)
        {
            if (first.OperatorId != ColumnReferenceOperator
                || pattern.EnclaveCompareRequired && IsLargeObject(pattern.Type))
            {
                return info;
            }

            return info with
            {
                Kind = SeekKind,
                Column = column.Column.Value,
                Marks = (byte)(info.Marks | IndexStrategyPredicateInfo.UnknownValueMark | IndexStrategyPredicateInfo.RangeKindMark),
                HasIndexResidual = true,
            };
        }

        var bounds = regexp ? conjunct.RegexpBounds : BoundsFromLike(conjunct);
        if (bounds is null)
        {
            return info;
        }

        info = IntervalPredicate(context, table, bounds, column, info);
        return info.Kind == UnusableKind || info.HasIndexResidual ? info : info with { HasIndexResidual = true };
    }

    private static bool IsLargeObject(SqlType? type) =>
        type is not null && ConversionType.From(type, unknownLengthIsEmpty: true) is { IsLargeObject: true };

    private static IndexStrategyPredicateInfo AndOrPredicate(
        IndexStrategyContext context,
        IndexStrategyTableFacts table,
        IndexStrategyConjunct conjunct,
        IndexStrategyColumnRef column,
        IndexStrategyPredicateInfo info)
    {
        info = info with
        {
            Kind = UnusableKind,
            Marks = (byte)(info.Marks & 0x0f),
            SecondMarks = (byte)(info.SecondMarks & ~IndexStrategyPredicateInfo.EqualitySecondMark),
        };
        var isAnd = conjunct.LogicalKind == AndKind;
        if (!isAnd && column.IsVirtualColumn)
        {
            return info;
        }

        if (!isAnd && RangePointColumn(conjunct) == column.Column)
        {
            return info with { Kind = RangePointKind, Column = column.Column.Value };
        }

        var lower = false;
        var upper = false;
        var residual = false;
        foreach (var operand in conjunct.Operands)
        {
            if (IndexStrategyConjunctAnalysis.IsNotNullTest(operand))
            {
                return info;
            }

            var seed = new IndexStrategyPredicateInfo(UnusableKind, 0);
            var child = isAnd
                ? ComparisonPredicate(context, table, operand, column, seed)
                : IntervalPredicate(context, table, operand, column, seed);
            if (child.Kind == UnusableKind)
            {
                return info;
            }

            info = Merge(info, child);
            residual |= child.HasIndexResidual;
            if (!isAnd)
            {
                continue;
            }

            var isLower = child.Kind is EqualityKind or GreaterRangeKind;
            var isUpper = child.Kind is EqualityKind or LessRangeKind;
            if (!isLower && !isUpper || isLower && lower || isUpper && upper)
            {
                return info;
            }

            lower |= isLower;
            upper |= isUpper;
        }

        if (!isAnd && !AcceptsDisjunction(context, table, conjunct.Operands.Count, info.Marks))
        {
            return info;
        }

        var marks = (byte)(info.Marks & ~IndexStrategyPredicateInfo.DefaultKindMark);
        if (!isAnd)
        {
            marks |= IndexStrategyPredicateInfo.DefaultKindMark;
        }

        return info with
        {
            Kind = SeekKind,
            Column = column.Column.Value,
            Marks = marks,
            HasIndexResidual = info.HasIndexResidual || residual,
        };
    }

    private static IndexStrategyPredicateInfo Merge(IndexStrategyPredicateInfo info, IndexStrategyPredicateInfo child)
    {
        var merged = child.Marks
            & (IndexStrategyPredicateInfo.UnknownValueMark
                | IndexStrategyPredicateInfo.RangeKindMark
                | IndexStrategyPredicateInfo.DefaultKindMark);
        var marks = (byte)(info.Marks | merged);
        if ((child.Marks & (IndexStrategyPredicateInfo.RangeKindMark
            | IndexStrategyPredicateInfo.MultipleKindMark
            | IndexStrategyPredicateInfo.UnknownValueMark)) != 0)
        {
            marks |= IndexStrategyPredicateInfo.MultipleKindMark;
        }

        return info with
        {
            Marks = marks,
            SecondMarks = (byte)(info.SecondMarks | (child.SecondMarks & IndexStrategyPredicateInfo.EqualitySecondMark)),
        };
    }

    private static bool AcceptsDisjunction(
        IndexStrategyContext context,
        IndexStrategyTableFacts table,
        int count,
        byte marks)
    {
        if (context.KeepsLongDisjunctions
            || table.HasForceSeekHint
            || table.HasSeekColumnsHint
            || (marks & IndexStrategyPredicateInfo.MultipleKindMark) == 0
            || IsMemoryOptimized(table))
        {
            return true;
        }

        return table.Pages >= MinimumPages
            && count <= table.Pages * 2.0
            && count * RowsPerDisjunct <= (table.CardinalityObjectRows ?? 0.0);
    }

    private static ColRefId? RangePointColumn(IndexStrategyConjunct conjunct)
    {
        ColRefId? found = null;
        foreach (var disjunct in conjunct.Operands)
        {
            if (disjunct.OperatorId != ComparisonOperator
                || disjunct.ComparisonType != EqualityKind
                || disjunct.Values.Count < 2
                || PointColumn(disjunct) is not { } column
                || found is { } first && first != column.Column
                || column.ValueClass == VirtualClass)
            {
                return null;
            }

            found = column.Column;
        }

        return found;
    }

    private static IndexStrategyColumnRef? PointColumn(IndexStrategyConjunct comparison)
    {
        for (var i = 0; i < 2; i++)
        {
            var column = comparison.Values[i];
            var constant = comparison.Values[1 - i];
            if (column.OperatorId != ColumnReferenceOperator
                || constant.OperatorId != ConstantOperator
                || constant.IsNullConstant)
            {
                continue;
            }

            return IsLargeObject(constant.Type) && !IsLargeObject(column.Type) ? null : column.Column;
        }

        return null;
    }
}
