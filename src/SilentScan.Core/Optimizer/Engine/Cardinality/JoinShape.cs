using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record JoinShape(
    IReadOnlyList<IReadOnlySet<ColRefId>> Leaves,
    IReadOnlyList<(ColRefId Left, ColRefId Right)> Equalities)
{
    public JoinCollection? Collection { get; init; }

    public static JoinShape? Of(
        EngineStatsState left,
        EngineStatsState right,
        RelJoin join,
        double rows,
        double leftUnmatched = 0.0,
        double rightUnmatched = 0.0)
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
                .. join.Predicates
                    .Where(p => p.Operator == ComparisonOperator.Equal
                        && JoinCollectionDistinct.Interpolates(left, p.LeftCol)
                        && JoinCollectionDistinct.Interpolates(right, p.RightCol))
                    .Select(static p => (p.LeftCol, p.RightCol)),
            ])
        {
            Collection = HasCollectionEdges(join)
                ? new JoinCollection(left, right, CollectionEdges(join), rows)
                {
                    Kind = join.Kind,
                    LeftUnmatched = leftUnmatched,
                    RightUnmatched = rightUnmatched,
                }
                : null,
        };
    }

    private static EquatableList<JoinColPredicate> CollectionEdges(RelJoin join) =>
        join.Predicates.Any(static p => p.Operator == ComparisonOperator.Equal)
        && join.Predicates.Any(static p => p.Operator != ComparisonOperator.Equal)
            ? EquatableList<JoinColPredicate>.Empty
            : join.Predicates;

    private static bool HasCollectionEdges(RelJoin join) =>
        join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter
        && !join.IsApply
        && join.ResidualPredicate is null
        && join.Predicates.Count > 0
        && join.Predicates.All(static p => !p.IsNullSafeEqual);

    public static IReadOnlySet<ColRefId> EquivalentColumns(EngineStatsState side, ColRefId column)
    {
        var equivalent = new HashSet<ColRefId> { column };
        if (side.JoinShape is not { } shape)
        {
            return equivalent;
        }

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

        return equivalent;
    }

    public static IReadOnlyList<IReadOnlySet<ColRefId>> LeavesOf(EngineStatsState state) =>
        state.JoinShape?.Leaves ?? [state.ColumnStats.Keys.ToHashSet()];
}
