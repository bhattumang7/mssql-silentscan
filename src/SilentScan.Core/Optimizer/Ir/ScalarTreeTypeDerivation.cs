namespace SilentScan.Core.Optimizer.Ir;

public static class ScalarTreeTypeDerivation
{
    public static bool Derive(BoundExpression node, ScalarDerivation derivation, bool force, bool raise) =>
        Derive(node, derivation, force, raise, out _);

    public static bool Derive(BoundExpression node, ScalarDerivation derivation, bool force, bool raise, out BoundExpression result)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(derivation);
        result = node;
        if (node.Operator.TypeDerived && !force)
        {
            return true;
        }

        for (var index = 0; index < node.Children.Length; index++)
        {
            if (node.Children[index] is { } child)
            {
                if (!Derive(child, derivation, raise, true, out var reduced))
                {
                    return false;
                }

                node.Children[index] = reduced;
            }
        }

        derivation.Consume(node);
        if (!node.Operator.DeriveType(node, derivation, raise))
        {
            return false;
        }

        result = derivation.Reduce(node);
        return true;
    }
}
