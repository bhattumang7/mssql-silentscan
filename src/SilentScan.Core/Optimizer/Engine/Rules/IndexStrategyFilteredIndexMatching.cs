using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyFilteredIndexFacts
{
    public required ColRefSet FilterColumns { get; init; }

    public ColRefSet ConsumedColumns { get; init; }

    public required bool FilterLeavesResidualPredicate { get; init; }

    public required bool QueryImpliesFilter { get; init; }

    public required Func<int, bool> NormalizesToTrue { get; init; }

    public required bool UnmatchedStopsStrategy { get; init; }
}

public static class IndexStrategyFilteredIndexMatching
{
    private const byte VariableClass = 0x30;
    private const byte ParameterClass = 0x3f;

    public static IndexStrategyFilterMatch Process(
        IndexStrategyFilteredIndexFacts facts,
        IReadOnlyList<IndexStrategyConjunct> conjuncts,
        ISet<int> covered,
        ISet<int> residual)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(conjuncts);
        ArgumentNullException.ThrowIfNull(covered);
        ArgumentNullException.ThrowIfNull(residual);

        if (facts.FilterLeavesResidualPredicate)
        {
            return new IndexStrategyFilterMatch(false, false);
        }

        if (facts.QueryImpliesFilter)
        {
            for (var i = 0; i < conjuncts.Count; i++)
            {
                if (facts.NormalizesToTrue(i))
                {
                    covered.Add(i);
                    residual.Add(i);
                }
            }

            return new IndexStrategyFilterMatch(true, false);
        }

        var parameterized = conjuncts.Any(conjunct =>
            conjunct.UsedColumns.Any(column => facts.FilterColumns.Contains(column.Column))
            && conjunct.UsedColumns.Any(static column => column.ValueClass is VariableClass or ParameterClass));
        return new IndexStrategyFilterMatch(false, parameterized && facts.UnmatchedStopsStrategy)
        {
            UnmatchedIndexWarning = parameterized,
        };
    }
}
