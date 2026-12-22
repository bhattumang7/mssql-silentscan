using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public static class ProjectRules
{
    public static BoundExpression? RemoveEmpty(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        var input = expression.Children[0]!;
        return normalizer.OutputColumns(expression) == normalizer.OutputColumns(input) ? input : null;
    }

    public static BoundExpression? Reduce(Normalizer normalizer, BoundExpression expression, ContextProperties context)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(context);
        var defined = Normalizer.DefinedElements(expression);
        var removed = defined
            .Where(element => !context.Required.Contains(normalizer.Columns.Of(((SelectElementOperator)element.Operator).Value)))
            .ToHashSet();
        if (removed.Count == 0)
        {
            return null;
        }

        var input = expression.Children[0]!;
        if (removed.Count == defined.Count)
        {
            return input;
        }

        var list = expression.Children[1]!;
        var kept = list.Children.Where(element => !removed.Contains(element!)).ToArray();
        return new BoundExpression(expression.Operator, input, new BoundExpression(list.Operator, kept));
    }
}
