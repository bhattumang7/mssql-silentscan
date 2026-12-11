using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public sealed record NormalizedFilterPredicates(
    IReadOnlyList<ScalarOp> Conjuncts,
    bool IsContradiction);

public static class FilterSubsumptionEngine
{
    public static NormalizedFilterPredicates Normalize(
        ScalarOp predicate,
        ConstraintProperty? existingConstraints = null,
        ColRefEquivalenceClasses? equivalences = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        var prop = ConstraintProperty.ExtractFromScalar(predicate, equivalences);
        if (existingConstraints is not null)
        {
            prop = prop.Intersect(existingConstraints);
        }

        if (prop.IsContradiction)
        {
            return new NormalizedFilterPredicates([], IsContradiction: true);
        }

        var rawConjuncts = new List<ScalarOp>();
        CollectConjuncts(predicate, rawConjuncts);

        var bySingleCol = new Dictionary<ColRefId, List<ScalarOp>>();
        var otherConjuncts = new List<ScalarOp>();
        var seen = new HashSet<ScalarOp>();

        foreach (var conj in rawConjuncts)
        {
            if (!seen.Add(conj))
            {
                continue;
            }

            if (TryGetSingleColumn(conj, out var colRef))
            {
                if (!bySingleCol.TryGetValue(colRef, out var list))
                {
                    list = [];
                    bySingleCol[colRef] = list;
                }

                list.Add(conj);
            }
            else
            {
                otherConjuncts.Add(conj);
            }
        }

        var simplified = new List<ScalarOp>(otherConjuncts.Count + bySingleCol.Count * 2);
        foreach (var (colRef, colPreds) in bySingleCol)
        {
            simplified.AddRange(SubsumeSingleColumnConjuncts(colRef, colPreds));
        }

        simplified.AddRange(otherConjuncts);
        return new NormalizedFilterPredicates(simplified, IsContradiction: false);
    }

    private static List<ScalarOp> SubsumeSingleColumnConjuncts(ColRefId colRef, List<ScalarOp> preds)
    {
        if (preds.Count <= 1)
        {
            return preds;
        }

        var hasNullRejecting = preds.Any(p => p.IsNullRejecting(colRef));
        var filtered = new List<ScalarOp>(preds.Count);
        foreach (var p in preds)
        {
            if (p is ScaIsNull { IsNotNull: true } && hasNullRejecting && preds.Count > 1)
            {
                continue;
            }

            filtered.Add(p);
        }

        if (filtered.Count <= 1)
        {
            return filtered;
        }

        var equality = filtered.FirstOrDefault(p => p is ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false });
        if (equality is not null)
        {
            var eqDom = ConstraintProperty.ExtractFromScalar(equality);
            var kept = new List<ScalarOp> { equality };
            foreach (var p in filtered)
            {
                if (ReferenceEquals(p, equality))
                {
                    continue;
                }

                var pDom = ConstraintProperty.ExtractFromScalar(p);
                if (pDom.Domains.Count == 0 || !eqDom.Implies(pDom))
                {
                    kept.Add(p);
                }
            }

            return kept;
        }

        var result = new List<ScalarOp>();
        for (var i = 0; i < filtered.Count; i++)
        {
            var cand = filtered[i];
            var candDom = ConstraintProperty.ExtractFromScalar(cand);
            var subsumedByOther = false;
            for (var j = 0; j < filtered.Count; j++)
            {
                if (i == j)
                {
                    continue;
                }

                var otherDom = ConstraintProperty.ExtractFromScalar(filtered[j]);
                if (otherDom.Domains.Count > 0 && candDom.Domains.Count > 0 && otherDom.Implies(candDom))
                {
                    if (!candDom.Implies(otherDom) || j < i)
                    {
                        subsumedByOther = true;
                        break;
                    }
                }
            }

            if (!subsumedByOther)
            {
                result.Add(cand);
            }
        }

        return result;
    }

    private static bool TryGetSingleColumn(ScalarOp op, out ColRefId colRef)
    {
        var used = op.UsedColRefs();
        if (used.Count == 1)
        {
            colRef = used.ToList()[0];
            return true;
        }

        colRef = default;
        return false;
    }

    private static void CollectConjuncts(ScalarOp op, List<ScalarOp> output)
    {
        if (op is ScaLogical { Operator: LogicalBoolOp.And } andOp)
        {
            foreach (var c in andOp.Children)
            {
                CollectConjuncts(c, output);
            }

            return;
        }

        output.Add(op);
    }
}
