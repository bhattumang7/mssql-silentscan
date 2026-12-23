using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed class SimpleJoinWithDistinctCountsCalculator(
    int joinType,
    bool useDistinctCounts,
    Func<int, bool, double> cardDistinct) : ISelectivityCalculator
{
    public double RedundantFilterAdjustment { get; init; } = 1.0;

    public bool TryCalculate(out double probability)
    {
        var distinct = new double[2];
        var nonExposed = 2;
        for (var i = 0; i < 2; i++)
        {
            distinct[i] = cardDistinct(i, !useDistinctCounts);
            if (distinct[i] <= 0.0)
            {
                probability = 0.0;
                return true;
            }

            if (!JoinUtility.SideExposed(joinType, i == 0))
            {
                nonExposed = i;
            }
        }

        var matches = distinct[0] > distinct[1] ? distinct[1] : distinct[0];
        var filtering = JoinUtility.FilteringJoin(joinType);
        if (useDistinctCounts && filtering)
        {
            matches = EngineHistogramJoinWalk.Clamp(matches * EngineHistogramJoinWalk.Clamp(cardDistinct(nonExposed, true) / distinct[nonExposed]));
        }

        if (JoinUtility.AntiSemiJoin(joinType))
        {
            var exposed = distinct[1 - nonExposed];
            var unmatched = EngineHistogramJoinWalk.Clamp(exposed - matches);
            var floor = exposed > 1.0 ? 1.0 : exposed;
            matches = floor > unmatched ? floor : unmatched;
        }

        for (var i = 0; i < 2; i++)
        {
            if (JoinUtility.SideExposed(joinType, i == 0))
            {
                matches = EngineHistogramJoinWalk.Clamp(matches / distinct[i]);
            }
        }

        probability = useDistinctCounts && !filtering
            ? EngineHistogramJoinWalk.Clamp(Math.Min(matches, 1.0) * RedundantFilterAdjustment)
            : matches;
        return true;
    }

    public ISelectivityCalculator? Fallback(out bool retry)
    {
        retry = false;
        return null;
    }
}

internal sealed class SimpleJoinCalculator(int joinType, double first, double second) : ISelectivityCalculator
{
    public double RedundantFilterAdjustment { get; init; } = 1.0;

    public bool TryCalculate(out double probability)
    {
        if (JoinUtility.FilteringJoin(joinType))
        {
            probability = 1.0;
            return true;
        }

        var product = EngineHistogramJoinWalk.Clamp(first * second);
        var larger = second > first ? second : first;
        probability = product <= 0.0 ? 1.0 : Math.Clamp(EngineHistogramJoinWalk.Clamp(larger / product), 0.0, 1.0);
        if (probability < 1.0)
        {
            probability = Math.Clamp(EngineHistogramJoinWalk.Clamp(probability * RedundantFilterAdjustment), 0.0, 1.0);
        }

        return true;
    }

    public ISelectivityCalculator? Fallback(out bool retry)
    {
        retry = false;
        return null;
    }
}

internal sealed class SimpleJoinWithUpperBoundCalculator(ISelectivityCalculator simple, ISelectivityCalculator bound) : ISelectivityCalculator
{
    public bool TryCalculate(out double probability)
    {
        simple.TryCalculate(out probability);
        if (!bound.TryCalculate(out var limit))
        {
            return false;
        }

        if (probability > limit)
        {
            probability = limit;
        }

        return true;
    }

    public ISelectivityCalculator? Fallback(out bool retry)
    {
        retry = false;
        return null;
    }
}

internal sealed class IndependentJoinCalculator(
    IReadOnlyList<ISelectivityCalculator> calculators,
    int joinType,
    bool conjunctive) : ISelectivityCalculator
{
    public bool TryCalculate(out double probability)
    {
        var combined = 1.0;
        foreach (var calculator in calculators)
        {
            if (!calculator.TryCalculate(out var child))
            {
                probability = 0.0;
                return false;
            }

            combined = EngineHistogramJoinWalk.Clamp(combined * (conjunctive ? child : EngineHistogramJoinWalk.Clamp(1.0 - child)));
        }

        if (JoinUtility.AntiSemiJoin(joinType))
        {
            combined = EngineHistogramJoinWalk.Clamp(1.0 - combined);
        }

        probability = conjunctive ? combined : EngineHistogramJoinWalk.Clamp(1.0 - combined);
        return true;
    }

    public ISelectivityCalculator? Fallback(out bool retry)
    {
        retry = false;
        return null;
    }
}
