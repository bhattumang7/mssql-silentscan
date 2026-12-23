using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record MultiColumnStatistics(ColRefSet Columns, double DistinctCount);

internal sealed record CollectionDistinctPlan(
    ColRefSet Covered,
    IReadOnlyList<MultiColumnStatistics> MultiColumn,
    IReadOnlyList<ColRefId> SingleColumns,
    int GuessedColumns,
    MultiColumnStatistics? Superset);

internal sealed record LeafDistinctSide(
    double Cardinality,
    ColRefSet StatisticsColumns,
    IReadOnlyList<MultiColumnStatistics> MultiColumn,
    Func<ColRefId, bool> HasStatistics,
    Func<ColRefId, double, double?> SingleColumn);

internal sealed record FilteredDistinctSide(
    LeafDistinctSide Child,
    double Cardinality,
    ColRefSet LocalColumns,
    Func<ColRefId, double?> LocalSelectivity,
    Func<ColRefId, bool, double?> FilteredColumnDistinct);

internal sealed record FilteredDistinctPlan(
    ColRefSet HistogramColumns,
    CollectionDistinctPlan? ChildPlan,
    CollectionDistinctPlan? RelationPlan,
    ColRefSet Covered);

internal static partial class CardUtilSql12
{
    public const int DistinctRequireStatistics = 1;

    public const int DistinctRequireSingleCover = 2;

    public const int DistinctAllowPartialCover = 4;

    private static readonly Dictionary<ColRefId, double> NoRestrictions = [];

    public static double CardDistinct(
        DistinctPlanKind kind,
        bool useContext,
        double cardinality,
        Func<double> cardForColumns,
        Func<double> collectionDistinct)
    {
        if (kind == DistinctPlanKind.UniqueKey)
        {
            return cardForColumns();
        }

        var value = kind == DistinctPlanKind.Trivial ? 1.0 : collectionDistinct();
        if (kind == DistinctPlanKind.Collection)
        {
            if (value > 0.0)
            {
                return value;
            }

            value = Math.Min(cardForColumns(), 1.0);
        }

        return useContext ? Math.Min(value, cardinality) : value;
    }

    public static double CardDistinctMunged(double totalRows, double distinct, double density, double sampleRows) =>
        EngineHistogramJoinWalk.Clamp(distinct * GroupByAndTopCardinalityEstimator.ProbSampleWithoutReplacement(totalRows, density, sampleRows));

    public static (IReadOnlyList<MultiColumnStatistics> Chosen, ColRefSet Uncovered) ChooseMultiColumn(
        IReadOnlyList<MultiColumnStatistics> statistics,
        ColRefSet requested)
    {
        foreach (var exact in statistics)
        {
            if (exact.Columns == requested)
            {
                return ([exact], ColRefSet.Empty);
            }
        }

        var candidates = statistics
            .Where(s => s.Columns.IsSubsetOf(requested))
            .OrderByDescending(s => s.Columns.Count)
            .ToList();
        var chosen = new List<MultiColumnStatistics>();
        var remaining = requested;
        foreach (var candidate in candidates)
        {
            if (!candidate.Columns.IsSubsetOf(remaining))
            {
                continue;
            }

            if (candidates.Exists(other => other.Columns != candidate.Columns
                    && other.Columns.Count == candidate.Columns.Count
                    && other.Columns.IsSubsetOf(remaining)
                    && other.Columns.Overlaps(candidate.Columns)
                    && other.DistinctCount != candidate.DistinctCount))
            {
                throw new UnmodeledEstimateException("Overlapping multi-column statistics of equal width are ordered by their update date and sample size, which are not modelled.");
            }

            chosen.Add(candidate);
            remaining = remaining.Except(candidate.Columns);
        }

        return (chosen, remaining);
    }

    public static CollectionDistinctPlan? PlanCollectionDistinct(LeafDistinctSide side, ColRefSet requested, int flags)
    {
        var own = requested.Intersect(side.StatisticsColumns);
        var outside = requested.Except(side.StatisticsColumns);
        var (chosen, uncovered) = ChooseMultiColumn(side.MultiColumn, own);
        var singleCover = uncovered.IsEmpty && chosen.Count == 1;
        if ((flags & DistinctRequireSingleCover) != 0 && !singleCover)
        {
            return null;
        }

        var requireStatistics = (flags & DistinctRequireStatistics) != 0;
        if (chosen.Count == 0 && requireStatistics)
        {
            return null;
        }

        var covered = own;
        var singles = new List<ColRefId>();
        var guessed = 0;
        if (!uncovered.IsEmpty)
        {
            if (requireStatistics)
            {
                if ((flags & DistinctAllowPartialCover) == 0)
                {
                    return null;
                }

                covered = own.Except(uncovered);
            }
            else
            {
                foreach (var column in uncovered.ToList())
                {
                    if (side.HasStatistics(column))
                    {
                        singles.Add(column);
                    }
                    else
                    {
                        guessed++;
                    }
                }
            }
        }

        MultiColumnStatistics? superset = null;
        if (!singleCover && !own.IsEmpty)
        {
            foreach (var candidate in side.MultiColumn)
            {
                if (own.IsSubsetOf(candidate.Columns)
                    && !candidate.Columns.IsSubsetOf(own)
                    && (superset is null || superset.DistinctCount > candidate.DistinctCount))
                {
                    superset = candidate;
                }
            }
        }

        return new CollectionDistinctPlan(covered.Union(outside), chosen, singles, guessed, superset);
    }

    public static double CollectionDistinct(
        LeafDistinctSide side,
        CollectionDistinctPlan plan,
        double selectivity,
        IReadOnlyDictionary<ColRefId, double> restrictions,
        CardinalityModelOptions options)
    {
        var card = side.Cardinality;
        var rows = EngineHistogramJoinWalk.Clamp(selectivity * card);
        var values = new List<double>();
        foreach (var statistics in plan.MultiColumn)
        {
            var distinct = statistics.DistinctCount;
            var lookup = distinct > 0.0 ? CardDistinctMunged(card, distinct, EngineHistogramJoinWalk.Clamp(card / distinct), rows) : distinct;
            var floor = Math.Min(rows, 1.0);
            var value = floor > lookup ? floor : lookup;
            values.Add(RestrictByContext(side, statistics.Columns, value, selectivity, restrictions));
        }

        var guessed = plan.GuessedColumns;
        foreach (var column in plan.SingleColumns)
        {
            if (restrictions.TryGetValue(column, out var restricted))
            {
                values.Add(restricted);
            }
            else if (side.SingleColumn(column, selectivity) is { } single)
            {
                values.Add(single);
            }
            else
            {
                guessed++;
            }
        }

        if (guessed != 0)
        {
            values.Add(GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(rows, guessed));
        }

        var combined = GroupByAndTopCardinalityEstimator.CombineDistinctCounts(rows, values, options);
        if (plan.Superset is not { DistinctCount: > 0.0 } superset || (plan.Covered.Count <= 1 && guessed == 0))
        {
            return combined;
        }

        var cap = CardDistinctMunged(card, superset.DistinctCount, EngineHistogramJoinWalk.Clamp(card / superset.DistinctCount), rows);
        cap = RestrictByContext(side, superset.Columns, cap, selectivity, restrictions);
        return combined > cap ? cap : combined;
    }

    private static double RestrictByContext(
        LeafDistinctSide side,
        ColRefSet columns,
        double value,
        double selectivity,
        IReadOnlyDictionary<ColRefId, double> restrictions)
    {
        foreach (var column in columns.ToList())
        {
            if (restrictions.TryGetValue(column, out var restricted) && side.SingleColumn(column, selectivity) is { } single)
            {
                var factor = single > 0.0 ? EngineHistogramJoinWalk.Clamp(restricted / single) : 1.0;
                value = EngineHistogramJoinWalk.Clamp(value * factor);
            }
        }

        return value;
    }

    public static double ProbSelectivityForColumns(FilteredDistinctSide side, ColRefSet columns)
    {
        var probability = MaximumProbability;
        foreach (var column in columns.Intersect(side.LocalColumns).ToList())
        {
            if (side.LocalSelectivity(column) is { } local)
            {
                probability = EngineHistogramJoinWalk.Clamp(probability * local);
            }
        }

        return probability;
    }

    public static double FilterCardForColumns(FilteredDistinctSide side, ColRefSet columns, bool useContext)
    {
        var child = side.Child.Cardinality;
        if (useContext)
        {
            return Math.Min(child, side.Cardinality);
        }

        var ratio = child > 0.0 ? EngineHistogramJoinWalk.Clamp(side.Cardinality / child) : 0.0;
        var local = ProbSelectivityForColumns(side, columns);
        var value = EngineHistogramJoinWalk.Clamp(child * (ratio > local ? ratio : local));
        return Math.Max(value, 1.0);
    }

    public static FilteredDistinctPlan? PlanFilteredDistinct(FilteredDistinctSide side, ColRefSet requested, int flags)
    {
        var histogram = requested.Intersect(side.LocalColumns);
        var rest = requested.Except(histogram);
        CollectionDistinctPlan? childPlan = null;
        CollectionDistinctPlan? relation = null;
        if (!histogram.IsEmpty && !rest.IsEmpty)
        {
            relation = PlanCollectionDistinct(side.Child, requested, DistinctRequireStatistics | DistinctRequireSingleCover);
        }

        if (relation is null)
        {
            if (!rest.IsEmpty)
            {
                childPlan = PlanCollectionDistinct(side.Child, rest, flags);
            }

            if (!histogram.IsEmpty)
            {
                relation = PlanCollectionDistinct(side.Child, histogram, DistinctRequireStatistics | DistinctRequireSingleCover);
                if (relation is null && (flags & DistinctRequireStatistics) != 0)
                {
                    histogram = ColRefSet.Empty;
                }
                else if (relation is null && (flags & DistinctRequireSingleCover) != 0 && histogram.Count > 1)
                {
                    return null;
                }
            }
        }

        if ((flags & DistinctRequireSingleCover) != 0 && childPlan is not null && !histogram.IsEmpty)
        {
            return null;
        }

        var covered = relation?.Covered ?? histogram;
        if (childPlan is not null)
        {
            covered = covered.Union(childPlan.Covered);
        }

        if (covered.IsEmpty || ((flags & DistinctAllowPartialCover) == 0 && !requested.IsSubsetOf(covered)))
        {
            return null;
        }

        return new FilteredDistinctPlan(histogram, childPlan, relation, covered);
    }

    public static double FilteredDistinct(
        FilteredDistinctSide side,
        FilteredDistinctPlan plan,
        ColRefSet requested,
        bool useContext,
        CardinalityModelOptions options)
    {
        var child = side.Child;
        var selectivity = child.Cardinality > 0.0 ? EngineHistogramJoinWalk.Clamp(side.Cardinality / child.Cardinality) : 0.0;
        var sampled = useContext ? Math.Min(selectivity, MaximumProbability) : MaximumProbability;
        var values = new List<double>();
        if (plan.ChildPlan is { } childPlan)
        {
            values.Add(CardDistinct(
                DistinctPlanKind.Collection,
                useContext,
                child.Cardinality,
                () => child.Cardinality,
                () => CollectionDistinct(child, childPlan, sampled, NoRestrictions, options)));
        }

        var guessed = ColRefSet.Empty;
        var restrictions = new Dictionary<ColRefId, double>();
        foreach (var column in plan.HistogramColumns.ToList())
        {
            if (side.FilteredColumnDistinct(column, useContext) is not { } distinct)
            {
                guessed = guessed.Add(column);
                continue;
            }

            var value = CardDistinctFromHistogram(side.Cardinality, distinct);
            if (plan.RelationPlan is null)
            {
                values.Add(value);
            }
            else
            {
                restrictions[column] = value;
            }
        }

        if (plan.RelationPlan is { } relation)
        {
            var relationSelectivity = sampled;
            if (useContext)
            {
                var local = ProbSelectivityForColumns(side, plan.HistogramColumns);
                if (local > 0.0)
                {
                    relationSelectivity = Math.Min(EngineHistogramJoinWalk.Clamp(selectivity / local), MaximumProbability);
                }
            }

            values.Add(CardDistinct(
                DistinctPlanKind.Collection,
                useContext,
                child.Cardinality,
                () => child.Cardinality,
                () => CollectionDistinct(child, relation, relationSelectivity, restrictions, options)));
        }

        if (!guessed.IsEmpty)
        {
            values.Add(GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(FilterCardForColumns(side, guessed, useContext), guessed.Count));
        }

        return GroupByAndTopCardinalityEstimator.CombineDistinctCounts(FilterCardForColumns(side, requested, useContext), values, options);
    }
}
