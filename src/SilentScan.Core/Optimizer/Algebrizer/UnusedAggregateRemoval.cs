using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class UnusedAggregateRemoval
{
    private const string AggregatePlaceholderName = "agg";

    internal static RelOp Apply(RelOp root, ColRefTable colTable) => Walk(root, aggregateRead: false, colTable);

    private static RelOp Walk(RelOp op, bool aggregateRead, ColRefTable colTable) => op switch
    {
        RelGroupBy gb => Reduce(gb, aggregateRead, colTable) with { Child = Walk(gb.Child, aggregateRead: false, colTable) },
        RelProject proj => proj with
        {
            Child = Walk(proj.Child, aggregateRead || proj.Assignments.Any(a => MayReadAggregate(a.Expression)), colTable),
        },
        RelSelect sel => sel with { Child = Walk(sel.Child, aggregateRead || MayReadAggregate(sel.Predicate), colTable) },
        RelSort sort => sort with { Child = Walk(sort.Child, aggregateRead, colTable) },
        RelTop top => top with { Child = Walk(top.Child, aggregateRead, colTable) },
        RelSequenceProject seq => seq with { Child = Walk(seq.Child, aggregateRead: true, colTable) },
        RelSpool spool => spool with { Child = Walk(spool.Child, aggregateRead, colTable) },
        RelJoin join => WalkJoin(join, aggregateRead || (join.ResidualPredicate is { } residual && MayReadAggregate(residual)), colTable),
        RelUnionAll union => union with
        {
            Left = Walk(union.Left, aggregateRead, colTable),
            Right = Walk(union.Right, aggregateRead, colTable),
        },
        _ => op,
    };

    private static RelJoin WalkJoin(RelJoin join, bool aggregateRead, ColRefTable colTable) => join with
    {
        Left = Walk(join.Left, aggregateRead || join.IsApply, colTable),
        Right = Walk(join.Right, aggregateRead, colTable),
    };

    private static RelGroupBy Reduce(RelGroupBy groupBy, bool aggregateRead, ColRefTable colTable)
    {
        if (aggregateRead || !groupBy.HasAggregateExpressions || groupBy.HasGroupingSets || groupBy.GroupByCols.Count == 0)
        {
            return groupBy;
        }

        var grouping = ColRefSet.From(groupBy.GroupByCols);
        if (groupBy.OutputCols.Any(c => !grouping.Contains(c) && colTable.Get(c).DebugName != AggregatePlaceholderName))
        {
            return groupBy;
        }

        return groupBy with
        {
            OutputCols = EquatableList.From(groupBy.OutputCols.Where(grouping.Contains).ToList()),
            HasAggregateExpressions = false,
            DistinctAggCols = null,
            AggInputCols = null,
            HasMinMaxOrDistinctAggregate = false,
            AllAggregatesInvariantToDuplicates = false,
            HasMinMaxOverStringOrBinary = false,
            Aggregates = null,
        };
    }

    internal static bool MayReadAggregate(ScalarOp op) => op switch
    {
        ScaColRef or ScaConst or ScaParam => false,
        ScaConvert convert => MayReadAggregate(convert.Child),
        ScaCollate collate => MayReadAggregate(collate.Child),
        ScaIsNull isNull => MayReadAggregate(isNull.Child),
        ScaComp comp => MayReadAggregate(comp.Left) || MayReadAggregate(comp.Right),
        ScaArithmetic arithmetic => MayReadAggregate(arithmetic.Left) || MayReadAggregate(arithmetic.Right),
        ScaLogical logical => logical.Children.Any(MayReadAggregate),
        ScaIntrinsic intrinsic => intrinsic.Arguments.Any(MayReadAggregate),
        ScaCase branches => branches.Branches.Any(b => MayReadAggregate(b.When) || MayReadAggregate(b.Then))
            || (branches.Else is not null && MayReadAggregate(branches.Else)),
        ScaInList inList => MayReadAggregate(inList.Column) || inList.Values.Any(MayReadAggregate),
        ScaLike like => MayReadAggregate(like.Column) || MayReadAggregate(like.Pattern),
        ScaBetween between => MayReadAggregate(between.Column) || MayReadAggregate(between.Low) || MayReadAggregate(between.High),
        _ => true,
    };
}
