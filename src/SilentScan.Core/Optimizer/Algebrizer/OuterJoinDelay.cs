using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class OuterJoinDelay
{
    private sealed record DelayedOuterJoin(RelOp Node, RelJoin Join, RelOp Preserved, ColRefSet NullSupplyingCols, List<ScalarOp> Filters);

    public static RelOp Apply(RelOp root, ColRefTable colTable)
    {
        colTable.JoinOrderForced |= HasJoinHint(root);
        return colTable.JoinOrderForced ? root : Visit(root, colTable);
    }

    internal static bool HasJoinHint(RelOp op) => op switch
    {
        RelJoin join => join.Hint != JoinHint.None || join.ReplacedHint != JoinHint.None || HasJoinHint(join.Left) || HasJoinHint(join.Right),
        RelSelect select => HasJoinHint(select.Child),
        RelProject project => HasJoinHint(project.Child),
        RelGroupBy groupBy => HasJoinHint(groupBy.Child),
        RelSort sort => HasJoinHint(sort.Child),
        RelSequenceProject sequence => HasJoinHint(sequence.Child),
        RelTop top => HasJoinHint(top.Child),
        RelSpool spool => HasJoinHint(spool.Child),
        RelUnionAll union => HasJoinHint(union.Left) || HasJoinHint(union.Right),
        _ => false,
    };

    private static RelOp Visit(RelOp op, ColRefTable colTable) => op switch
    {
        RelJoin join when IsClusterJoin(join) => ReorderCluster(join, colTable),
        RelJoin join => join with { Left = Visit(join.Left, colTable), Right = Visit(join.Right, colTable) },
        RelSelect select => select with { Child = Visit(select.Child, colTable) },
        RelProject project => project with { Child = Visit(project.Child, colTable) },
        RelGroupBy groupBy => groupBy with { Child = Visit(groupBy.Child, colTable) },
        RelSort sort => sort with { Child = Visit(sort.Child, colTable) },
        RelSequenceProject sequence => sequence with { Child = Visit(sequence.Child, colTable) },
        RelTop top => top with { Child = Visit(top.Child, colTable) },
        RelSpool spool => spool with { Child = Visit(spool.Child, colTable) },
        RelUnionAll union => union with { Left = Visit(union.Left, colTable), Right = Visit(union.Right, colTable) },
        _ => op,
    };

    private static bool IsClusterJoin(RelJoin join) => join is { Kind: JoinKind.Inner, IsApply: false, IsNullAware: false };

    private static RelOp ReorderCluster(RelJoin root, ColRefTable colTable)
    {
        var delayed = FindDelayed(root, colTable);
        var byNode = new Dictionary<RelOp, DelayedOuterJoin>(ReferenceEqualityComparer.Instance);
        foreach (var entry in delayed)
        {
            byNode[entry.Node] = entry;
        }

        var moved = delayed.Select(entry => entry.Filters.Where(f => f.UsedColRefs().Overlaps(entry.NullSupplyingCols)).ToList()).ToList();
        var result = Rebuild(root, byNode, delayed, moved, colTable);
        for (var i = delayed.Count - 1; i >= 0; i--)
        {
            var outer = delayed[i].Join;
            result = outer.Kind == JoinKind.LeftOuter
                ? outer with { Left = result, Right = Visit(outer.Right, colTable) }
                : outer with { Left = Visit(outer.Left, colTable), Right = result };
            if (moved[i].Count > 0)
            {
                result = new RelSelect(result, Combine(moved[i]));
            }
        }

        return result;
    }

    private static List<DelayedOuterJoin> FindDelayed(RelJoin root, ColRefTable colTable)
    {
        var inputs = new List<RelOp> { root };
        var referenced = new List<ColRefSet>();
        var delayed = new List<DelayedOuterJoin>();
        for (var i = 0; i < inputs.Count; i++)
        {
            while (true)
            {
                if (inputs[i] is RelJoin inner && IsClusterJoin(inner))
                {
                    AddReferences(inner, referenced);
                    inputs.Add(inner.Right);
                    inputs[i] = inner.Left;
                    continue;
                }

                if (Delay(inputs[i], referenced, colTable) is not { } entry)
                {
                    break;
                }

                delayed.Add(entry);
                referenced.AddRange(entry.Filters.Select(f => f.UsedColRefs()));
                referenced.RemoveAll(used => used.Overlaps(entry.NullSupplyingCols));
                inputs[i] = entry.Preserved;
            }
        }

        return delayed;
    }

    private static DelayedOuterJoin? Delay(RelOp input, List<ColRefSet> referenced, ColRefTable colTable)
    {
        var select = input as RelSelect;
        var join = (select?.Child ?? input) as RelJoin;
        if (join is null || !(IsOuterJoin(join) || IsPullableOuterApply(join)))
        {
            return null;
        }

        var leftOuter = join.Kind == JoinKind.LeftOuter;
        var preserved = leftOuter ? join.Left : join.Right;
        var preservedCols = LogicalPropertyDeriver.Derive(preserved, colTable).OutputCols;
        if (!referenced.Exists(used => used.Overlaps(preservedCols)))
        {
            return null;
        }

        List<ScalarOp> filters = select is null ? [] : [.. ScalarOp.FlattenConjuncts(select.Predicate)];
        var nullSupplyingCols = LogicalPropertyDeriver.Derive(leftOuter ? join.Right : join.Left, colTable).OutputCols;
        return new DelayedOuterJoin(input, join, preserved, nullSupplyingCols, filters);
    }

    private static bool IsOuterJoin(RelJoin join) => join is { Kind: JoinKind.LeftOuter or JoinKind.RightOuter, IsApply: false };

    private static bool IsPullableOuterApply(RelJoin join) => join is { Kind: JoinKind.LeftOuter, IsApply: true, ResidualPredicate: null };

    private static void AddReferences(RelJoin join, List<ColRefSet> referenced)
    {
        referenced.AddRange(join.Predicates.Select(p => ColRefSet.Empty.Add(p.LeftCol).Add(p.RightCol)));
        if (join.ResidualPredicate is { } residual)
        {
            referenced.AddRange(ScalarOp.FlattenConjuncts(residual).Select(c => c.UsedColRefs()));
        }
    }

    private static RelOp Rebuild(
        RelOp node,
        Dictionary<RelOp, DelayedOuterJoin> byNode,
        List<DelayedOuterJoin> delayed,
        List<List<ScalarOp>> moved,
        ColRefTable colTable)
    {
        if (byNode.TryGetValue(node, out var entry))
        {
            var preserved = Rebuild(entry.Preserved, byNode, delayed, moved, colTable);
            var kept = entry.Filters.Where(f => !f.UsedColRefs().Overlaps(entry.NullSupplyingCols)).ToList();
            return kept.Count == 0 ? preserved : new RelSelect(preserved, Combine(kept));
        }

        if (node is not RelJoin join || !IsClusterJoin(join))
        {
            return Visit(node, colTable);
        }

        var left = Rebuild(join.Left, byNode, delayed, moved, colTable);
        var right = Rebuild(join.Right, byNode, delayed, moved, colTable);
        var predicates = new List<JoinColPredicate>(join.Predicates.Count);
        foreach (var p in join.Predicates)
        {
            var owner = delayed.FindIndex(d => d.NullSupplyingCols.Contains(p.LeftCol) || d.NullSupplyingCols.Contains(p.RightCol));
            if (owner < 0)
            {
                predicates.Add(p);
            }
            else
            {
                moved[owner].Add(new ScaComp(p.Operator, new ScaColRef(p.LeftCol), new ScaColRef(p.RightCol), p.IsNullSafeEqual));
            }
        }

        var residual = new List<ScalarOp>();
        foreach (var conjunct in join.ResidualPredicate is null ? [] : ScalarOp.FlattenConjuncts(join.ResidualPredicate).ToList())
        {
            var used = conjunct.UsedColRefs();
            var owner = delayed.FindIndex(d => used.Overlaps(d.NullSupplyingCols));
            (owner < 0 ? residual : moved[owner]).Add(conjunct);
        }

        return join with
        {
            Left = left,
            Right = right,
            Predicates = EquatableList.From(predicates),
            ResidualPredicate = residual.Count == 0 ? null : Combine(residual),
        };
    }

    private static ScalarOp Combine(List<ScalarOp> conjuncts) =>
        conjuncts.Count == 1 ? conjuncts[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(conjuncts));
}
