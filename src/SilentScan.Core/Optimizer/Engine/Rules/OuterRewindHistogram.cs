using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public static class OuterRewindHistogram
{
    public static bool TryEstimate(EngineMemo memo, EngineGroup outer, ColRefId column, int compatibilityLevel, out double? rewinds)
    {
        ArgumentNullException.ThrowIfNull(memo);
        ArgumentNullException.ThrowIfNull(outer);
        rewinds = null;
        if (!outer.Stats.ColumnStats.TryGetValue(column, out var info)
            || info.LeadingStats is not { HistogramSteps.Count: > 0 } statistics)
        {
            return true;
        }

        if (DistinctSamplingProbability(memo, outer, column) is not { } probability)
        {
            return TryFromRestricted(info, outer, column, compatibilityLevel, out rewinds);
        }

        if (probability >= 1.0)
        {
            rewinds = FromSteps(statistics, outer.EstimatedRows);
            return true;
        }

        WalkHistogram? histogram;
        try
        {
            histogram = WalkHistogram.Build(statistics, memo.ColRefs.Get(column).Type)?.Munged(probability);
        }
        catch (UnmodeledEstimateException)
        {
            return false;
        }

        if (histogram is null)
        {
            return false;
        }

        rewinds = FromHistogram(histogram, outer.EstimatedRows);
        return true;
    }

    private static bool TryFromRestricted(ColRefStatInfo info, EngineGroup outer, ColRefId column, int compatibilityLevel, out double? rewinds)
    {
        rewinds = null;
        if (!outer.Stats.IsFilteredLeaf)
        {
            return false;
        }

        try
        {
            if (JoinCeCalculator.JoinInputHistogram(info, outer.Stats, column, munge: true, compatibilityLevel) is not { } restricted)
            {
                return false;
            }

            rewinds = FromHistogram(restricted, outer.EstimatedRows);
            return true;
        }
        catch (UnmodeledEstimateException)
        {
            return false;
        }
    }

    public static EngineStatsState SourceStats(EngineMemo memo, EngineGroup group, ColRefId column)
    {
        ArgumentNullException.ThrowIfNull(memo);
        ArgumentNullException.ThrowIfNull(group);
        if (group.Expressions.Count > 0
            && group.Expressions[0] is { Op: RelJoin { Kind: JoinKind.Inner, IsApply: false, Predicates.Count: 0, ResidualPredicate: null } } join)
        {
            var side = SideOf(memo, join, column);
            if (side.EstimatedRows <= group.EstimatedRows)
            {
                return SourceStats(memo, side, column);
            }
        }

        return group.Stats;
    }

    private static EngineGroup SideOf(EngineMemo memo, EngineGroupExpr join, ColRefId column)
    {
        var left = memo.GetGroup(join.ChildGroupIds[0]);
        return left.Properties.OutputCols.Contains(column) ? left : memo.GetGroup(join.ChildGroupIds[1]);
    }

    private static double? DistinctSamplingProbability(EngineMemo memo, EngineGroup group, ColRefId column)
    {
        if (group.Expressions.Count == 0)
        {
            return null;
        }

        var expression = group.Expressions[0];
        switch (expression.Op)
        {
            case RelGet:
                return 1.0;

            case RelSelect select when RecordsNoConstraintOn(select.Predicate, column, group.Properties.OuterRefs):
                return Through(memo, group, memo.GetGroup(expression.ChildGroupIds[0]), column);

            case RelProject project when project.Assignments.All(a => a.OutputCol != column):
                return DistinctSamplingProbability(memo, memo.GetGroup(expression.ChildGroupIds[0]), column);

            case RelJoin { Kind: JoinKind.Inner, IsApply: false, Predicates.Count: 0, ResidualPredicate: null }:
                return Through(memo, group, SideOf(memo, expression, column), column);

            default:
                return null;
        }
    }

    private static bool RecordsNoConstraintOn(ScalarOp predicate, ColRefId column, ColRefSet outerRefs) =>
        ScalarOp.FlattenConjuncts(predicate).All(conjunct =>
            !conjunct.UsedColRefs().Contains(column)
            || (conjunct is ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef left, Right: ScaColRef right }
                && (outerRefs.Contains(left.ColRef) || outerRefs.Contains(right.ColRef))));

    private static double? Through(EngineMemo memo, EngineGroup group, EngineGroup child, ColRefId column)
    {
        if (DistinctSamplingProbability(memo, child, column) is not { } below)
        {
            return null;
        }

        return child.EstimatedRows > group.EstimatedRows
            ? below * (group.EstimatedRows / child.EstimatedRows)
            : below;
    }

    private static double FromSteps(CatalogStatisticsInfo statistics, double card)
    {
        var buckets = new List<RewindBucket>(statistics.HistogramSteps.Count * 2);
        var total = 0.0;
        foreach (var step in statistics.HistogramSteps)
        {
            total += step.EqualRows + step.RangeRows;
            buckets.Add(new RewindBucket(1.0, step.EqualRows));
            if (step.DistinctRangeRows > 0.0)
            {
                buckets.Add(new RewindBucket(step.DistinctRangeRows, step.RangeRows / step.DistinctRangeRows));
            }
        }

        return CorrelatedExecutionModel.CardRewinds(buckets, total, card);
    }

    private static double FromHistogram(WalkHistogram histogram, double card)
    {
        var buckets = new List<RewindBucket>(histogram.Steps.Length + 2)
        {
            new(histogram.NullDistinct, histogram.NullDensity),
            new(histogram.MinDistinct, histogram.MinDensity),
        };
        foreach (var step in histogram.Steps)
        {
            buckets.Add(new RewindBucket(step.Distinct, step.Distinct > 0.0 ? step.Rows / step.Distinct : 0.0));
        }

        return CorrelatedExecutionModel.CardRewinds(buckets, histogram.TotalRows, card);
    }
}
