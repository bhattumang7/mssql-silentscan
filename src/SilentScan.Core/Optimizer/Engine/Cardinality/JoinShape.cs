using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record AntiSemiFilter(EngineStatsState Exposed, double Rows)
{
    public EngineStatsState? Other { get; init; }

    public JoinColPredicate? Edge { get; init; }
}

internal sealed record FilteredJoin(EngineStatsState Join, double Rows, ColRefSet Local);

internal sealed record JoinShape(
    IReadOnlyList<IReadOnlySet<ColRefId>> Leaves,
    IReadOnlyList<(ColRefId Left, ColRefId Right)> Equalities)
{
    public JoinCollection? Collection { get; init; }

    public AntiSemiFilter? AntiFilter { get; init; }

    public FilteredJoin? Filtered { get; init; }

    public static JoinShape? Of(
        EngineStatsState left,
        EngineStatsState right,
        RelJoin join,
        double rows,
        double leftUnmatched = 0.0,
        double rightUnmatched = 0.0)
    {
        if (join.Kind is JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi)
        {
            var kept = join.Kind == JoinKind.LeftAntiSemi ? left : right;
            var filter = new AntiSemiFilter(kept, rows)
            {
                Other = join.Kind == JoinKind.LeftAntiSemi ? right : left,
                Edge = SingleEdge(join),
            };
            return (kept.JoinShape ?? new JoinShape(LeavesOf(kept), [])) with { AntiFilter = filter };
        }

        if (join.Kind is JoinKind.LeftSemi or JoinKind.RightSemi)
        {
            var exposed = join.Kind == JoinKind.LeftSemi ? left : right;
            return HasCollectionEdges(join)
                ? new JoinShape(LeavesOf(exposed), exposed.JoinShape?.Equalities ?? [])
                {
                    Collection = new JoinCollection(left, right, CollectionEdges(join), rows) { Kind = join.Kind },
                }
                : exposed.JoinShape;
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
            Collection = HasCollectionEdges(join) || HasSpanningResidual(left, right, join)
                ? new JoinCollection(left, right, EdgesOf(join), rows)
                {
                    Kind = join.Kind,
                    LeftUnmatched = leftUnmatched,
                    RightUnmatched = rightUnmatched,
                }
                : null,
        };
    }

    private static JoinColPredicate? SingleEdge(RelJoin join)
    {
        if (join.IsApply || join.ResidualPredicate is not null || join.Predicates.Count != 1)
        {
            return null;
        }

        var predicate = join.Predicates[0];
        return join.Kind == JoinKind.LeftAntiSemi
            ? predicate
            : new JoinColPredicate(predicate.RightCol, predicate.LeftCol, ScalarOp.FlipComparison(predicate.Operator), predicate.IsNullSafeEqual);
    }

    public static EquatableList<JoinColPredicate> EdgesOf(RelJoin join) =>
        join.ResidualPredicate is null ? CollectionEdges(join) : EquatableList<JoinColPredicate>.Empty;

    public static bool HasSpanningResidual(EngineStatsState left, EngineStatsState right, RelJoin join) =>
        join.Kind == JoinKind.Inner
        && !join.IsApply
        && join.ResidualPredicate is { } residual
        && join.Predicates.Any(static p => p.Operator == ComparisonOperator.Equal)
        && join.Predicates.All(static p => !p.IsNullSafeEqual)
        && ScalarOp.FlattenConjuncts(residual).All(conjunct =>
            conjunct is not (ScaComp { Operator: ComparisonOperator.Equal } or ScaLogical { Operator: LogicalBoolOp.Or })
            && conjunct.UsedColRefs().ToList() is var used
            && used.Exists(left.ColumnStats.ContainsKey)
            && used.Exists(right.ColumnStats.ContainsKey));

    private static EquatableList<JoinColPredicate> CollectionEdges(RelJoin join) =>
        join.Predicates.Any(static p => p.Operator == ComparisonOperator.Equal)
        && join.Predicates.Any(static p => p.Operator != ComparisonOperator.Equal)
            ? EquatableList<JoinColPredicate>.Empty
            : join.Predicates;

    private static bool HasCollectionEdges(RelJoin join) =>
        join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter or JoinKind.LeftSemi or JoinKind.RightSemi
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
