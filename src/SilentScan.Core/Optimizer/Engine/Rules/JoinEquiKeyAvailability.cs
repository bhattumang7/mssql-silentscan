using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public static class JoinEquiKeyAvailability
{
    public static bool HasKeys(RelJoin join, EngineGroup left, EngineGroup right)
    {
        ArgumentNullException.ThrowIfNull(join);
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        return join.Predicates.Any(p =>
            p.Operator == ComparisonOperator.Equal
            && !IsPointBound(left, p.LeftCol)
            && !IsPointBound(right, p.LeftCol)
            && !IsPointBound(left, p.RightCol)
            && !IsPointBound(right, p.RightCol));
    }

    private static bool IsPointBound(EngineGroup group, ColRefId column)
    {
        if (!group.Properties.OutputCols.Contains(column))
        {
            return false;
        }

        var domain = group.Stats.Constraints.GetDomain(column);
        if (domain.AllowsNull || domain.Intervals.Count != 1)
        {
            return false;
        }

        var interval = domain.Intervals[0];
        return !interval.Low.IsNegativeInfinity
            && !interval.High.IsPositiveInfinity
            && interval.Low.IsInclusive
            && interval.High.IsInclusive
            && interval.Low.CompareTo(interval.High) == 0;
    }
}
