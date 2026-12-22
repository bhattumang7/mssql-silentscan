namespace SilentScan.Core.Optimizer.Ir;

public sealed record QualifiedName(EquatableList<string> Parts);

public sealed record CteEntry(QualifiedName Name);

public sealed record CteScope(IReadOnlyList<CteEntry> Entries, CteScope? Parent);

public static class CteNameLookup
{
    private const int MaxScopeLevels = 3;

    public static bool NamesEqual(QualifiedName reference, QualifiedName? candidate, Func<string, string, bool> collationEquals)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(collationEquals);
        if (candidate is null || reference.Parts.Count != candidate.Parts.Count)
        {
            return false;
        }

        for (var i = 0; i < reference.Parts.Count; i++)
        {
            var left = reference.Parts[i];
            var right = candidate.Parts[i];
            if (left.Length == 0)
            {
                if (right.Length != 0)
                {
                    return false;
                }

                continue;
            }

            if (right.Length == 0 || !collationEquals(left, right))
            {
                return false;
            }
        }

        return true;
    }

    public static CteEntry? FindInList(IReadOnlyList<CteEntry> entries, QualifiedName? name, Func<string, string, bool> collationEquals)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (name is null || name.Parts.Count != 1)
        {
            return null;
        }

        foreach (var entry in entries)
        {
            if (NamesEqual(name, entry.Name, collationEquals))
            {
                return entry;
            }
        }

        return null;
    }

    public static CteEntry? Resolve(CteScope scope, IReadOnlyList<CteEntry> queryEntries, QualifiedName? name, Func<string, string, bool> collationEquals)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var level = 1;
        CteScope? current = scope;
        do
        {
            var found = FindInList(current.Entries, name, collationEquals);
            current = current.Parent;
            level++;
            if (found is not null)
            {
                return found;
            }
        }
        while (current is not null && level <= MaxScopeLevels);

        return FindInList(queryEntries, name, collationEquals);
    }
}
