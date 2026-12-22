using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public static class CheckOptionSearch
{
    public static BoundExpression? Find(BoundExpression tree, TableBinding target)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(target);
        BoundExpression? anchor = null;
        Visit(tree, target, ref anchor);
        return anchor;
    }

    private static bool Visit(BoundExpression node, TableBinding target, ref BoundExpression? anchor)
    {
        var below = false;
        foreach (var child in node.Children)
        {
            if (child?.Operator is RelationalOperator)
            {
                below |= Visit(child, target, ref anchor);
            }
        }

        if (!below)
        {
            return node.Operator is GetOperator get && ReferenceEquals(get.Table, target);
        }

        if (node.Operator.ClassNo == BoundClassCode.ViewAnchor)
        {
            anchor = node;
        }

        return true;
    }
}
