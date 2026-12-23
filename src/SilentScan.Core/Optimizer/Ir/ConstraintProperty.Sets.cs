using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ConstraintProperty
{
    private const int NotEqualMask = LessMask | GreaterMask;

    public bool IsNotNull(ColRefId colRef) => !GetDomain(colRef).AllowsNull;

    public ConstraintProperty AndInList(
        ColRefId colRef,
        IReadOnlyList<ScalarOp> values,
        ColRefTable? colRefs,
        out bool isExact)
    {
        ArgumentNullException.ThrowIfNull(values);

        isExact = false;
        if (values.Any(v => v is not ScaConst))
        {
            return this;
        }

        var constants = values.Cast<ScaConst>().Where(c => !c.IsNull).ToList();
        var collected = constants.Select(c => ColumnValue(colRef, c.Value, colRefs)).ToList();
        var notNull = collected.Count == values.Count;
        ConstraintDomain? intervals = null;
        if (collected.Count == 0)
        {
            intervals = ConstraintDomain.Contradiction;
        }
        else if (!constants.Where((c, i) => !CanExtractExactDomain(colRef, c, collected[i], colRefs)).Any())
        {
            intervals = ConstraintDomain.FromInList(collected, isNot: false);
        }

        if (intervals is not null)
        {
            var distinct = intervals.Intervals.Count;
            isExact = distinct == values.Count || (!notNull && distinct == values.Count - 1);
        }

        return AndInterval(colRef, notNull, intervals);
    }

    private ConstraintProperty AndInterval(ColRefId colRef, bool notNull, ConstraintDomain? intervals)
    {
        if (intervals is null)
        {
            return Constrain(colRef, notNull ? ConstraintDomain.NotNull : ConstraintDomain.Unconstrained);
        }

        return Constrain(colRef, notNull ? intervals : intervals.Union(ConstraintDomain.NullOnly));
    }

    public IReadOnlyList<ScaComp> ExtractConstantComparisons(ColRefEquivalenceClasses equivalences)
    {
        ArgumentNullException.ThrowIfNull(equivalences);

        var result = new List<ScaComp>();
        foreach (var (column, comparisons) in ComparisonsByClass(equivalences))
        {
            foreach (var comparison in comparisons)
            {
                result.Add(ToComparison(column, comparison));
            }
        }

        return result;
    }

    private List<(ColRefId Column, List<ConstComparison> Comparisons)> ComparisonsByClass(ColRefEquivalenceClasses equivalences)
    {
        var result = new List<(ColRefId Column, List<ConstComparison> Comparisons)>();
        foreach (var (column, comparisons) in _comparisons)
        {
            var representative = equivalences.GetClass(column).ToList()[0];
            var index = result.FindIndex(r => r.Column == representative);
            if (index < 0)
            {
                result.Add((representative, []));
                index = result.Count - 1;
            }

            var merged = result[index].Comparisons;
            foreach (var comparison in comparisons)
            {
                var existing = merged.FindIndex(c => c.Expr.Equals(comparison.Expr));
                if (existing < 0)
                {
                    merged.Add(comparison);
                }
                else
                {
                    merged[existing] = merged[existing] with { Mask = merged[existing].Mask & comparison.Mask };
                }
            }
        }

        return result;
    }

    private static ScaComp ToComparison(ColRefId column, ConstComparison comparison) =>
        new(
            MaskOperator(comparison.Mask),
            new ScaColRef(column),
            comparison.Expr,
            comparison.Mask is NullSafeEqualMask or NullSafeNotEqualMask);

    private static ComparisonOperator MaskOperator(int mask) => mask switch
    {
        NullSafeEqualMask => ComparisonOperator.Equal,
        NullSafeNotEqualMask => ComparisonOperator.NotEqual,
        LessMask => ComparisonOperator.LessThan,
        EqualMask => ComparisonOperator.Equal,
        LessMask | EqualMask => ComparisonOperator.LessThanOrEqual,
        GreaterMask => ComparisonOperator.GreaterThan,
        NotEqualMask => ComparisonOperator.NotEqual,
        EqualMask | GreaterMask => ComparisonOperator.GreaterThanOrEqual,
        _ => throw new ArgumentOutOfRangeException(nameof(mask), mask, "Not a comparison mask."),
    };

    private ConstraintDomain ClassDomain(List<ColRefId> members) =>
        members.Aggregate(ConstraintDomain.Unconstrained, (domain, member) => domain.Intersect(GetDomain(member)));

    private static bool HasInterval(ConstraintDomain domain) =>
        domain.Intervals is not [{ Low.IsNegativeInfinity: true, High.IsPositiveInfinity: true }];
}
