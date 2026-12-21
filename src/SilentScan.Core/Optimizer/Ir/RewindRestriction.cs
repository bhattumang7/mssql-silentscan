namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct RewindChild(int Kind, bool Restricted);

public static class RewindRestriction
{
    public const int RestrictableKind = 3;

    public static bool Derive(bool resolvedBySelf, bool excludedByMetadata, IReadOnlyList<RewindChild?> children)
    {
        if (resolvedBySelf || excludedByMetadata)
        {
            return false;
        }

        var restricted = true;
        for (var i = 0; i < children.Count && restricted; i++)
        {
            if (children[i] is { Kind: RestrictableKind } child)
            {
                restricted = child.Restricted;
            }
        }

        return restricted;
    }
}
