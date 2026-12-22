namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ConstraintProperty
{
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
