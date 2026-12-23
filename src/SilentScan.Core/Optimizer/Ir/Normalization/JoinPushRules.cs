using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public static class JoinPushRules
{
    public static BoundExpression? Apply(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        var join = (JoinOperator)expression.Operator;
        var left = expression.Children[0]!;
        var right = expression.Children[1]!;
        var terms = new BoundJoinPredicateTerms(normalizer, join.Arena);
        var analysis = new JoinPredicateAnalysis<BoundExpression>(
            terms,
            normalizer.OutputColumns(left).Union(normalizer.OutputColumns(right)));
        var conjuncts = new List<BoundExpression>();
        PredicateConjuncts.Collect(expression.Children[2] ?? throw new NotSupportedException("a join without a predicate"), conjuncts);
        analysis.Add(conjuncts);
        IReadOnlyList<BoundExpression> toLeft = [];
        switch (join.JoinType)
        {
            case BoundJoinType.Inner:
                toLeft = analysis.Push(normalizer.OutputColumns(left), out analysis);
                break;
            case BoundJoinType.LeftOuter:
                break;
            default:
                throw new NotSupportedException($"pushing the predicate of a {join.JoinType} join");
        }

        var toRight = analysis.Push(normalizer.OutputColumns(right), out var remainder);
        if (toLeft.Count == 0 && toRight.Count == 0)
        {
            return null;
        }

        return new BoundExpression(join, Filtered(terms, left, toLeft), Filtered(terms, right, toRight), terms.Conjunction(remainder.Residual()));
    }

    private static BoundExpression Filtered(BoundJoinPredicateTerms terms, BoundExpression input, IReadOnlyList<BoundExpression> predicates) =>
        predicates.Count == 0
            ? input
            : new BoundExpression(new SelectOperator(input.Operator.Arena, false, input.Operator.LineNumber), input, terms.Conjunction(predicates));
}
