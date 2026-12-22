using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public static class PredicateRules
{
    public static BoundExpression? NormalizeFilter(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        CheckNormalForm(normalizer, expression.Children[1]!);
        return null;
    }

    public static BoundExpression? NormalizeJoin(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        CheckNormalForm(normalizer, expression.Children[2] ?? throw new NotSupportedException("a join without a predicate"));
        return null;
    }

    private static void CheckNormalForm(Normalizer normalizer, BoundExpression predicate)
    {
        RefuseSingleColumn(normalizer, predicate);
        var disjunction = predicate.Operator is BoundLogical { Kind: BoundLogical.OrKind };
        foreach (var disjunct in disjunction ? predicate.Children.Select(child => child!) : [predicate])
        {
            if (disjunction && PredicateConjuncts.IsTrue(disjunct))
            {
                throw new NotSupportedException("rebuilding a disjunction with a true term");
            }

            var conjuncts = new List<BoundExpression>();
            PredicateConjuncts.Collect(disjunct, conjuncts);
            foreach (var conjunct in conjuncts)
            {
                RefuseSingleColumn(normalizer, conjunct);
                if (conjunct.Operator is BoundLogical { Kind: BoundLogical.OrKind })
                {
                    CheckNormalForm(normalizer, conjunct);
                }
            }
        }
    }

    private static void RefuseSingleColumn(Normalizer normalizer, BoundExpression predicate)
    {
        if (normalizer.UsedColumns(predicate).Count == 1)
        {
            throw new NotSupportedException("interval folding of a single column predicate");
        }
    }

    public static BoundExpression? ContradictedJoin(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        var conjuncts = new List<BoundExpression>();
        PredicateConjuncts.Collect(expression.Children[2] ?? throw new NotSupportedException("a join without a predicate"), conjuncts);
        if (conjuncts.Count < 2)
        {
            return null;
        }

        var seen = ColRefSet.Empty;
        var disjoint = true;
        foreach (var used in conjuncts.Select(normalizer.UsedColumns))
        {
            disjoint &= !seen.Overlaps(used);
            seen = seen.Union(used);
        }

        if (disjoint || conjuncts.All(PredicateConjuncts.IsEquality))
        {
            return null;
        }

        for (var input = 0; input < 2; input++)
        {
            if (normalizer.HasConstraintFacts(expression.Children[input]!))
            {
                throw new NotSupportedException("adding a predicate to a constraint property");
            }
        }

        return null;
    }

    public static BoundExpression? RemoveTrueFilter(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return PredicateConjuncts.IsTrue(expression.Children[1]!) ? expression.Children[0] : null;
    }

    public static BoundExpression? SplitFilter(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        return normalizer.SourceMarkOf(expression.Children[0]!) is null
            ? null
            : throw new NotSupportedException("splitting a filter over a marked source");
    }

    public static BoundExpression? CollapseFilters(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        var own = normalizer.SourceMarkOf(expression);
        var inner = normalizer.SourceMarkOf(expression.Children[0]!);
        return (own is null) != (inner is null)
            ? null
            : throw new NotSupportedException("collapsing two filters into one");
    }
}
