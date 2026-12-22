using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Cardinality;

public sealed record DensityMatch(double Value, int SetIndex, IReadOnlyList<int> Positions);

public sealed class DensityGroup
{
    private const double MissingValue = -1.0;

    private const int MatchedFlag = 0x08;

    private const int FirstSkewMode = 1;

    private const int FirstSkewFlag = 0x10;

    private const int SecondSkewMode = 7;

    private const int SecondSkewFlags = 0x30;

    private readonly List<string[]> _columns = [];

    private readonly List<double[]> _values = [];

    private readonly List<int> _lengths = [];

    public DensityGroup(IReadOnlyList<IReadOnlyList<string>> columnSets, IReadOnlyList<IReadOnlyList<double>> valueSets)
    {
        ArgumentNullException.ThrowIfNull(columnSets);
        ArgumentNullException.ThrowIfNull(valueSets);
        for (var i = 0; i < columnSets.Count; i++)
        {
            var columns = columnSets[i].ToArray();
            var values = new double[columns.Length];
            for (var j = 0; j < columns.Length; j++)
            {
                values[j] = valueSets[i][j];
            }

            AddDensity(columns, values, columns.Length);
        }
    }

    public int Count => _lengths.Count;

    public static DensityGroup FromStatistics(CatalogTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var group = new DensityGroup([], []);
        foreach (var statistics in table.EffectiveStatistics)
        {
            if (statistics.FilterDefinition is not null || statistics.DensityVector.Count == 0)
            {
                continue;
            }

            var longest = statistics.DensityVector.MaxBy(entry => entry.Columns.Count)!.Columns.ToArray();
            var values = new double[longest.Length];
            for (var k = 0; k < longest.Length; k++)
            {
                var prefix = longest.Take(k + 1).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var entry = statistics.DensityVector.FirstOrDefault(e => e.Columns.Count == k + 1 && e.Columns.All(prefix.Contains));
                values[k] = entry?.AllDensity ?? MissingValue;
            }

            group.AddDensity(longest, values, longest.Length);
        }

        return group;
    }

    public void AddDensity(string[] columns, double[] values, int length)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(values);
        _columns.Add(columns);
        _values.Add(values);
        _lengths.Add(length);
    }

    public IReadOnlyList<string> ColumnsOf(int set) => _columns[set].Take(_lengths[set]).ToArray();

    public IReadOnlyList<double> ValuesOf(int set) => _values[set].Take(_lengths[set]).ToArray();

    public double? FindDensityByColumn(string column)
    {
        for (var i = 0; i < Count; i++)
        {
            if (SameColumn(_columns[i][0], column))
            {
                return _values[i][0];
            }
        }

        return null;
    }

    public DensityMatch? FindMultiColumnDensity(
        IReadOnlyList<string> columns,
        Func<string, IReadOnlyList<string>?>? equivalenceSetOf = null)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var wanted = columns.Count;
        if (wanted == 0)
        {
            return null;
        }

        var positions = new List<int>(wanted);
        for (var i = 0; i < Count; i++)
        {
            if (wanted > _lengths[i])
            {
                continue;
            }

            positions.Clear();
            foreach (var column in columns)
            {
                var index = FindIndex(i, column, equivalenceSetOf);
                if (index < 0 || index >= wanted)
                {
                    break;
                }

                positions.Add(index);
            }

            if (positions.Count == wanted)
            {
                return new DensityMatch(_values[i][wanted - 1], i, positions);
            }
        }

        return null;
    }

    public (double Density, string LeadingColumn)? FindDensityWithLead(IReadOnlyList<string> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 1)
        {
            return FindDensityByColumn(columns[0]) is { } single && single > 0 ? (single, columns[0]) : null;
        }

        return FindMultiColumnDensity(columns) is { Value: > 0 } match ? (match.Value, _columns[match.SetIndex][0]) : null;
    }

    public int FindLongestPrefix(IReadOnlyList<string>? columns, out IReadOnlyList<double>? values)
    {
        var listLength = columns?.Count ?? 0;
        var best = 0;
        values = null;
        for (var i = 0; i < Count; i++)
        {
            var length = Math.Min(_lengths[i], listLength);
            if (length <= best)
            {
                continue;
            }

            var matched = 0;
            while (matched < length && SameColumn(_columns[i][matched], columns![matched]))
            {
                matched++;
            }

            if (matched > best)
            {
                best = matched;
                values = ValuesOf(i);
            }
        }

        return best;
    }

    public bool IsValid(double rows)
    {
        var bound = Bound(rows);
        for (var i = 0; i < Count; i++)
        {
            for (var j = 0; j < _lengths[i]; j++)
            {
                if (_values[i][j] > bound)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public DensityGroup Copy()
    {
        var copy = new DensityGroup([], []);
        for (var i = 0; i < Count; i++)
        {
            copy.AddDensity(_columns[i][.._lengths[i]], _values[i][.._lengths[i]], _lengths[i]);
        }

        return copy;
    }

    public void Cap(double rows)
    {
        var bound = Bound(rows);
        for (var i = 0; i < Count; i++)
        {
            for (var j = 0; j < _lengths[i]; j++)
            {
                if (_values[i][j] > bound)
                {
                    _values[i][j] = bound;
                }
            }
        }
    }

    public static bool IsSkewedOverMultipleDensity(int mode, IReadOnlyList<byte> flags, int lastIndex)
    {
        ArgumentNullException.ThrowIfNull(flags);
        var skewed = false;
        var index = 0;
        do
        {
            if ((flags[index] & MatchedFlag) == 0)
            {
                break;
            }

            if ((mode == FirstSkewMode && (flags[index] & FirstSkewFlag) != 0)
                || (mode == SecondSkewMode && (flags[index] & SecondSkewFlags) != 0))
            {
                skewed = true;
            }

            index++;
        }
        while (index <= lastIndex);

        return skewed && index == lastIndex + 1;
    }

    private static double Bound(double rows) =>
        CardinalityConstants.MinRowEstimate > rows ? CardinalityConstants.MinRowEstimate : rows;

    private static bool SameColumn(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private int FindIndex(int set, string column, Func<string, IReadOnlyList<string>?>? equivalenceSetOf)
    {
        if (equivalenceSetOf is null)
        {
            return IndexInSet(set, column);
        }

        var members = equivalenceSetOf(column);
        if (members is null)
        {
            return -1;
        }

        foreach (var member in members)
        {
            var index = IndexInSet(set, member);
            if (index >= 0)
            {
                return index;
            }
        }

        return -1;
    }

    private int IndexInSet(int set, string column)
    {
        for (var j = 0; j < _lengths[set]; j++)
        {
            if (SameColumn(_columns[set][j], column))
            {
                return j;
            }
        }

        return -1;
    }
}
