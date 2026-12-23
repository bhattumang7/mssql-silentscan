using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LegacyUnionAll
{
    private sealed record Input(EngineStatsState Stats, List<ColRefId> Columns);

    private sealed record Set(string[] Columns, double[] Values);

    public static EngineStatsState Apply(
        EngineStatsState union,
        EngineStatsState left,
        EngineStatsState right,
        IReadOnlyList<UnionColumnMap> mappings)
    {
        var inputs = new List<Input>();
        AddInputs(left, mappings.Select(static m => m.LeftCol).ToList(), inputs);
        AddInputs(right, mappings.Select(static m => m.RightCol).ToList(), inputs);
        var outputs = mappings.Select(static m => m.OutputCol).ToList();
        return union.WithColumns(Histograms(union, inputs, outputs)).WithLegacyDensities(Densities(inputs, outputs));
    }

    private static void AddInputs(EngineStatsState stats, List<ColRefId> columns, List<Input> inputs)
    {
        if (stats.UnionInputs is { } union)
        {
            var maps = columns.Select(column => union.Mappings.FirstOrDefault(m => m.OutputCol == column)).ToList();
            if (maps.TrueForAll(static m => m is not null))
            {
                AddInputs(union.Left, maps.Select(static m => m!.LeftCol).ToList(), inputs);
                AddInputs(union.Right, maps.Select(static m => m!.RightCol).ToList(), inputs);
                return;
            }
        }

        inputs.Add(new Input(stats, columns));
    }

    private static List<ColRefStatInfo> Histograms(EngineStatsState union, List<Input> inputs, List<ColRefId> outputs)
    {
        var accumulated = new Dictionary<ColRefId, LegacyHistogramWalk>();
        var accumulatedRows = 0.0;
        foreach (var input in inputs)
        {
            var histograms = new Dictionary<ColRefId, LegacyHistogramWalk>();
            for (var p = 0; p < outputs.Count; p++)
            {
                if (input.Stats.ColumnStats.TryGetValue(input.Columns[p], out var info)
                    && JoinCeCalculator.LegacySide(input.Stats, info) is { } loaded)
                {
                    histograms[outputs[p]] = JoinCeCalculator.ReducedByOtherColumns(input.Stats, info, loaded).Histogram;
                }
            }

            var rows = input.Stats.RowCount;
            if (accumulated.Count == 0)
            {
                foreach (var (output, histogram) in histograms)
                {
                    accumulated[output] = LegacyHistogramWalk.UnionAll(histogram, 0.0, histogram, Scale(histogram.TotalRows, rows));
                }

                accumulatedRows = accumulated.Count == 0 ? 0.0 : rows;
                continue;
            }

            foreach (var output in accumulated.Keys.ToList())
            {
                if (!histograms.TryGetValue(output, out var histogram))
                {
                    accumulated.Remove(output);
                }
                else if (accumulated[output].SharesOrderWith(histogram))
                {
                    accumulated[output] = LegacyHistogramWalk.UnionAll(
                        accumulated[output],
                        Scale(accumulated[output].TotalRows, accumulatedRows),
                        histogram,
                        Scale(histogram.TotalRows, rows));
                }
            }

            accumulatedRows += rows;
        }

        var carried = new List<ColRefStatInfo>(accumulated.Count);
        foreach (var (output, histogram) in accumulated)
        {
            if (union.ColumnStats.TryGetValue(output, out var info))
            {
                carried.Add(info with { LegacyJoined = new LegacyJoinedHistogram(histogram, histogram.TotalRows) });
            }
        }

        return carried;
    }

    private static double Scale(double histogramRows, double targetRows) =>
        targetRows <= 0.0 ? 0.0 : histogramRows / targetRows;

    private static DensityGroup? Densities(List<Input> inputs, List<ColRefId> outputs)
    {
        var groups = new List<List<Set>>(inputs.Count);
        for (var i = 0; i < inputs.Count; i++)
        {
            if (LegacyMultiColumnDensity.SideOf(inputs[i].Stats) is not { } side)
            {
                return null;
            }

            groups.Add(Remapped(inputs[i], side.Group, outputs, i));
        }

        if (groups.Exists(static group => group.Count == 0))
        {
            return null;
        }

        var cards = inputs.Select(static input => input.Stats.RowCount).ToList();
        var total = cards.Sum();
        var sets = new List<string[]>();
        var values = new List<double[]>();
        foreach (var first in groups[0])
        {
            var length = first.Columns.Length;
            var matched = new List<double[]>(groups.Count) { first.Values };
            for (var i = 1; i < groups.Count && length > 0; i++)
            {
                var (prefix, frequencies) = LongestPrefix(groups[i], first.Columns);
                length = Math.Min(length, prefix);
                matched.Add(frequencies);
            }

            if (length == 0)
            {
                continue;
            }

            sets.Add(first.Columns[..length]);
            values.Add(UnionValues(matched, cards, total, length));
        }

        return sets.Count == 0 ? null : new DensityGroup(sets, values);
    }

    private static List<Set> Remapped(Input input, DensityGroup group, List<ColRefId> outputs, int ordinal)
    {
        var mapped = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        for (var p = 0; p < outputs.Count; p++)
        {
            var column = input.Columns[p];
            var name = input.Stats.LegacyDensities is not null
                ? LegacyJoinDensity.Key(column)
                : input.Stats.ColumnStats.TryGetValue(column, out var info) ? info.ColumnName : null;
            if (name is null)
            {
                continue;
            }

            if (!mapped.TryGetValue(name, out var targets))
            {
                targets = [];
                mapped[name] = targets;
            }

            targets.Add(LegacyJoinDensity.Key(outputs[p]));
        }

        var sets = new List<Set>(group.Count);
        for (var i = 0; i < group.Count; i++)
        {
            var columns = group.ColumnsOf(i);
            var frequencies = group.ValuesOf(i).ToArray();
            var prefix = 0;
            while (prefix < columns.Count && mapped.ContainsKey(columns[prefix]))
            {
                prefix++;
            }

            var renamed = columns
                .Select((name, j) => j < prefix && mapped.TryGetValue(name, out var targets)
                    ? targets[0]
                    : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"!{ordinal}!{name}"))
                .ToArray();
            var produced = new List<string[]> { renamed };
            for (var k = 0; k < prefix; k++)
            {
                var count = produced.Count;
                foreach (var other in mapped[columns[k]].Skip(1))
                {
                    for (var n = 0; n < count; n++)
                    {
                        var copy = produced[n].ToArray();
                        copy[k] = other;
                        produced.Add(copy);
                    }
                }
            }

            sets.AddRange(produced.Select(names => new Set(names, frequencies)));
        }

        return sets;
    }

    private static (int Length, double[] Values) LongestPrefix(List<Set> group, string[] columns)
    {
        var best = 0;
        double[] values = [];
        foreach (var set in group)
        {
            var limit = Math.Min(set.Columns.Length, columns.Length);
            var matched = 0;
            while (matched < limit && string.Equals(set.Columns[matched], columns[matched], StringComparison.OrdinalIgnoreCase))
            {
                matched++;
            }

            if (matched > best)
            {
                best = matched;
                values = set.Values;
            }
        }

        return (best, values);
    }

    private static double[] UnionValues(List<double[]> frequencies, List<double> cards, double total, int length)
    {
        var values = new double[length];
        for (var k = 0; k < length; k++)
        {
            var sum = 0.0;
            var largest = 0.0;
            for (var i = 0; i < frequencies.Count; i++)
            {
                var frequency = frequencies[i][k];
                if (frequency != 0.0)
                {
                    var distinct = cards[i] / frequency;
                    sum += distinct;
                    largest = Math.Max(largest, distinct);
                }
            }

            var estimate = (largest + sum) / 2.0;
            var value = estimate == 0.0 ? 1.0 : total / estimate;
            values[k] = k > 0 ? Math.Min(value, values[k - 1]) : value;
        }

        return values;
    }
}
