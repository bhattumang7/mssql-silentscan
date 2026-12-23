using System.Globalization;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LegacyJoinDensity
{
    private const double ContainmentLimit = 0.9;
    private const double LeastCard = 1.0;
    private const double MostCard = 1.34078079e154;
    private const int LeftKeyFlag = 0x04;
    private const int RightKeyFlag = 0x08;
    private const int LeftDensityFlag = 0x10;
    private const int RightDensityFlag = 0x20;

    private sealed record Input(List<string[]> Sets, List<double[]> Values, double Card, HashSet<string> Joined, HashSet<string> Constant);

    public static string Key(ColRefId column) => string.Create(CultureInfo.InvariantCulture, $"#{column.Value}");

    public static DensityGroup? Output(
        EngineStatsState left,
        EngineStatsState right,
        RelJoin join,
        IReadOnlyList<double> selectivities,
        (bool Left, bool Right) keyed,
        double outputRows,
        (double LeftColumns, double RightColumns) nullRows,
        double[]? sideKept = null)
    {
        if (join.Kind is not (JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter)
            || join.Predicates.Count == 0
            || join.Predicates.Any(static p => p.Operator != ComparisonOperator.Equal)
            || (join.ResidualPredicate is not null && !QueryNormalizer.IsAlwaysTrueScalar(join.ResidualPredicate))
            || outputRows <= 0.0
            || join.Predicates.Any(p => left.Constraints.IsConstant(p.LeftCol) || right.Constraints.IsConstant(p.RightCol))
            || InputOf(left, join.Predicates.Select(static p => p.LeftCol)) is not { } leftInput
            || InputOf(right, join.Predicates.Select(static p => p.RightCol)) is not { } rightInput
            || LegacyMultiColumnDensity.IsSkewedJoin(left, right, join.Predicates, selectivities))
        {
            return null;
        }

        var histograms = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Math.Min(join.Predicates.Count, selectivities.Count); i++)
        {
            histograms[Key(join.Predicates[i].LeftCol)] = selectivities[i];
            histograms[Key(join.Predicates[i].RightCol)] = selectivities[i];
        }

        var flags = 0;
        var (leftFrequency, leftMatched) = Frequency(leftInput);
        var (rightFrequency, rightMatched) = Frequency(rightInput);
        flags |= leftMatched ? LeftDensityFlag : 0;
        flags |= rightMatched ? RightDensityFlag : 0;
        if (keyed.Left)
        {
            flags = (flags | LeftKeyFlag) & ~LeftDensityFlag;
        }

        if (keyed.Right)
        {
            flags = (flags | RightKeyFlag) & ~RightDensityFlag;
        }

        var leftCard = leftInput.Card;
        var rightCard = rightInput.Card;
        var leftValues = leftCard / leftFrequency;
        var rightValues = rightCard / rightFrequency;
        var sides = (Left: 1.0, Right: 1.0);
        if (rightCard * ContainmentLimit / rightFrequency > leftValues)
        {
            var reduced = leftValues * rightFrequency;
            if (!Filter(rightInput.Sets, rightInput.Values, rightCard, reduced / rightCard, rightInput.Joined, rightInput.Constant, histograms))
            {
                return null;
            }

            sides.Right = Math.Min(1.0, reduced / rightCard);
            rightCard = reduced;
        }
        else if (leftCard * ContainmentLimit / leftFrequency > rightValues)
        {
            var reduced = rightValues * leftFrequency;
            if (!Filter(leftInput.Sets, leftInput.Values, leftCard, reduced / leftCard, leftInput.Joined, leftInput.Constant, histograms))
            {
                return null;
            }

            sides.Left = Math.Min(1.0, reduced / leftCard);
            leftCard = reduced;
        }

        var leftTimes = 1.0;
        if ((flags & RightKeyFlag) == 0)
        {
            leftTimes = Math.Max((flags & RightDensityFlag) != 0 ? rightFrequency : rightCard, LeastCard);
        }

        var rightTimes = 1.0;
        if ((flags & LeftKeyFlag) == 0)
        {
            rightTimes = (flags & LeftDensityFlag) != 0 ? leftFrequency : Math.Max(leftCard, LeastCard);
        }

        var sets = leftInput.Sets.Concat(rightInput.Sets).ToList();
        var values = leftInput.Values.Select(v => Multiplied(v, leftTimes))
            .Concat(rightInput.Values.Select(v => Multiplied(v, rightTimes)))
            .ToList();

        var matchedValues = Math.Min(leftValues, rightValues) * leftFrequency * rightFrequency;
        var kept = Math.Min(1.0, outputRows / Math.Max(matchedValues, LeastCard));
        if (kept < ContainmentLimit
            && !Filter(
                sets,
                values,
                matchedValues,
                kept,
                new HashSet<string>(leftInput.Joined.Concat(rightInput.Joined), StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(leftInput.Constant.Concat(rightInput.Constant), StringComparer.OrdinalIgnoreCase),
                histograms))
        {
            return null;
        }

        AddNullRows(values, 0, leftInput.Sets.Count, outputRows, nullRows.LeftColumns);
        AddNullRows(values, leftInput.Sets.Count, rightInput.Sets.Count, outputRows, nullRows.RightColumns);
        if (sideKept is not null)
        {
            var residual = kept < ContainmentLimit ? kept : 1.0;
            sideKept[0] = sides.Left * residual;
            sideKept[1] = sides.Right * residual;
        }

        return new DensityGroup(sets, values);
    }

    public static DensityGroup? Filtered(
        EngineStatsState input,
        IReadOnlyList<ColRefId> filteredColumns,
        EngineStatsState constantSource,
        Dictionary<string, double> histograms,
        double selectivity)
    {
        if (InputOf(input, filteredColumns) is not { } side || side.Sets.Count == 0)
        {
            return null;
        }

        var constant = new HashSet<string>(side.Constant, StringComparer.OrdinalIgnoreCase);
        constant.UnionWith(constantSource.ColumnStats.Keys.Where(c => constantSource.Constraints.IsConstant(c)).Select(Key));
        return Filter(side.Sets, side.Values, side.Card, selectivity, side.Joined, constant, histograms)
            ? new DensityGroup(side.Sets, side.Values)
            : null;
    }

    private static void AddNullRows(List<double[]> values, int first, int count, double card, double nullRows)
    {
        if (nullRows == 0.0)
        {
            return;
        }

        for (var i = first; i < first + count; i++)
        {
            var set = values[i];
            for (var k = 0; k < set.Length; k++)
            {
                if (set[k] < 0.0)
                {
                    continue;
                }

                var frequency = (card + nullRows) / ((card / set[k]) + 1.0);
                set[k] = Math.Min(frequency > LeastCard ? frequency : LeastCard, MostCard);
            }
        }
    }

    private static double[] Multiplied(double[] values, double times) =>
        [.. values.Select(v => v < 0.0 ? v : v * times)];

    private static Input? InputOf(EngineStatsState stats, IEnumerable<ColRefId> joinColumns)
    {
        if (LegacyMultiColumnDensity.SideOf(stats) is not { } side || side.Rows <= 0.0)
        {
            return null;
        }

        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var constant = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (column, info) in stats.ColumnStats)
        {
            if (stats.LegacyDensities is null && info.ColumnName is { } name)
            {
                keys[name] = Key(column);
            }

            if (stats.Constraints.IsConstant(column))
            {
                constant.Add(Key(column));
            }
        }

        var sets = new List<string[]>(side.Group.Count);
        var values = new List<double[]>(side.Group.Count);
        for (var i = 0; i < side.Group.Count; i++)
        {
            var columns = side.Group.ColumnsOf(i);
            sets.Add(stats.LegacyDensities is null
                ? [.. columns.Select(c => keys.TryGetValue(c, out var key) ? key : "?" + c)]
                : [.. columns]);
            values.Add([.. side.Group.ValuesOf(i)]);
        }

        var joined = new HashSet<string>(joinColumns.Select(Key), StringComparer.OrdinalIgnoreCase);
        return new Input(sets, values, side.Rows, joined, constant);
    }

    private static (double Value, bool Matched) Frequency(Input input)
    {
        var best = double.MaxValue;
        var length = 0;
        for (var i = 0; i < input.Sets.Count; i++)
        {
            var set = input.Sets[i];
            var prefix = 0;
            while (prefix < set.Length && (input.Joined.Contains(set[prefix]) || input.Constant.Contains(set[prefix])))
            {
                prefix++;
            }

            while (prefix > 0 && !input.Joined.Contains(set[prefix - 1]))
            {
                prefix--;
            }

            if (prefix == 0)
            {
                continue;
            }

            var value = input.Values[i][prefix - 1];
            if (value >= 0.0 && (value < best || (value == best && prefix > length)))
            {
                best = value;
                length = prefix;
            }
        }

        var most = Math.Max(input.Card, LeastCard);
        return (best > input.Card ? most : best, length > 0);
    }

    private static bool Filter(
        List<string[]> sets,
        List<double[]> values,
        double card,
        double selectivity,
        HashSet<string> filtered,
        HashSet<string> constant,
        Dictionary<string, double> histograms)
    {
        if (card <= 0.0 || selectivity >= ContainmentLimit)
        {
            var bound = Math.Max(Math.Max(selectivity * card, LeastCard), CardinalityConstants.MinRowEstimate);
            foreach (var set in values)
            {
                for (var k = 0; k < set.Length; k++)
                {
                    set[k] = Math.Min(set[k], bound);
                }
            }

            return true;
        }

        var columns = filtered.ToList();
        for (var i = 0; i < sets.Count; i++)
        {
            if (!LegacyMultiColumnDensity.Rescale(sets[i], values[i], columns, constant, histograms, selectivity, card))
            {
                return false;
            }
        }

        return true;
    }
}
