using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class RecompileNullTestFold
{
    public static RelOp Apply(RelOp op, ColRefTable colTable) => op switch
    {
        RelSelect select => Folded(select with { Child = Apply(select.Child, colTable) }, colTable),
        RelProject project => project with { Child = Apply(project.Child, colTable) },
        RelJoin join => join with { Left = Apply(join.Left, colTable), Right = Apply(join.Right, colTable) },
        RelGroupBy group => group with { Child = Apply(group.Child, colTable) },
        RelSort sort => sort with { Child = Apply(sort.Child, colTable) },
        RelSequenceProject sequence => sequence with { Child = Apply(sequence.Child, colTable) },
        RelTop top => top with { Child = Apply(top.Child, colTable) },
        RelUnionAll union => union with { Left = Apply(union.Left, colTable), Right = Apply(union.Right, colTable) },
        RelSpool spool => spool with { Child = Apply(spool.Child, colTable) },
        _ => op,
    };

    private static RelOp Folded(RelSelect select, ColRefTable colTable)
    {
        if (select.Child is not (RelJoin or RelSelect { Child: RelJoin }))
        {
            return select;
        }

        var notNull = LogicalPropertyDeriver.Derive(select.Child, colTable).NotNullCols;
        var conjuncts = ScalarOp.FlattenConjuncts(select.Predicate).ToList();
        var kept = conjuncts
            .Where(conjunct => conjunct is not ScaIsNull { IsNotNull: true, Child: ScaColRef column } || !notNull.Contains(column.ColRef))
            .ToList();
        if (kept.Count == conjuncts.Count)
        {
            return select;
        }

        return kept.Count switch
        {
            0 => select.Child,
            1 => select with { Predicate = kept[0] },
            _ => select with { Predicate = new ScaLogical(LogicalBoolOp.And, EquatableList.From(kept)) },
        };
    }
}
