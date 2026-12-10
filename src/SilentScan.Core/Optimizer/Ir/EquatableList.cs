using System.Collections;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class EquatableList<T> : IReadOnlyList<T>, IEquatable<EquatableList<T>>
{
    public static readonly EquatableList<T> Empty = new([]);

    private readonly T[] _items;
    private readonly int _hashCode;

    public EquatableList(T[] items)
    {
        _items = items;
        var hash = new HashCode();
        for (var i = 0; i < items.Length; i++)
        {
            hash.Add(items[i]);
        }

        _hashCode = hash.ToHashCode();
    }

    public int Count => _items.Length;

    public T this[int index] => _items[index];

    public bool Equals(EquatableList<T>? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null || _items.Length != other._items.Length || _hashCode != other._hashCode)
        {
            return false;
        }

        var comparer = EqualityComparer<T>.Default;
        for (var i = 0; i < _items.Length; i++)
        {
            if (!comparer.Equals(_items[i], other._items[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is EquatableList<T> other && Equals(other);

    public override int GetHashCode() => _hashCode;

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
}

public static class EquatableList
{
    public static EquatableList<T> From<T>(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items is EquatableList<T> existing)
        {
            return existing;
        }

        var array = items.ToArray();
        return array.Length == 0 ? EquatableList<T>.Empty : new EquatableList<T>(array);
    }

    public static EquatableList<T> Of<T>(params T[] items) =>
        items.Length == 0 ? EquatableList<T>.Empty : new EquatableList<T>([.. items]);
}
