using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class ImpliedJoinFilters
{
    private const int DisableTraceFlag = 2324;

    private const int MaximumPasses = 16;

    private const int LessMask = 1;

    private const int EqualMask = 2;

    private const int LessOrEqualMask = 3;

    private const int GreaterMask = 4;

    private const int GreaterOrEqualMask = 6;

    private const int NullSafeEqualMask = 0x42;

    private const int LargeIntegerPrecision = 19;

    private sealed record Side(ColRefSet Columns, ConstraintProperty Constraints, ColRefEquivalenceClasses Equivalences, bool SingleRow);

    private sealed record Conjunct(ScalarOp Left, ScalarOp Right, bool NullSafe, JoinColPredicate? Predicate, ScalarOp? Residual);

    private sealed record Bound(ScalarOp Value, bool Inclusive);

    private sealed record Run(ColRefTable ColTable, DatabaseCatalog? Catalog, bool KeyNeeded, bool DerivesBounds, HashSet<(ColRefId Column, ScalarOp Predicate)> Derived);

    private static bool BoundDerivationEnabled(IReadOnlyList<OptimizerHint> hints, DatabaseCatalog? catalog)
    {
        var hintList = hints as IList<OptimizerHint> ?? [.. hints];
        return !StatementHints.QueryTraceOnFlags(hintList).Contains(DisableTraceFlag)
            && catalog?.EnabledGlobalTraceFlags?.Contains(DisableTraceFlag) != true;
    }

    public static RelOp? Apply(RelOp root, ColRefTable colTable, DatabaseCatalog? catalog, IReadOnlyList<OptimizerHint> hints)
    {
        var keyNeeded = hints.Any(hint => hint.HintKind is OptimizerHintKind.HashJoin or OptimizerHintKind.MergeJoin)
            && !hints.Any(hint => hint.HintKind == OptimizerHintKind.LoopJoin);
        var run = new Run(colTable, catalog, keyNeeded, BoundDerivationEnabled(hints, catalog), []);
        try
        {
            using (ConstraintValueOrder.Enter())
            {
                return Repeat(root, run);
            }
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    public static bool DerivesFilterOn(RelJoin join, bool onRight, ColRefTable colTable, DatabaseCatalog? catalog)
    {
        var run = new Run(colTable, catalog, true, BoundDerivationEnabled([], catalog), []);
        try
        {
            using (ConstraintValueOrder.Enter())
            {
                var derived = Derive(join, run);
                return !ReferenceEquals(onRight ? derived.Right : derived.Left, onRight ? join.Right : join.Left);
            }
        }
        catch (UnmodeledEstimateException)
        {
            return false;
        }
    }

    private static RelOp? Repeat(RelOp root, Run run)
    {
        var current = root;
        var changed = false;
        for (var pass = 0; pass < MaximumPasses; pass++)
        {
            var rewritten = Visit(current, run);
            if (ReferenceEquals(rewritten, current))
            {
                break;
            }

            current = QueryNormalizer.PushDownPredicates(rewritten, run.ColTable);
            changed = true;
        }

        return changed ? current : null;
    }

    private static RelOp Visit(RelOp op, Run run)
    {
        switch (op)
        {
            case RelSelect select:
            {
                var child = Visit(select.Child, run);
                return ReferenceEquals(child, select.Child) ? op : select with { Child = child };
            }

            case RelProject project:
            {
                var child = Visit(project.Child, run);
                return ReferenceEquals(child, project.Child) ? op : project with { Child = child };
            }

            case RelSort sort:
            {
                var child = Visit(sort.Child, run);
                return ReferenceEquals(child, sort.Child) ? op : sort with { Child = child };
            }

            case RelTop top:
            {
                var child = Visit(top.Child, run);
                return ReferenceEquals(child, top.Child) ? op : top with { Child = child };
            }

            case RelSpool spool:
            {
                var child = Visit(spool.Child, run);
                return ReferenceEquals(child, spool.Child) ? op : spool with { Child = child };
            }

            case RelSequenceProject sequence:
            {
                var child = Visit(sequence.Child, run);
                return ReferenceEquals(child, sequence.Child) ? op : sequence with { Child = child };
            }

            case RelGroupBy groupBy:
            {
                var child = Visit(groupBy.Child, run);
                return ReferenceEquals(child, groupBy.Child) ? op : groupBy with { Child = child };
            }

            case RelUnionAll union:
            {
                var left = Visit(union.Left, run);
                var right = Visit(union.Right, run);
                return ReferenceEquals(left, union.Left) && ReferenceEquals(right, union.Right)
                    ? op
                    : union with { Left = left, Right = right };
            }

            case RelJoin join:
            {
                var left = Visit(join.Left, run);
                var right = Visit(join.Right, run);
                var visited = ReferenceEquals(left, join.Left) && ReferenceEquals(right, join.Right)
                    ? join
                    : join with { Left = left, Right = right };
                return visited.IsApply ? visited : Derive(visited, run);
            }

            default:
                return op;
        }
    }

    private static RelJoin Derive(RelJoin join, Run run)
    {
        var fromLeft = join.Kind is JoinKind.Inner or JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.LeftOuter or JoinKind.LeftAntiSemi;
        var fromRight = join.Kind is JoinKind.Inner or JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.RightOuter or JoinKind.RightAntiSemi;
        var residualConjuncts = new List<ScalarOp>();
        if (join.ResidualPredicate is { } residual)
        {
            ScalarOp.CollectConjuncts(residual, residualConjuncts);
        }

        if ((!fromLeft && !fromRight) || (join.Predicates.Count == 0 && residualConjuncts.Count == 0))
        {
            return join;
        }

        var sides = new[] { SideOf(join.Left, run), SideOf(join.Right, run) };
        var conjuncts = join.Predicates
            .Where(predicate => predicate.Operator == ComparisonOperator.Equal)
            .Select(predicate => new Conjunct(new ScaColRef(predicate.LeftCol), new ScaColRef(predicate.RightCol), predicate.IsNullSafeEqual, predicate, null))
            .Concat(residualConjuncts.Select(conjunct => AsEquality(conjunct, sides)).OfType<Conjunct>())
            .ToList();

        var pushed = new[] { new List<ScalarOp>(), new List<ScalarOp>() };
        var removedPredicates = new List<JoinColPredicate>();
        var removedResiduals = new List<ScalarOp>();
        foreach (var conjunct in conjuncts)
        {
            for (var source = 0; source < 2; source++)
            {
                if (source == 0 ? !fromLeft : !fromRight)
                {
                    continue;
                }

                var target = 1 - source;
                var sourceExpression = source == 0 ? conjunct.Left : conjunct.Right;
                var targetExpression = source == 0 ? conjunct.Right : conjunct.Left;
                if (sourceExpression is not ScaColRef sourceColumn)
                {
                    continue;
                }

                if (ConstantOf(sides[source], sourceColumn.ColRef, run) is { } constant
                    && ScalarTypeBinder.ComparisonKeepsOperandBare(sourceExpression, targetExpression, run.ColTable))
                {
                    if (targetExpression is not ScaColRef known || !AlreadyHolds(sides[target], known.ColRef, constant))
                    {
                        Push(pushed[target], sourceColumn.ColRef, new ScaComp(ComparisonOperator.Equal, targetExpression, constant, conjunct.NullSafe), run);
                    }

                    if (run.KeyNeeded || join.Hint is JoinHint.Hash or JoinHint.Merge)
                    {
                        continue;
                    }

                    if (conjunct.Predicate is { } predicate)
                    {
                        removedPredicates.Add(predicate);
                    }
                    else
                    {
                        removedResiduals.Add(conjunct.Residual!);
                    }

                    break;
                }

                if (run.DerivesBounds
                    && targetExpression is ScaColRef targetColumn
                    && IsBaseColumn(targetColumn.ColRef, run.ColTable)
                    && ScalarTypeBinder.ComparisonKeepsOperandBare(sourceColumn, targetColumn, run.ColTable)
                    && ScalarTypeBinder.ComparisonKeepsOperandBare(targetColumn, sourceColumn, run.ColTable))
                {
                    PushBounds(sides[source], sourceColumn.ColRef, sides[target], targetColumn.ColRef, pushed[target], run);
                }
            }
        }

        if (pushed[0].Count == 0 && pushed[1].Count == 0 && removedPredicates.Count == 0 && removedResiduals.Count == 0)
        {
            return join;
        }

        var keptResiduals = residualConjuncts.Where(conjunct => !removedResiduals.Contains(conjunct)).ToList();
        return join with
        {
            Left = Filtered(join.Left, pushed[0]),
            Right = Filtered(join.Right, pushed[1]),
            Predicates = EquatableList.From(join.Predicates.Where(predicate => !removedPredicates.Contains(predicate)).ToList()),
            ResidualPredicate = keptResiduals.Count == 0 ? null : Conjunction(keptResiduals),
        };
    }

    private static RelOp Filtered(RelOp child, List<ScalarOp> predicates) =>
        predicates.Count == 0 ? child : new RelSelect(child, Conjunction(predicates));

    private static ScalarOp Conjunction(List<ScalarOp> predicates) =>
        predicates.Count == 1 ? predicates[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(predicates));

    private static void Push(List<ScalarOp> into, ColRefId source, ScalarOp predicate, Run run)
    {
        if (run.Derived.Add((source, predicate)))
        {
            into.Add(predicate);
        }
    }

    private static Side SideOf(RelOp op, Run run)
    {
        var properties = LogicalPropertyDeriver.Derive(op, run.ColTable);
        var constraints = QueryNormalizer.ExtractSubtreeConstraints(op, run.ColTable, run.Catalog)
            .PropagateEquivalences(properties.EquivalenceClasses, run.ColTable);
        return new Side(properties.OutputCols, constraints, properties.EquivalenceClasses, properties.MaxCardinality == 1L);
    }

    private static Conjunct? AsEquality(ScalarOp conjunct, Side[] sides)
    {
        if (conjunct is not ScaComp { Operator: ComparisonOperator.Equal } comparison)
        {
            return null;
        }

        var first = comparison.Left.UsedColRefs();
        var second = comparison.Right.UsedColRefs();
        if (first.Count == 0 || second.Count == 0)
        {
            return null;
        }

        if (first.IsSubsetOf(sides[0].Columns) && second.IsSubsetOf(sides[1].Columns))
        {
            return new Conjunct(comparison.Left, comparison.Right, comparison.IsNullSafe, null, conjunct);
        }

        return second.IsSubsetOf(sides[0].Columns) && first.IsSubsetOf(sides[1].Columns)
            ? new Conjunct(comparison.Right, comparison.Left, comparison.IsNullSafe, null, conjunct)
            : null;
    }

    private static ScalarOp? ConstantOf(Side source, ColRefId column, Run run)
    {
        if (source.Constraints.IsContradiction
            || (!source.SingleRow && !source.Constraints.IsConstant(column, source.Equivalences)))
        {
            return null;
        }

        var domain = source.Constraints.GetDomain(column);
        var type = run.ColTable.Get(column).Type;
        if (domain.Intervals.Count == 0 && domain.AllowsNull)
        {
            return new ScaConst(null, type, true);
        }

        if (domain.HasIntervalObject
            && !domain.AllowsNull
            && domain.Intervals is [var only]
            && !only.Low.IsNegativeInfinity
            && only.Low.IsInclusive
            && only.High.IsInclusive
            && only.Low.CompareTo(only.High) == 0)
        {
            return Literal(only.Low, type);
        }

        return ComparisonsOf(source, column)
            .FirstOrDefault(comparison => comparison.Mask is EqualMask or NullSafeEqualMask)?.Expr;
    }

    private static bool AlreadyHolds(Side target, ColRefId column, ScalarOp value)
    {
        if (value is not ScaConst constant)
        {
            return ComparisonsOf(target, column).Any(comparison => comparison.Mask is EqualMask or NullSafeEqualMask && comparison.Expr.Equals(value));
        }

        var domain = target.Constraints.GetDomain(column);
        return !constant.IsNull
            && !domain.AllowsNull
            && domain.Intervals is [var only]
            && !only.Low.IsNegativeInfinity
            && only.Low.IsInclusive
            && only.High.IsInclusive
            && only.Low.CompareTo(only.High) == 0
            && constant.Value is { } held
            && ConstraintBound.FromValue(held, true).CompareTo(only.Low) == 0;
    }

    private static IReadOnlyList<ConstComparison> ComparisonsOf(Side side, ColRefId column) =>
        side.Constraints.Comparisons.TryGetValue(column, out var comparisons) ? comparisons : [];

    private static void PushBounds(Side source, ColRefId sourceColumn, Side target, ColRefId targetColumn, List<ScalarOp> into, Run run)
    {
        if (source.Constraints.IsContradiction || target.Constraints.IsContradiction)
        {
            return;
        }

        var from = source.Constraints.GetDomain(sourceColumn);
        var to = target.Constraints.GetDomain(targetColumn);
        if (from.AllowsNull)
        {
            return;
        }

        var (skipLow, skipHigh) = SkipsIntervalBounds(from, to);
        var parameterLow = skipLow && PushesParameterBound(source, sourceColumn, target, targetColumn, IsLowerMask);
        var parameterHigh = skipHigh && PushesParameterBound(source, sourceColumn, target, targetColumn, IsUpperMask);
        var type = run.ColTable.Get(sourceColumn).Type;
        var column = new ScaColRef(targetColumn);
        if ((!skipLow || parameterLow) && BoundsOf(source, sourceColumn, type, parameterLow).Low is { } low)
        {
            var op = low.Inclusive ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan;
            Push(into, sourceColumn, new ScaComp(op, column, low.Value), run);
        }

        if ((!skipHigh || parameterHigh) && BoundsOf(source, sourceColumn, type, parameterHigh).High is { } high)
        {
            var op = high.Inclusive ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan;
            Push(into, sourceColumn, new ScaComp(op, column, high.Value), run);
        }
    }

    private static (bool Low, bool High) SkipsIntervalBounds(ConstraintDomain from, ConstraintDomain to)
    {
        if (!to.AllowsNull)
        {
            if (!from.HasIntervalObject)
            {
                return (true, true);
            }

            if (to.HasIntervalObject && to.Intervals.Count == 0)
            {
                return (true, true);
            }
        }
        else
        {
            return (false, false);
        }

        if (from.Intervals.Count == 0)
        {
            return (false, false);
        }

        var low = from.Intervals[0].Low;
        var high = from.Intervals[^1].High;
        if (!to.HasIntervalObject)
        {
            return (low.IsNegativeInfinity, high.IsPositiveInfinity);
        }

        var targetLow = to.Intervals[0].Low;
        var targetHigh = to.Intervals[^1].High;
        var lowCompare = low.CompareTo(targetLow);
        var highCompare = high.CompareTo(targetHigh);
        var tighterLow = lowCompare > 0 || (lowCompare == 0 && !low.IsInclusive && targetLow.IsInclusive);
        var tighterHigh = highCompare < 0 || (highCompare == 0 && !high.IsInclusive && targetHigh.IsInclusive);
        return (!tighterLow, !tighterHigh);
    }

    private static bool IsLowerMask(int mask) => mask is EqualMask or GreaterMask or GreaterOrEqualMask;

    private static bool IsUpperMask(int mask) => mask is LessMask or EqualMask or LessOrEqualMask;

    private static bool PushesParameterBound(Side source, ColRefId sourceColumn, Side target, ColRefId targetColumn, Func<int, bool> bounds) =>
        ComparisonsOf(source, sourceColumn).Any(comparison => bounds(comparison.Mask))
        && !ComparisonsOf(target, targetColumn).Any(comparison => bounds(comparison.Mask));

    private static (Bound? Low, Bound? High) BoundsOf(Side source, ColRefId column, SqlType? type, bool parameterOnly)
    {
        Bound? low = null;
        Bound? high = null;
        var domain = source.Constraints.GetDomain(column);
        if (!parameterOnly && domain.HasIntervalObject && domain.Intervals.Count > 0)
        {
            var first = domain.Intervals[0].Low;
            var last = domain.Intervals[^1].High;
            if (!first.IsNegativeInfinity && Literal(first, type) is { } lowValue)
            {
                low = new Bound(lowValue, first.IsInclusive);
            }

            if (!last.IsPositiveInfinity && Literal(last, type) is { } highValue)
            {
                high = new Bound(highValue, last.IsInclusive);
            }
        }

        foreach (var comparison in ComparisonsOf(source, column))
        {
            if (high is null && IsUpperMask(comparison.Mask))
            {
                high = new Bound(comparison.Expr, comparison.Mask is EqualMask or LessOrEqualMask);
            }
            else if (low is null && IsLowerMask(comparison.Mask))
            {
                low = new Bound(comparison.Expr, comparison.Mask is EqualMask or GreaterOrEqualMask);
            }
        }

        return (low, high);
    }

    private static ScaConst? Literal(ConstraintBound bound, SqlType? type)
    {
        if (type is null)
        {
            return null;
        }

        switch (type.Category)
        {
            case SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
                when bound.NumericValue is { } integer && integer == decimal.Truncate(integer):
                return integer is >= int.MinValue and <= int.MaxValue
                    ? new ScaConst((int)integer, new SqlType(SqlTypeCategory.Int), false)
                    : new ScaConst(integer, new SqlType(SqlTypeCategory.Decimal, Precision: LargeIntegerPrecision, Scale: 0), false);

            case SqlTypeCategory.Bit when bound.NumericValue is { } flag:
                return new ScaConst(flag == 0 ? 0 : 1, new SqlType(SqlTypeCategory.Int), false);

            case SqlTypeCategory.UniqueIdentifier or SqlTypeCategory.Binary or SqlTypeCategory.VarBinary when bound.StringValue is { } raw:
                return new ScaConst(raw, type, false);

            case SqlTypeCategory.Decimal or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney when bound.NumericValue is { } number:
                return new ScaConst(number, type, false);

            case SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar
                when bound.StringValue is { } text:
                return new ScaConst(text, type, false);

            case SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime
                or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset
                when bound.StringValue is { } moment && TemporalConstant.TryCreate(type, moment) is { } temporal:
                return new ScaConst(temporal.ToClrValue(type.Category), type, false);

            default:
                return null;
        }
    }

    private static bool IsBaseColumn(ColRefId column, ColRefTable colTable)
    {
        var metadata = colTable.Get(column);
        return metadata.BaseTable is not null
            || (metadata.DefiningExpression is ScaColRef source && IsBaseColumn(source.ColRef, colTable));
    }
}
