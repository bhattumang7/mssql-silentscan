using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ConstraintProperty
{
    public static ConstraintProperty DeriveApply(
        ConstraintProperty outer,
        ConstraintProperty inner,
        JoinKind kind,
        ColRefSet outerColumns,
        ColRefSet innerColumns)
    {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentNullException.ThrowIfNull(inner);

        if (kind == JoinKind.LeftAntiSemi)
        {
            return outer;
        }

        var correlated = inner.RemoveOuter(outerColumns, ColRefEquivalenceClasses.Empty, out var local);
        var columns = outerColumns.Union(innerColumns);
        var classes = CollectEquivalences(correlated, columns, ColRefEquivalenceClasses.Empty);
        var matched = outer.Intersect(local)
            .Intersect(ExtractFromScalar(correlated, columns, classes))
            .PropagateEquivalences(classes);
        return kind switch
        {
            JoinKind.LeftSemi => matched.KeepOnly(outerColumns),
            JoinKind.LeftOuter => matched.Union(innerColumns.ToList().Aggregate(
                outer, (result, column) => result.Constrain(column, ConstraintDomain.NullOnly))),
            _ => matched,
        };
    }

    public ScalarOp RemoveOuter(
        ColRefSet outerColumns,
        ColRefEquivalenceClasses equivalences,
        out ConstraintProperty remaining)
    {
        ArgumentNullException.ThrowIfNull(equivalences);

        var removed = new List<ScalarOp>();
        remaining = this;
        if (IsContradiction)
        {
            return Join(LogicalBoolOp.And, removed);
        }

        foreach (var (column, comparisons) in ComparisonsByClass(equivalences))
        {
            foreach (var comparison in comparisons.Where(c => c.Expr.UsedColRefs().Overlaps(outerColumns)))
            {
                removed.Add(ToComparison(column, comparison));
            }
        }

        var kept = new Dictionary<ColRefId, IReadOnlyList<ConstComparison>>();
        foreach (var (column, comparisons) in _comparisons)
        {
            var local = comparisons.Where(c => !c.Expr.UsedColRefs().Overlaps(outerColumns)).ToList();
            if (local.Count > 0)
            {
                kept[column] = local;
            }
        }

        remaining = new ConstraintProperty(_domains, kept, _notNullColumns, ColRefSet.Empty, false);
        return Join(LogicalBoolOp.And, removed);
    }
}
