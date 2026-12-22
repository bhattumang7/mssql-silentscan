namespace SilentScan.Core.Optimizer.Ir;

public sealed class ColRefEquivalenceClasses
{
    public static readonly ColRefEquivalenceClasses Empty = new([]);

    private readonly List<ColRefSet> _classes;

    private ColRefEquivalenceClasses(List<ColRefSet> classes)
    {
        _classes = classes;
    }

    public IReadOnlyList<ColRefSet> Classes => _classes;

    public ColRefEquivalenceClasses AddEquality(ColRefId left, ColRefId right)
    {
        if (left == right)
        {
            return this;
        }

        var next = new List<ColRefSet>(_classes.Count + 1);
        var combined = ColRefSet.Singleton(left).Add(right);

        foreach (var eqClass in _classes)
        {
            if (eqClass.Contains(left) || eqClass.Contains(right))
            {
                combined = combined.Union(eqClass);
            }
            else
            {
                next.Add(eqClass);
            }
        }

        next.Add(combined);
        return new ColRefEquivalenceClasses(next);
    }

    public ColRefEquivalenceClasses AddParentEquivalences(
        IReadOnlyList<ColRefId> childColumns,
        IReadOnlyList<ColRefId> parentColumns)
    {
        ArgumentNullException.ThrowIfNull(childColumns);
        ArgumentNullException.ThrowIfNull(parentColumns);

        var firstPosition = new Dictionary<ColRefId, int>();
        var result = this;
        for (var i = 0; i < childColumns.Count; i++)
        {
            if (!firstPosition.TryAdd(childColumns[i], i))
            {
                result = result.AddEquality(parentColumns[firstPosition[childColumns[i]]], parentColumns[i]);
            }
        }

        return result;
    }

    public ColRefEquivalenceClasses Merge(ColRefEquivalenceClasses other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (other._classes.Count == 0)
        {
            return this;
        }

        if (_classes.Count == 0)
        {
            return other;
        }

        var current = this;
        foreach (var eqClass in other._classes)
        {
            var members = eqClass.ToList();
            for (var i = 1; i < members.Count; i++)
            {
                current = current.AddEquality(members[0], members[i]);
            }
        }

        return current;
    }

    public bool AreEquivalent(ColRefId left, ColRefId right)
    {
        if (left == right)
        {
            return true;
        }

        return _classes.Where(eqClass => eqClass.Contains(left)).Take(1).Any(eqClass => eqClass.Contains(right));
    }

    public ColRefSet GetClass(ColRefId id)
    {
        return _classes.Where(eqClass => eqClass.Contains(id)).DefaultIfEmpty(ColRefSet.Singleton(id)).First();
    }
}
