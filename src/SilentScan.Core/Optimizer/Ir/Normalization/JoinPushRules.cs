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
        var analysis = JoinPredicateAnalysis.Of(normalizer, expression);
        BoundExpression? toLeft = null;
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
        if (toLeft is null && toRight is null)
        {
            return null;
        }

        return new BoundExpression(join, Filtered(left, toLeft), Filtered(right, toRight), remainder.Residual());
    }

    private static BoundExpression Filtered(BoundExpression input, BoundExpression? predicate) =>
        predicate is null
            ? input
            : new BoundExpression(new SelectOperator(input.Operator.Arena, false, input.Operator.LineNumber), input, predicate);
}
