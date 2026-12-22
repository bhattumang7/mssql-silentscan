namespace SilentScan.Core.Optimizer.Ir;

public static class ScalarTreeTypeDerivation
{
    public static bool Derive(BoundExpression node, ScalarDerivation derivation, bool force, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(derivation);
        if (node.Operator.TypeDerived && !force)
        {
            return true;
        }

        for (var index = 0; index < node.Children.Length; index++)
        {
            if (node.Children[index] is { } child && !Derive(child, derivation, raise, true))
            {
                return false;
            }
        }

        return node.Operator.DeriveType(node, derivation, raise);
    }
}
