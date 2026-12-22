namespace SilentScan.Core.Optimizer.Ir;

public abstract class ScalarTreeNode
{
    public bool TypeDerived { get; set; }

    public abstract IReadOnlyList<ScalarTreeNode?> Children { get; }

    public abstract bool DeriveType(bool raise);
}

public static class ScalarTreeTypeDerivation
{
    public static bool Derive(ScalarTreeNode node, bool force, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.TypeDerived && !force)
        {
            return true;
        }

        for (var index = 0; index < node.Children.Count; index++)
        {
            if (node.Children[index] is { } child && !Derive(child, raise, true))
            {
                return false;
            }
        }

        return node.DeriveType(raise);
    }
}
