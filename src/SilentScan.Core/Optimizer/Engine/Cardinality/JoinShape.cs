using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record JoinShape(
    IReadOnlyList<IReadOnlySet<ColRefId>> Leaves,
    IReadOnlyList<(ColRefId Left, ColRefId Right)> Equalities)
{
    public static JoinShape? Of(EngineStatsState left, EngineStatsState right, RelJoin join)
    {
        if (join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi)
        {
            return left.JoinShape;
        }

        if (join.Kind is JoinKind.RightSemi or JoinKind.RightAntiSemi)
        {
            return right.JoinShape;
        }

        return new JoinShape(
            [.. LeavesOf(left), .. LeavesOf(right)],
            [
                .. left.JoinShape?.Equalities ?? [],
                .. right.JoinShape?.Equalities ?? [],
                .. join.Predicates.Where(static p => p.Operator == ComparisonOperator.Equal).Select(static p => (p.LeftCol, p.RightCol)),
            ]);
    }

    public static int EquivalentLeafCount(EngineStatsState side, ColRefId column)
    {
        if (side.JoinShape is not { } shape)
        {
            return 1;
        }

        var equivalent = new HashSet<ColRefId> { column };
        bool grew;
        do
        {
            grew = false;
            foreach (var (left, right) in shape.Equalities)
            {
                if (equivalent.Contains(left) != equivalent.Contains(right))
                {
                    equivalent.Add(left);
                    equivalent.Add(right);
                    grew = true;
                }
            }
        }
        while (grew);

        return Math.Max(1, shape.Leaves.Count(leaf => leaf.Overlaps(equivalent)));
    }

    private static IReadOnlyList<IReadOnlySet<ColRefId>> LeavesOf(EngineStatsState state) =>
        state.JoinShape?.Leaves ?? [state.ColumnStats.Keys.ToHashSet()];
}
