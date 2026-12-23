using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed partial class WalkHistogram
{
    private const long SmallStatisticsRows = 500;
    private const double RepeatedValueAverage = 1.1;
    private const int UniqueColumnHotfixLevel = 140;
    private const double DaysBeforeFirstHistogramDay = 693595.0;
    private const double LastDayBound = 2958464.0;
    private static readonly DateTime FirstHistogramDay = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    public static CatalogStatisticsInfo? ForUniqueColumn(
        CatalogTable table,
        string columnName,
        CatalogStatisticsInfo? stat,
        double cardinality,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);
        if (stat is not { Properties: { Rows: { } rows, RowsSampled: { } rowsSampled } }
            || !string.IsNullOrWhiteSpace(stat.FilterDefinition)
            || !IsDistinctColumn(table, columnName)
            || (rowsSampled >= rows && !(JoinCardinalityEstimator.AscendingKeyDelta(stat, cardinality) > 0.0)))
        {
            return stat;
        }

        var type = table.Columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase))?.Type;
        var keyed = stat.HistogramSteps.Where(step => step.RangeHighKey is not null).ToList();
        if (type is null || keyed.Count == 0)
        {
            return stat;
        }

        var hotfixed = options.QueryOptimizerHotfixesEnabled || options.EffectiveCompatibilityLevel >= UniqueColumnHotfixLevel;
        var repeated = keyed.Any(step => step.RangeRows > 0.0 && Math.Max(1.0, step.AverageRangeRows) >= RepeatedValueAverage);
        if (hotfixed && ((rows > SmallStatisticsRows && !repeated) || type.Category == SqlTypeCategory.UniqueIdentifier))
        {
            return stat;
        }

        var nullRows = stat.HistogramSteps.Where(step => step.RangeHighKey is null).Sum(step => step.EqualRows);
        var total = stat.HistogramSteps.Sum(step => step.RangeRows + step.EqualRows);
        var remaining = cardinality;
        var steps = new List<CatalogHistogramStep>();
        if (nullRows > 0.0)
        {
            if (remaining < 2.0)
            {
                return stat;
            }

            steps.Add(new CatalogHistogramStep(null, null, 0.0, 1.0, 0.0, 1.0));
            remaining = EngineHistogramJoinWalk.Clamp(remaining - 1.0);
            total = EngineHistogramJoinWalk.Clamp(total - 1.0);
        }

        steps.Add(new CatalogHistogramStep(keyed[0].RangeHighKey, keyed[0].RangeHighKeyText, 0.0, 1.0, 0.0, 1.0));
        remaining = EngineHistogramJoinWalk.Clamp(remaining - 1.0);
        total = EngineHistogramJoinWalk.Clamp(total - 1.0);
        if (remaining > 0.0)
        {
            if (UniqueColumnMaximum(type, keyed, remaining, total) is not { } maximum)
            {
                return stat;
            }

            var below = Math.Max(0.0, remaining - 1.0);
            steps.Add(new CatalogHistogramStep(maximum, ReferenceEquals(maximum, keyed[^1].RangeHighKey) ? keyed[^1].RangeHighKeyText : null, below, remaining - below, below, 1.0));
        }

        return stat with { HistogramStepsRaw = steps, UniqueColumnRebuild = true };
    }

    private static bool IsDistinctColumn(CatalogTable table, string columnName) =>
        table.Indexes.Any(index =>
            index.IsUnique && !index.IsFiltered && !index.IsDisabled
            && index.KeyColumns.Count == 1
            && string.Equals(index.KeyColumns[0], columnName, StringComparison.OrdinalIgnoreCase));

    private static object? UniqueColumnMaximum(SqlType type, List<CatalogHistogramStep> keyed, double remaining, double total)
    {
        var last = keyed[^1].RangeHighKey!;
        if (!IsDiscreteType(type) || remaining < total)
        {
            return keyed.Count == 1 ? null : last;
        }

        var minimum = keyed[0].RangeHighKey!;
        if (type.Category == SqlTypeCategory.Date)
        {
            return minimum is DateTime firstDay && last is DateTime lastDay ? UniqueDateMaximum(firstDay, lastDay, remaining, total) : null;
        }

        if (minimum is not (byte or short or int or long or decimal) || last is not (byte or short or int or long or decimal))
        {
            return null;
        }

        var maximum = ExtrapolatedMaximum(Convert.ToDouble(minimum, CultureInfo.InvariantCulture), Convert.ToDouble(last, CultureInfo.InvariantCulture), remaining, total);
        object key = minimum is decimal
            ? (object)Math.Round((decimal)maximum, MidpointRounding.AwayFromZero)
            : Convert.ToInt64(Math.Truncate(maximum));
        return new WalkKey(minimum, 0).CompareTo(new WalkKey(key, 0)) < 0 ? key : null;
    }

    private static double ExtrapolatedMaximum(double low, double high, double remaining, double total)
    {
        var scaled = total > 0.0
            ? EngineHistogramJoinWalk.Clamp(EngineHistogramJoinWalk.Clamp(EngineHistogramJoinWalk.Clamp(remaining / total) * EngineHistogramJoinWalk.Clamp(high - low)) + low)
            : high;
        var counted = EngineHistogramJoinWalk.Clamp(low + remaining);
        return counted > scaled ? counted : scaled;
    }

    private static DateTime? UniqueDateMaximum(DateTime first, DateTime last, double remaining, double total)
    {
        var low = (first - FirstHistogramDay).TotalDays;
        var maximum = ExtrapolatedMaximum(low, (last - FirstHistogramDay).TotalDays, remaining, total);
        if (maximum < -DaysBeforeFirstHistogramDay || maximum >= LastDayBound)
        {
            return null;
        }

        var converted = FirstHistogramDay.AddDays(Math.Truncate(maximum + DaysBeforeFirstHistogramDay) - DaysBeforeFirstHistogramDay);
        return first < converted ? converted : null;
    }
}
