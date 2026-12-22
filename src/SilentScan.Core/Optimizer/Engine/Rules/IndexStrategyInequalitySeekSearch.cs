using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyInequalityQuery(
    IndexStrategyContext Context,
    IReadOnlyList<IndexStrategyPredicateInfo> Predicates,
    IReadOnlyList<int>? SelectivityOrder,
    int PartitionColumn,
    bool SeekMarksRequired,
    ColRefSet OtherColumns,
    bool SkipsMarkedConjuncts,
    IReadOnlySet<int> Excluded,
    IReadOnlySet<int> RedundantNotNullConjuncts);

public static class IndexStrategyInequalitySeekSearch
{
    private const int LowerBoundKind = 3;
    private const int UpperBoundKind = 4;
    private const int BothBoundsKind = 9;

    public static IndexStrategyInequalityResult Find(IndexStrategyInequalityQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var added = new SortedSet<int>();
        var lower = false;
        var upper = false;
        var kind = 0;
        var specification = false;
        var order = query.SelectivityOrder;
        for (var i = 0; i < query.Predicates.Count; i++)
        {
            var conjunct = order is null ? i : (i < order.Count ? order[i] : 0);
            if (query.Excluded.Contains(conjunct))
            {
                continue;
            }

            var info = query.Predicates[conjunct];
            if (info.Kind is not (LowerBoundKind or UpperBoundKind or BothBoundsKind)
                || Skips(query, info, conjunct)
                || IndexStrategyIndexBuilder.SkipsBound(query.SeekMarksRequired, info, lower, upper))
            {
                continue;
            }

            added.Add(conjunct);
            specification |= (info.Marks & IndexStrategyPredicateInfo.ReferencesSeekSpecification) != 0;
            kind = IndexStrategyIndexBuilder.NextRangeKind(kind, info.Marks, lower || upper);
            lower |= info.Kind is LowerBoundKind or BothBoundsKind;
            upper |= info.Kind is UpperBoundKind or BothBoundsKind;
        }

        return new IndexStrategyInequalityResult(new IndexStrategyInequalitySeeks(added, kind), specification);
    }

    private static bool Skips(IndexStrategyInequalityQuery query, IndexStrategyPredicateInfo info, int conjunct) =>
        query.SkipsMarkedConjuncts && (info.Marks & IndexStrategyPredicateInfo.SkipsOtherColumnSet) != 0
        || info.Column != query.PartitionColumn
        || query.RedundantNotNullConjuncts.Contains(conjunct)
        || IndexStrategyIndexBuilder.SkipsOtherColumn(query.Context, query.OtherColumns, info);
}
