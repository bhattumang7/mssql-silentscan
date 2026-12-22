using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public static class ImpliedPredicateRules
{
    public static BoundExpression? Apply(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        var conjuncts = new List<BoundExpression>();
        PredicateConjuncts.Collect(expression.Children[2] ?? throw new NotSupportedException("a join without a predicate"), conjuncts);
        var left = expression.Children[0]!;
        var right = expression.Children[1]!;
        var leftColumns = normalizer.OutputColumns(left);
        var rightColumns = normalizer.OutputColumns(right);
        var sides = ((JoinOperator)expression.Operator).JoinType == BoundJoinType.LeftOuter ? 1 : 2;
        foreach (var conjunct in conjuncts.Where(PredicateConjuncts.IsEquality))
        {
            var first = conjunct.Children[0]!;
            var second = conjunct.Children[1]!;
            var firstColumns = normalizer.UsedColumns(first);
            var secondColumns = normalizer.UsedColumns(second);
            BoundExpression[] pair;
            if (firstColumns.IsSubsetOf(leftColumns) && secondColumns.IsSubsetOf(rightColumns))
            {
                pair = [first, second];
            }
            else if (secondColumns.IsSubsetOf(leftColumns) && firstColumns.IsSubsetOf(rightColumns))
            {
                pair = [second, first];
            }
            else
            {
                continue;
            }

            for (var side = 0; side < sides; side++)
            {
                if (pair[side].Operator is IdentifierOperator identifier
                    && identifier.Value.Kind != ValueReferenceKind.Variable
                    && normalizer.HoldsConstantOrBound(side == 0 ? left : right, normalizer.Columns.Of(identifier.Value)))
                {
                    throw new NotSupportedException("building a filter implied by a constraint");
                }
            }
        }

        return null;
    }
}
