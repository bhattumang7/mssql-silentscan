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

        var equalities = join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var parent = new Dictionary<ColRefId, ColRefId>();
        foreach (var predicate in equalities)
        {
            Union(parent, predicate.LeftCol, predicate.RightCol);
        }

        var residualBound = join.Kind != JoinKind.FullOuter && join.ResidualPredicate is { } residual
            ? EngineAccessHelper.ExtractEqualityBoundColumns(residual, left.Properties.OutputCols.Union(right.Properties.OutputCols))
            : ColRefSet.Empty;
        var pinnedRoots = new HashSet<ColRefId>();
        foreach (var column in parent.Keys.ToList())
        {
            if (IsPointBound(left, column) || IsPointBound(right, column) || residualBound.Contains(column) || FilterBound(left).Contains(column) || FilterBound(right).Contains(column))
            {
                pinnedRoots.Add(Find(parent, column));
            }
        }

        return equalities.Any(p => !pinnedRoots.Contains(Find(parent, p.LeftCol)));
    }

    private static ColRefId Find(Dictionary<ColRefId, ColRefId> parent, ColRefId column)
    {
        if (!parent.TryGetValue(column, out var up))
        {
            parent[column] = column;
            return column;
        }

        return up.Equals(column) ? column : parent[column] = Find(parent, up);
    }

    private static void Union(Dictionary<ColRefId, ColRefId> parent, ColRefId a, ColRefId b)
    {
        var rootA = Find(parent, a);
        var rootB = Find(parent, b);
        if (!rootA.Equals(rootB))
        {
            parent[rootA] = rootB;
        }
    }

    private static ColRefSet FilterBound(EngineGroup group)
    {
        var (_, filter) = EngineAccessHelper.FindBaseGetWithFilter(group);
        return filter is null
            ? ColRefSet.Empty
            : EngineAccessHelper.ExtractEqualityBoundColumns(filter, group.Properties.OutputCols);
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
