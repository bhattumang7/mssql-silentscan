using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyDerivationRequest(IReadOnlySet<int> Conjuncts, int Position, bool AppliesIndexFilter);

public sealed record IndexStrategyDerivation(double Cardinality, double Rows);

public sealed record IndexStrategyJoinedCardinality(
    int JoinType,
    Func<IndexStrategyDerivationRequest, double> AlternateCardinality,
    double? JoinedRows);

public sealed record IndexStrategyCardinalityFacts
{
    public required double FullCardinality { get; init; }

    public required IReadOnlyDictionary<int, int>? DeterminingColumns { get; init; }

    public required Func<IndexStrategyDerivationRequest, IndexStrategyDerivation> Derive { get; init; }

    public required IndexStrategyJoinedCardinality? Join { get; init; }
}

public sealed record IndexStrategyCardinalityQuery(
    IndexStrategyTableFacts Table,
    IndexStrategyState State,
    IReadOnlyList<IReadOnlyList<IReadOnlySet<int>?>?> RedundancyGroups,
    IndexStrategyDerivationRequest Request);

public static class IndexStrategyCardinality
{
    private const int SingleDerivationJoinType = 1;
    private const double MinimumCardinality = 1.0;

    public static IndexStrategyCardinalityEstimate Estimate(
        IndexStrategyCardinalityQuery query,
        IndexStrategyCardinalityFacts facts)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(facts);

        var state = query.State;
        var map = state.SelectivityMap
            ?? throw new InvalidOperationException("The selectivity map is attached before access paths are built.");
        var working = WorkingSet(query, facts);
        if (working is null)
        {
            return new IndexStrategyCardinalityEstimate(
                query.Table.CardinalityObjectRows ?? 0.0,
                query.Table.StatisticsRows);
        }

        if (!query.Request.AppliesIndexFilter && working.SetEquals(map.PendingConjuncts))
        {
            return new IndexStrategyCardinalityEstimate(facts.FullCardinality, map.Selectivity);
        }

        var request = query.Request with { Conjuncts = working };
        var derived = facts.Derive(request);
        var cardinality = derived.Cardinality;
        if (facts.Join is { } join)
        {
            cardinality = Joined(join, request, cardinality);
        }

        if (facts.FullCardinality > cardinality)
        {
            cardinality = facts.FullCardinality;
        }

        return new IndexStrategyCardinalityEstimate(
            cardinality,
            map.Selectivity > derived.Rows ? map.Selectivity : derived.Rows);
    }

    private static SortedSet<int>? WorkingSet(IndexStrategyCardinalityQuery query, IndexStrategyCardinalityFacts facts)
    {
        var requested = query.Request.Conjuncts;
        var redundant = new SortedSet<int>();
        IndexStrategyPredicateSets.ConstructRedundantPredicateSet(requested, query.RedundancyGroups, requested, redundant);
        var working = new SortedSet<int>(requested);
        working.ExceptWith(redundant);
        if (facts.DeterminingColumns is not { } determining)
        {
            return working;
        }

        var predicates = query.State.Predicates;
        var columns = working.Select(conjunct => predicates[conjunct].Column).ToHashSet();
        foreach (var conjunct in working.Where(query.State.ImpliedFromOrder.Contains).ToList())
        {
            if (columns.Contains(determining.GetValueOrDefault(predicates[conjunct].Column)))
            {
                working.Remove(conjunct);
            }
        }

        return working.Count == 0 ? null : working;
    }

    private static double Joined(
        IndexStrategyJoinedCardinality join,
        IndexStrategyDerivationRequest request,
        double cardinality)
    {
        if (join.JoinType != SingleDerivationJoinType)
        {
            var alternate = join.AlternateCardinality(request);
            if (cardinality > alternate)
            {
                cardinality = alternate;
            }
        }

        if (join.JoinedRows is not { } rows || !(rows > MinimumCardinality))
        {
            return cardinality;
        }

        var quotient = CorrelatedExecutionModel.Handle(cardinality / rows);
        return quotient > MinimumCardinality ? quotient : MinimumCardinality;
    }
}
