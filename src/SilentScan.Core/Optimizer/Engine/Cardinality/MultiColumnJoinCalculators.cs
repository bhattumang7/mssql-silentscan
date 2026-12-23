using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class MultiColumnJoinCalculators
{
    public static bool SelectsMultiColumnEquality(IReadOnlyList<JoinColPredicate> predicates)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        if (predicates.Any(p => p.Operator != ComparisonOperator.Equal))
        {
            return false;
        }

        var left = predicates.Select(p => p.LeftCol).Distinct().Count();
        var right = predicates.Select(p => p.RightCol).Distinct().Count();
        return left == right && left > 1;
    }

    public static double EqualsSelectivity(double leftDistinct, double rightDistinct, IReadOnlyList<double> conjunctSelectivities)
    {
        ArgumentNullException.ThrowIfNull(conjunctSelectivities);
        var selectivity = leftDistinct > 0.0 || rightDistinct > 0.0
            ? EngineHistogramJoinWalk.Clamp(1.0 / Math.Max(leftDistinct, rightDistinct))
            : 0.0;
        foreach (var conjunct in conjunctSelectivities)
        {
            selectivity = Math.Min(selectivity, conjunct);
        }

        return selectivity;
    }
}
