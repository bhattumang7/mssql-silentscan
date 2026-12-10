using System.Numerics;

namespace SilentScan.Core.Optimizer.Ir;

public readonly struct ColRefSet : IEquatable<ColRefSet>
{
    private readonly ulong _low;
    private readonly ulong[]? _high;

    private ColRefSet(ulong low, ulong[]? high)
    {
        _low = low;
        _high = NormalizeHigh(high);
    }

    public static ColRefSet Empty => default;

    public bool IsEmpty => _low == 0 && _high is null;

    public int Count
    {
        get
        {
            var count = BitOperations.PopCount(_low);
            if (_high is not null)
            {
                foreach (var word in _high)
                {
                    count += BitOperations.PopCount(word);
                }
            }

            return count;
        }
    }

    public static ColRefSet Singleton(ColRefId id) => Empty.Add(id);

    public static ColRefSet From(IEnumerable<ColRefId> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);

        var set = Empty;
        foreach (var id in ids)
        {
            set = set.Add(id);
        }

        return set;
    }

    public bool Contains(ColRefId id)
    {
        if (id.Value < 0)
        {
            return false;
        }

        if (id.Value < 64)
        {
            return (_low & (1UL << id.Value)) != 0;
        }

        var wordIndex = (id.Value >> 6) - 1;
        if (_high is null || wordIndex >= _high.Length)
        {
            return false;
        }

        return (_high[wordIndex] & (1UL << (id.Value & 63))) != 0;
    }

    public ColRefSet Add(ColRefId id)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(id.Value);

        if (id.Value < 64)
        {
            var nextLow = _low | (1UL << id.Value);
            return nextLow == _low ? this : new ColRefSet(nextLow, _high);
        }

        var wordIndex = (id.Value >> 6) - 1;
        var bit = 1UL << (id.Value & 63);
        if (_high is not null && wordIndex < _high.Length && (_high[wordIndex] & bit) != 0)
        {
            return this;
        }

        var len = Math.Max(_high?.Length ?? 0, wordIndex + 1);
        var nextHigh = new ulong[len];
        if (_high is not null)
        {
            Array.Copy(_high, nextHigh, _high.Length);
        }

        nextHigh[wordIndex] |= bit;
        return new ColRefSet(_low, nextHigh);
    }

    public ColRefSet Remove(ColRefId id)
    {
        if (id.Value < 0)
        {
            return this;
        }

        if (id.Value < 64)
        {
            var nextLow = _low & ~(1UL << id.Value);
            return nextLow == _low ? this : new ColRefSet(nextLow, _high);
        }

        var wordIndex = (id.Value >> 6) - 1;
        var bit = 1UL << (id.Value & 63);
        if (_high is null || wordIndex >= _high.Length || (_high[wordIndex] & bit) == 0)
        {
            return this;
        }

        var nextHigh = new ulong[_high.Length];
        Array.Copy(_high, nextHigh, _high.Length);
        nextHigh[wordIndex] &= ~bit;
        return new ColRefSet(_low, nextHigh);
    }

    public ColRefSet Union(ColRefSet other)
    {
        var low = _low | other._low;
        var len = Math.Max(_high?.Length ?? 0, other._high?.Length ?? 0);
        if (len == 0)
        {
            return new ColRefSet(low, null);
        }

        var high = new ulong[len];
        for (var i = 0; i < len; i++)
        {
            var a = _high is not null && i < _high.Length ? _high[i] : 0UL;
            var b = other._high is not null && i < other._high.Length ? other._high[i] : 0UL;
            high[i] = a | b;
        }

        return new ColRefSet(low, high);
    }

    public ColRefSet Intersect(ColRefSet other)
    {
        var low = _low & other._low;
        var len = Math.Min(_high?.Length ?? 0, other._high?.Length ?? 0);
        if (len == 0)
        {
            return new ColRefSet(low, null);
        }

        var high = new ulong[len];
        for (var i = 0; i < len; i++)
        {
            high[i] = _high![i] & other._high![i];
        }

        return new ColRefSet(low, high);
    }

    public ColRefSet Except(ColRefSet other)
    {
        var low = _low & ~other._low;
        if (_high is null)
        {
            return new ColRefSet(low, null);
        }

        var high = new ulong[_high.Length];
        for (var i = 0; i < _high.Length; i++)
        {
            var b = other._high is not null && i < other._high.Length ? other._high[i] : 0UL;
            high[i] = _high[i] & ~b;
        }

        return new ColRefSet(low, high);
    }

    public bool IsSubsetOf(ColRefSet other)
    {
        if ((_low & ~other._low) != 0)
        {
            return false;
        }

        if (_high is null)
        {
            return true;
        }

        for (var i = 0; i < _high.Length; i++)
        {
            var b = other._high is not null && i < other._high.Length ? other._high[i] : 0UL;
            if ((_high[i] & ~b) != 0)
            {
                return false;
            }
        }

        return true;
    }

    public bool Overlaps(ColRefSet other)
    {
        if ((_low & other._low) != 0)
        {
            return true;
        }

        var len = Math.Min(_high?.Length ?? 0, other._high?.Length ?? 0);
        for (var i = 0; i < len; i++)
        {
            if ((_high![i] & other._high![i]) != 0)
            {
                return true;
            }
        }

        return false;
    }

    public List<ColRefId> ToList()
    {
        var result = new List<ColRefId>(Count);
        AppendBits(_low, 0, result);
        if (_high is not null)
        {
            for (var i = 0; i < _high.Length; i++)
            {
                AppendBits(_high[i], (i + 1) * 64, result);
            }
        }

        return result;
    }

    private static void AppendBits(ulong word, int baseOffset, List<ColRefId> output)
    {
        while (word != 0)
        {
            var bit = BitOperations.TrailingZeroCount(word);
            output.Add(new ColRefId(baseOffset + bit));
            word &= word - 1;
        }
    }

    private static ulong[]? NormalizeHigh(ulong[]? high)
    {
        if (high is null || high.Length == 0)
        {
            return null;
        }

        var lastNonZero = high.Length - 1;
        while (lastNonZero >= 0 && high[lastNonZero] == 0)
        {
            lastNonZero--;
        }

        if (lastNonZero < 0)
        {
            return null;
        }

        if (lastNonZero == high.Length - 1)
        {
            return high;
        }

        var trimmed = new ulong[lastNonZero + 1];
        Array.Copy(high, trimmed, lastNonZero + 1);
        return trimmed;
    }

    public bool Equals(ColRefSet other)
    {
        if (_low != other._low)
        {
            return false;
        }

        if (_high is null && other._high is null)
        {
            return true;
        }

        if (_high is null || other._high is null || _high.Length != other._high.Length)
        {
            return false;
        }

        for (var i = 0; i < _high.Length; i++)
        {
            if (_high[i] != other._high[i])
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is ColRefSet other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(_low);
        if (_high is not null)
        {
            foreach (var word in _high)
            {
                hash.Add(word);
            }
        }

        return hash.ToHashCode();
    }

    public static bool operator ==(ColRefSet left, ColRefSet right) => left.Equals(right);

    public static bool operator !=(ColRefSet left, ColRefSet right) => !left.Equals(right);
}
