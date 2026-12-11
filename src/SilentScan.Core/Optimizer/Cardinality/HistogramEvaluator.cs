using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Optimizer.Cardinality;

public enum ComparisonOperator
{
    Equal,
    NotEqual,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,
}

public static class HistogramEvaluator
{
    public static CatalogStatisticsInfo? FindLeadingColumnStatistics(CatalogTable table, string columnName)
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.EffectiveStatistics
            .Where(s => s.FilterDefinition is null
                && s.KeyColumns.Count > 0
                && string.Equals(s.KeyColumns[0], columnName, StringComparison.OrdinalIgnoreCase)
                && s.HistogramSteps.Count > 0)
            .OrderByDescending(s => s.Properties?.Rows ?? 0)
            .FirstOrDefault();
    }

    public static bool IsValueInHistogramRange(CatalogStatisticsInfo stat, object? value)
    {
        ArgumentNullException.ThrowIfNull(stat);
        if (value is null)
        {
            return false;
        }

        var nonNullSteps = stat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        if (nonNullSteps.Count == 0)
        {
            return false;
        }

        return CompareKeys(value, nonNullSteps[0].RangeHighKey) >= 0
            && CompareKeys(value, nonNullSteps[^1].RangeHighKey) <= 0;
    }

    public static bool TryFindMatchingFilteredStatistics(
        CatalogTable table,
        IReadOnlyList<IFilterPredicate> queryConjuncts,
        CardinalityModelOptions options,
        out CatalogStatisticsInfo? matchedStat,
        out List<IFilterPredicate> remainingConjuncts)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(queryConjuncts);
        ArgumentNullException.ThrowIfNull(options);

        matchedStat = null;
        remainingConjuncts = [];

        CatalogStatisticsInfo? bestStat = null;
        List<IFilterPredicate>? bestRemaining = null;
        var bestHasRemainingOnKey = false;
        var bestRows = double.MaxValue;
        var bestMatchedCount = -1;

        foreach (var stat in table.EffectiveStatistics)
        {
            if (string.IsNullOrWhiteSpace(stat.FilterDefinition)
                || stat.HistogramSteps.Count == 0
                || stat.KeyColumns.Count == 0)
            {
                continue;
            }

            if (!FilterPredicateSubsumption.TryMatchFilteredStatistics(queryConjuncts, stat.FilterDefinition, table, out var remaining))
            {
                continue;
            }

            var hasRemainingOnKey = remaining.Any(r => PredicateTargetsColumn(r, stat.KeyColumns[0]));
            if (!hasRemainingOnKey && remaining.Count > 0)
            {
                continue;
            }

            var statRows = TotalHistogramRows(stat, table.RowCount ?? 1.0);
            var matchedCount = queryConjuncts.Count - remaining.Count;
            if (bestStat is null
                || (hasRemainingOnKey && !bestHasRemainingOnKey)
                || (hasRemainingOnKey == bestHasRemainingOnKey
                    && (statRows < bestRows - 1e-6
                        || (Math.Abs(statRows - bestRows) <= 1e-6 && matchedCount > bestMatchedCount))))
            {
                bestStat = stat;
                bestRemaining = remaining;
                bestHasRemainingOnKey = hasRemainingOnKey;
                bestRows = statRows;
                bestMatchedCount = matchedCount;
            }
        }

        if (bestStat is null || bestRemaining is null)
        {
            return false;
        }

        matchedStat = bestStat;
        remainingConjuncts = bestRemaining;
        return true;
    }

    private static bool PredicateTargetsColumn(IFilterPredicate predicate, string columnName) => predicate switch
    {
        ColumnComparisonPredicate cmp => string.Equals(cmp.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnBetweenPredicate btw => string.Equals(btw.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnInListPredicate inList => string.Equals(inList.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnNullPredicate nullPred => string.Equals(nullPred.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnLikePredicate likePred => string.Equals(likePred.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    public static double? FindMultiColumnDensity(CatalogTable table, IReadOnlyList<string> columns) =>
        FindMultiColumnDensityWithLead(table, columns)?.Density;

    public static (double Density, string LeadingColumn)? FindMultiColumnDensityWithLead(CatalogTable table, IReadOnlyList<string> columns)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (columns.Count == 0)
        {
            return null;
        }

        foreach (var stat in table.EffectiveStatistics.Where(s => s.FilterDefinition is null))
        {
            var match = FindDensityEntry(stat, columns);
            if (match is not null && match.AllDensity > 0)
            {
                var lead = stat.KeyColumns.Count > 0 ? stat.KeyColumns[0] : match.Columns[0];
                return (match.AllDensity, lead);
            }
        }

        return null;
    }

    private static CatalogDensityVectorEntry? FindDensityEntry(CatalogStatisticsInfo stat, IReadOnlyList<string> columns)
    {
        foreach (var entry in stat.DensityVector)
        {
            if (entry.Columns.Count != columns.Count)
            {
                continue;
            }

            if (ColumnsMatchInAnyOrder(entry.Columns, columns))
            {
                return entry;
            }
        }

        return null;
    }

    private static bool ColumnsMatchInAnyOrder(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        b.All(col => a.Any(existing => string.Equals(existing, col, StringComparison.OrdinalIgnoreCase)));

    public static double TotalHistogramRows(CatalogStatisticsInfo stat, double fallbackTableRows)
    {
        ArgumentNullException.ThrowIfNull(stat);
        var stepSum = stat.HistogramSteps.Sum(s => s.RangeRows + s.EqualRows);
        if (stepSum > 0)
        {
            return stepSum;
        }

        if (stat.Properties?.Rows is long propRows && propRows > 0)
        {
            return propRows;
        }

        return Math.Max(1.0, fallbackTableRows);
    }

    public static double NullRows(CatalogStatisticsInfo stat)
    {
        ArgumentNullException.ThrowIfNull(stat);
        var nullStep = stat.HistogramSteps.FirstOrDefault(s => s.RangeHighKey is null);
        return nullStep?.EqualRows ?? 0.0;
    }

    public static double NullProbability(CatalogStatisticsInfo stat, double tableRows)
    {
        var total = TotalHistogramRows(stat, tableRows);
        return total > 0 ? CardinalityConstants.ClampSelectivity(NullRows(stat) / total) : 0.0;
    }

    public static double DistinctCount(CatalogStatisticsInfo stat, double tableRows) =>
        DistinctCountWithSource(stat, tableRows).Distinct;

    public static (double Distinct, bool FromAllDensity) DistinctCountWithSource(CatalogStatisticsInfo stat, double tableRows)
    {
        ArgumentNullException.ThrowIfNull(stat);
        var total = TotalHistogramRows(stat, tableRows);

        if (stat.KeyColumns.Count > 0)
        {
            var singleColDensity = stat.DensityVector.FirstOrDefault(d =>
                d.Columns.Count == 1
                && string.Equals(d.Columns[0], stat.KeyColumns[0], StringComparison.OrdinalIgnoreCase)
                && d.AllDensity > 0);
            if (singleColDensity is not null)
            {
                return (Math.Clamp(1.0 / singleColDensity.AllDensity, 1.0, Math.Max(1.0, total)), true);
            }
        }

        var sumDistinct = 0.0;
        foreach (var step in stat.HistogramSteps.Where(s => s.RangeHighKey is not null))
        {
            sumDistinct += step.DistinctRangeRows + (step.EqualRows > 0 ? 1.0 : 0.0);
        }

        return (Math.Clamp(sumDistinct, 1.0, Math.Max(1.0, total)), false);
    }

    public static double EvaluateNullCheck(CatalogStatisticsInfo? stat, bool isNotNull, double tableRows)
    {
        if (stat is null || stat.HistogramSteps.Count == 0)
        {
            return isNotNull ? CardinalityConstants.SelectivityNotEqual : CardinalityConstants.SelectivityEqual;
        }

        var nullProb = NullProbability(stat, tableRows);
        return isNotNull ? CardinalityConstants.ClampSelectivity(1.0 - nullProb) : nullProb;
    }

    public static double EvaluateInList(
        CatalogStatisticsInfo stat,
        IReadOnlyList<object?> values,
        double tableRows,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(stat);
        var total = TotalHistogramRows(stat, tableRows);
        var nonNullSteps = stat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        if (nonNullSteps.Count == 0 || total <= 0)
        {
            return 0.0;
        }

        var minKey = nonNullSteps[0].RangeHighKey;
        var maxKey = nonNullSteps[^1].RangeHighKey;
        var seen = new List<object?>();
        var sum = 0.0;
        var anyInRange = false;
        var anyOutOfRange = false;

        foreach (var val in values)
        {
            if (val is null || seen.Any(existing => CompareKeys(existing, val) == 0))
            {
                continue;
            }

            seen.Add(val);
            if (CompareKeys(val, minKey) < 0)
            {
                continue;
            }

            if (CompareKeys(val, maxKey) > 0)
            {
                anyOutOfRange = true;
                continue;
            }

            anyInRange = true;
            sum += EvaluateInRangeEquality(nonNullSteps, val, total);
        }

        if (!anyInRange && anyOutOfRange)
        {
            return EvaluateOutOfRangeEquality(stat, tableRows, total, options);
        }

        return CardinalityConstants.ClampSelectivity(sum);
    }

    private static double EvaluateInRangeEquality(
        List<CatalogHistogramStep> nonNullSteps,
        object value,
        double total)
    {
        foreach (var step in nonNullSteps)
        {
            var cmp = CompareKeys(value, step.RangeHighKey);
            if (cmp == 0)
            {
                return CardinalityConstants.ClampSelectivity(step.EqualRows / total);
            }

            if (cmp < 0)
            {
                var avg = step.AverageRangeRows > 0
                    ? step.AverageRangeRows
                    : (step.DistinctRangeRows > 0 ? step.RangeRows / step.DistinctRangeRows : 0.0);
                return CardinalityConstants.ClampSelectivity(avg / total);
            }
        }

        return 0.0;
    }

    public static double EvaluateEquality(
        CatalogStatisticsInfo stat,
        object? value,
        double tableRows,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(stat);
        if (value is null)
        {
            return 0.0;
        }

        var total = TotalHistogramRows(stat, tableRows);
        var nonNullSteps = stat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        if (nonNullSteps.Count == 0 || total <= 0)
        {
            return 0.0;
        }

        if (CompareKeys(value, nonNullSteps[0].RangeHighKey) < 0)
        {
            return 0.0;
        }

        if (CompareKeys(value, nonNullSteps[^1].RangeHighKey) > 0)
        {
            return EvaluateOutOfRangeEquality(stat, tableRows, total, options);
        }

        foreach (var step in nonNullSteps)
        {
            var cmp = CompareKeys(value, step.RangeHighKey);
            if (cmp == 0)
            {
                return CardinalityConstants.ClampSelectivity(step.EqualRows / total);
            }

            if (cmp < 0)
            {
                var avgRows = step.DistinctRangeRows > 0
                    ? (step.AverageRangeRows > 0.0 ? step.AverageRangeRows : step.RangeRows / step.DistinctRangeRows)
                    : 0.0;
                return CardinalityConstants.ClampSelectivity(avgRows / total);
            }
        }

        return 0.0;
    }

    private static double EvaluateOutOfRangeEquality(
        CatalogStatisticsInfo stat,
        double tableRows,
        double histRows,
        CardinalityModelOptions options)
    {
        if (options.Estimator == CardinalityEstimator.Legacy || options.DisableAscendingKeyLogic)
        {
            return 0.0;
        }

        var modRows = stat.Properties?.ModificationCounter ?? 0;
        if (modRows <= 0)
        {
            return 0.0;
        }

        var effectiveTableRows = tableRows > 0.0 ? tableRows : histRows;
        var estimatedAddedRows = Math.Max(0.0, (modRows + (effectiveTableRows - histRows)) * 0.5);
        if (estimatedAddedRows <= 0.0)
        {
            return 0.0;
        }

        var distinct = DistinctCount(stat, histRows);
        var denom = Math.Max(1.0, histRows + estimatedAddedRows);
        double estRows;
        if (options.EffectiveCompatibilityLevel >= 170 || options.QueryOptimizerHotfixesEnabled)
        {
            var netAdded = Math.Max(1.0, effectiveTableRows - histRows);
            estRows = Math.Min(netAdded / distinct, Math.Sqrt(denom));
        }
        else
        {
            var avgFreq = histRows / distinct;
            var cappedFreq = Math.Min(avgFreq, estimatedAddedRows);
            estRows = Math.Min(cappedFreq, Math.Sqrt(denom));
        }

        return CardinalityConstants.ClampSelectivity(estRows / denom);
    }

    public static double EvaluateRange(
        CatalogStatisticsInfo stat,
        ComparisonOperator op,
        object? value,
        double tableRows,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(stat);
        if (value is null)
        {
            return 0.0;
        }

        return op switch
        {
            ComparisonOperator.Equal => EvaluateEquality(stat, value, tableRows, options),
            ComparisonOperator.NotEqual => EvaluateNotEqual(stat, value, tableRows, options),
            ComparisonOperator.LessThan => EvaluateInterval(stat, null, false, value, false, tableRows, options),
            ComparisonOperator.LessThanOrEqual => EvaluateInterval(stat, null, false, value, true, tableRows, options),
            ComparisonOperator.GreaterThan => EvaluateInterval(stat, value, false, null, false, tableRows, options),
            ComparisonOperator.GreaterThanOrEqual => EvaluateInterval(stat, value, true, null, false, tableRows, options),
            _ => CardinalityConstants.SelectivityUnknown,
        };
    }

    private static double EvaluateNotEqual(
        CatalogStatisticsInfo stat,
        object? value,
        double tableRows,
        CardinalityModelOptions options)
    {
        var nullProb = NullProbability(stat, tableRows);
        var nonNullSteps = stat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        if (nonNullSteps.Count == 0
            || CompareKeys(value, nonNullSteps[0].RangeHighKey) < 0
            || CompareKeys(value, nonNullSteps[^1].RangeHighKey) > 0)
        {
            return CardinalityConstants.ClampSelectivity(1.0 - nullProb);
        }

        var eqProb = EvaluateEquality(stat, value, tableRows, options);
        return CardinalityConstants.ClampSelectivity(1.0 - nullProb - eqProb);
    }

    public static double EvaluateInterval(
        CatalogStatisticsInfo stat,
        object? low,
        bool lowInclusive,
        object? high,
        bool highInclusive,
        double tableRows,
        CardinalityModelOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stat);
        var total = TotalHistogramRows(stat, tableRows);
        var steps = stat.HistogramSteps.Where(s => s.RangeHighKey is not null).ToList();
        if (steps.Count == 0 || total <= 0)
        {
            return 0.0;
        }

        if (low is not null && high is not null)
        {
            var boundCmp = CompareKeys(low, high);
            if (boundCmp > 0 || (boundCmp == 0 && (!lowInclusive || !highInclusive)))
            {
                return 0.0;
            }

            if (boundCmp == 0 && lowInclusive && highInclusive)
            {
                return EvaluateEquality(stat, low, tableRows, options ?? CardinalityModelOptions.New(160));
            }
        }

        if (IsStrictlyOutOfBounds(steps, low, lowInclusive, high, highInclusive))
        {
            return EvaluateOutOfRangeInterval(stat, tableRows, total, isTwoSided: low is not null && high is not null, options);
        }

        var matched = 0.0;
        object? prevKey = null;
        for (var i = 0; i < steps.Count; i++)
        {
            matched += EvaluateStepContribution(steps[i], prevKey, low, lowInclusive, high, highInclusive);
            prevKey = steps[i].RangeHighKey;
        }

        return CardinalityConstants.ClampSelectivity(matched / total);
    }

    private static bool IsStrictlyOutOfBounds(
        List<CatalogHistogramStep> steps,
        object? low,
        bool lowInclusive,
        object? high,
        bool highInclusive)
    {
        var minKey = steps[0].RangeHighKey;
        var maxKey = steps[^1].RangeHighKey;
        if (low is not null)
        {
            var cmpMax = CompareKeys(low, maxKey);
            if (cmpMax > 0 || (cmpMax == 0 && !lowInclusive))
            {
                return true;
            }
        }

        if (high is not null)
        {
            var cmpMin = CompareKeys(high, minKey);
            if (cmpMin < 0 || (cmpMin == 0 && !highInclusive))
            {
                return true;
            }
        }

        return false;
    }

    private static double EvaluateOutOfRangeInterval(
        CatalogStatisticsInfo stat,
        double tableRows,
        double histRows,
        bool isTwoSided,
        CardinalityModelOptions? options)
    {
        if (options is null || options.Estimator == CardinalityEstimator.Legacy || options.DisableAscendingKeyLogic)
        {
            return 0.0;
        }

        var modRows = stat.Properties?.ModificationCounter ?? 0;
        if (modRows <= 0)
        {
            return 0.0;
        }

        var effectiveTableRows = tableRows > 0.0 ? tableRows : histRows;
        var estimatedAddedRows = Math.Max(0.0, (modRows + (effectiveTableRows - histRows)) * 0.5);
        if (estimatedAddedRows <= 0.0)
        {
            return 0.0;
        }

        var denom = Math.Max(1.0, histRows + estimatedAddedRows);
        var factor = isTwoSided
            ? CardinalityConstants.SelectivityGreaterThan * CardinalityConstants.SelectivityGreaterThan
            : CardinalityConstants.SelectivityGreaterThan;
        var estRows = estimatedAddedRows * factor;
        return CardinalityConstants.ClampSelectivity(estRows / denom);
    }

    private static double EvaluateStepContribution(
        CatalogHistogramStep step,
        object? prevKey,
        object? low,
        bool lowInclusive,
        object? high,
        bool highInclusive)
    {
        var currKey = step.RangeHighKey!;
        var contribution = 0.0;

        var currAboveLow = low is null || CompareKeys(currKey, low) > 0;
        var prevBelowHigh = high is null || prevKey is null || CompareKeys(prevKey, high) < 0;

        if (currAboveLow && prevBelowHigh && step.RangeRows > 0)
        {
            var lowStrictInterior = low is not null && prevKey is not null
                && CompareKeys(low, prevKey) > 0 && CompareKeys(low, currKey) < 0;
            var highStrictInterior = high is not null && prevKey is not null
                && CompareKeys(high, prevKey) > 0 && CompareKeys(high, currKey) < 0;
            var sameInteriorPoint = lowStrictInterior && highStrictInterior && CompareKeys(low, high) == 0;
            var interiorEndpoints = sameInteriorPoint
                ? 1
                : (lowStrictInterior ? 1 : 0) + (highStrictInterior ? 1 : 0);
            var includedEndpoints = sameInteriorPoint
                ? (lowInclusive && highInclusive ? 1 : 0)
                : (lowStrictInterior && lowInclusive ? 1 : 0) + (highStrictInterior && highInclusive ? 1 : 0);

            if (interiorEndpoints > 0 && step.DistinctRangeRows <= interiorEndpoints)
            {
                if (includedEndpoints > 0)
                {
                    contribution += Math.Clamp(includedEndpoints * (step.RangeRows / interiorEndpoints), 0.0, step.RangeRows);
                }
            }
            else if (prevKey is not null
                && TryGetExactInteger(prevKey, out var prevInt)
                && TryGetExactInteger(currKey, out var currInt)
                && (low is null || TryGetExactInteger(low, out _))
                && (high is null || TryGetExactInteger(high, out _)))
            {
                var interiorCount = (currInt - prevInt) - 1;
                if (interiorCount > 0)
                {
                    if (interiorEndpoints > 0)
                    {
                        var avgRange = step.AverageRangeRows > 0.0
                            ? step.AverageRangeRows
                            : (step.DistinctRangeRows > 0.0 ? step.RangeRows / step.DistinctRangeRows : 0.0);
                        var endpointContrib = includedEndpoints * avgRange;
                        var remainingPool = Math.Max(0.0, step.RangeRows - interiorEndpoints * avgRange);
                        var openTotalSlots = interiorCount - interiorEndpoints;
                        var openContrib = 0.0;
                        if (openTotalSlots > 0 && remainingPool > 0.0 && !sameInteriorPoint)
                        {
                            var openLow = lowStrictInterior && TryGetExactInteger(low!, out var lowIntVal)
                                ? lowIntVal + 1
                                : prevInt + 1;
                            var openHigh = highStrictInterior && TryGetExactInteger(high!, out var highIntVal)
                                ? highIntVal - 1
                                : currInt - 1;
                            if (openLow <= openHigh)
                            {
                                openContrib = ((double)(openHigh - openLow + 1) / openTotalSlots) * remainingPool;
                            }
                        }

                        contribution += Math.Clamp(endpointContrib + openContrib, 0.0, step.RangeRows);
                    }
                    else
                    {
                        var effLow = prevInt + 1;
                        if (low is not null && TryGetExactInteger(low, out var lowInt))
                        {
                            var minAllowed = lowInclusive ? lowInt : lowInt + 1;
                            if (minAllowed > effLow)
                            {
                                effLow = minAllowed;
                            }
                        }

                        var effHigh = currInt - 1;
                        if (high is not null && TryGetExactInteger(high, out var highInt))
                        {
                            var maxAllowed = highInclusive ? highInt : highInt - 1;
                            if (maxAllowed < effHigh)
                            {
                                effHigh = maxAllowed;
                            }
                        }

                        if (effLow <= effHigh)
                        {
                            var discreteFrac = (double)(effHigh - effLow + 1) / interiorCount;
                            contribution += Math.Clamp(discreteFrac * step.RangeRows, 0.0, step.RangeRows);
                        }
                    }
                }
            }
            else
            {
                var lowFrac = ComputeLowFraction(prevKey, currKey, low);
                var highFrac = ComputeHighFraction(prevKey, currKey, high);
                var spanFrac = Math.Max(0.0, highFrac - lowFrac);

                if (interiorEndpoints > 0)
                {
                    var avgRange = step.AverageRangeRows > 0.0
                        ? step.AverageRangeRows
                        : (step.DistinctRangeRows > 0.0 ? step.RangeRows / step.DistinctRangeRows : 0.0);
                    var endpointContrib = includedEndpoints * avgRange;
                    var remainingPool = Math.Max(0.0, step.RangeRows - interiorEndpoints * avgRange);
                    var openContrib = sameInteriorPoint ? 0.0 : spanFrac * remainingPool;
                    contribution += Math.Clamp(endpointContrib + openContrib, 0.0, step.RangeRows);
                }
                else
                {
                    contribution += Math.Clamp(spanFrac * step.RangeRows, 0.0, step.RangeRows);
                }
            }
        }

        if (IsKeyInBounds(currKey, low, lowInclusive, high, highInclusive))
        {
            contribution += step.EqualRows;
        }

        return contribution;
    }

    private static bool TryGetExactInteger(object value, out long result)
    {
        switch (value)
        {
            case long l:
                result = l;
                return true;
            case int i:
                result = i;
                return true;
            case short s:
                result = s;
                return true;
            case byte b:
                result = b;
                return true;
            case sbyte sb:
                result = sb;
                return true;
            case ushort us:
                result = us;
                return true;
            case uint ui:
                result = ui;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static double ComputeLowFraction(object? prevKey, object currKey, object? low)
    {
        if (low is null || (prevKey is not null && CompareKeys(low, prevKey) <= 0))
        {
            return 0.0;
        }

        if (CompareKeys(low, currKey) >= 0)
        {
            return 1.0;
        }

        return prevKey is null ? 0.5 : InterpolateFraction(low, prevKey, currKey);
    }

    private static double ComputeHighFraction(object? prevKey, object currKey, object? high)
    {
        if (high is null || CompareKeys(high, currKey) >= 0)
        {
            return 1.0;
        }

        if (prevKey is not null && CompareKeys(high, prevKey) <= 0)
        {
            return 0.0;
        }

        return prevKey is null ? 0.5 : InterpolateFraction(high, prevKey, currKey);
    }

    private static bool IsKeyInBounds(
        object key,
        object? low,
        bool lowInclusive,
        object? high,
        bool highInclusive)
    {
        if (low is not null)
        {
            var cmpLow = CompareKeys(key, low);
            if (cmpLow < 0 || (cmpLow == 0 && !lowInclusive))
            {
                return false;
            }
        }

        if (high is not null)
        {
            var cmpHigh = CompareKeys(key, high);
            if (cmpHigh > 0 || (cmpHigh == 0 && !highInclusive))
            {
                return false;
            }
        }

        return true;
    }

    public static double InterpolateFraction(object? value, object? lowKey, object? highKey)
    {
        if (value is null || lowKey is null || highKey is null)
        {
            return 0.5;
        }

        if (IsNumeric(value) && IsNumeric(lowKey) && IsNumeric(highKey))
        {
            var v = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            var lo = Convert.ToDouble(lowKey, CultureInfo.InvariantCulture);
            var hi = Convert.ToDouble(highKey, CultureInfo.InvariantCulture);
            return hi > lo ? Math.Clamp((v - lo) / (hi - lo), 0.0, 1.0) : (v >= lo ? 1.0 : 0.0);
        }

        if (value is DateTime dt && lowKey is DateTime dtLo && highKey is DateTime dtHi)
        {
            var span = (double)(dtHi.Ticks - dtLo.Ticks);
            return span > 0 ? Math.Clamp((dt.Ticks - dtLo.Ticks) / span, 0.0, 1.0) : (dt.Ticks >= dtLo.Ticks ? 1.0 : 0.0);
        }

        if (value is DateTimeOffset dto && lowKey is DateTimeOffset dtoLo && highKey is DateTimeOffset dtoHi)
        {
            var span = (double)(dtoHi.UtcTicks - dtoLo.UtcTicks);
            return span > 0 ? Math.Clamp((dto.UtcTicks - dtoLo.UtcTicks) / span, 0.0, 1.0) : (dto.UtcTicks >= dtoLo.UtcTicks ? 1.0 : 0.0);
        }

        if (value is TimeSpan ts && lowKey is TimeSpan tsLo && highKey is TimeSpan tsHi)
        {
            var span = (double)(tsHi.Ticks - tsLo.Ticks);
            return span > 0 ? Math.Clamp((ts.Ticks - tsLo.Ticks) / span, 0.0, 1.0) : (ts.Ticks >= tsLo.Ticks ? 1.0 : 0.0);
        }

        if (value is string sVal && lowKey is string sLo && highKey is string sHi)
        {
            return InterpolateStringFraction(sVal, sLo, sHi);
        }

        if (value is Guid gVal && lowKey is Guid gLo && highKey is Guid gHi)
        {
            return InterpolateBytesFraction(ToSqlGuidSortBytes(gVal), ToSqlGuidSortBytes(gLo), ToSqlGuidSortBytes(gHi));
        }

        if (value is byte[] bVal && lowKey is byte[] bLo && highKey is byte[] bHi)
        {
            return InterpolateBytesFraction(bVal, bLo, bHi);
        }

        return 0.5;
    }

    private static byte[] ToSqlGuidSortBytes(Guid guid)
    {
        var raw = guid.ToByteArray();
        return
        [
            raw[10], raw[11], raw[12], raw[13], raw[14], raw[15],
            raw[8], raw[9],
            raw[6], raw[7],
            raw[4], raw[5],
            raw[0], raw[1], raw[2], raw[3],
        ];
    }

    private static double InterpolateBytesFraction(byte[] value, byte[] lowKey, byte[] highKey)
    {
        var prefixLen = 0;
        var minLen = Math.Min(Math.Min(value.Length, lowKey.Length), highKey.Length);
        while (prefixLen < minLen && lowKey[prefixLen] == highKey[prefixLen] && value[prefixLen] == lowKey[prefixLen])
        {
            prefixLen++;
        }

        var lo = EncodeBytesSuffix(lowKey, prefixLen);
        var hi = EncodeBytesSuffix(highKey, prefixLen);
        var val = EncodeBytesSuffix(value, prefixLen);
        return hi > lo ? Math.Clamp((val - lo) / (hi - lo), 0.0, 1.0) : (val >= lo ? 1.0 : 0.0);
    }

    private static double EncodeBytesSuffix(byte[] bytes, int start)
    {
        var acc = 0.0;
        var weight = 1.0;
        var limit = Math.Min(bytes.Length, start + 8);
        for (var i = start; i < limit; i++)
        {
            weight /= 256.0;
            acc += bytes[i] * weight;
        }

        return acc;
    }

    private static double InterpolateStringFraction(string value, string lowKey, string highKey)
    {
        var prefixLen = 0;
        var minLen = Math.Min(Math.Min(value.Length, lowKey.Length), highKey.Length);
        while (prefixLen < minLen && char.ToUpperInvariant(lowKey[prefixLen]) == char.ToUpperInvariant(highKey[prefixLen])
               && char.ToUpperInvariant(value[prefixLen]) == char.ToUpperInvariant(lowKey[prefixLen]))
        {
            prefixLen++;
        }

        var (radix, minChar) = DetectStringAlphabet(value, lowKey, highKey, prefixLen);
        var lo = EncodeStringSuffix(lowKey, prefixLen, radix, minChar);
        var hi = EncodeStringSuffix(highKey, prefixLen, radix, minChar);
        var val = EncodeStringSuffix(value, prefixLen, radix, minChar);
        return hi > lo ? Math.Clamp((val - lo) / (hi - lo), 0.0, 1.0) : 0.5;
    }

    private static (double Radix, int MinChar) DetectStringAlphabet(string a, string b, string c, int start)
    {
        var allDigits = true;
        var allLetters = true;
        foreach (var s in new[] { a, b, c })
        {
            var limit = Math.Min(s.Length, start + 8);
            for (var i = start; i < limit; i++)
            {
                var ch = char.ToUpperInvariant(s[i]);
                if (ch is < '0' or > '9')
                {
                    allDigits = false;
                }

                if (ch is < 'A' or > 'Z')
                {
                    allLetters = false;
                }
            }
        }

        if (allDigits)
        {
            return (10.0, '0');
        }

        if (allLetters)
        {
            return (26.0, 'A');
        }

        return (95.0, 32);
    }

    private static double EncodeStringSuffix(string text, int start, double radix, int minChar)
    {
        var acc = 0.0;
        var weight = 1.0;
        var limit = Math.Min(text.Length, start + 8);
        for (var i = start; i < limit; i++)
        {
            weight /= radix;
            var code = Math.Clamp(char.ToUpperInvariant(text[i]) - minChar, 0, (int)radix - 1);
            acc += code * weight;
        }

        return acc;
    }

    public static int CompareKeys(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        if (left is null)
        {
            return -1;
        }

        if (right is null)
        {
            return 1;
        }

        if (left is string ls && right is string rs)
        {
            return string.Compare(ls, rs, StringComparison.OrdinalIgnoreCase);
        }

        if (left is Guid lg && right is Guid rg)
        {
            return new System.Data.SqlTypes.SqlGuid(lg).CompareTo(new System.Data.SqlTypes.SqlGuid(rg));
        }

        if (left is byte[] lb && right is byte[] rb)
        {
            return lb.AsSpan().SequenceCompareTo(rb);
        }

        if (left.GetType() == right.GetType() && left is IComparable comparable)
        {
            return comparable.CompareTo(right);
        }

        if (IsNumeric(left) && IsNumeric(right))
        {
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture)
                .CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
        }

        if (left is DateTime ldt && right is DateTime rdt)
        {
            return ldt.CompareTo(rdt);
        }

        if (left is DateTimeOffset ldto && right is DateTimeOffset rdto)
        {
            return ldto.CompareTo(rdto);
        }

        return string.Compare(
            Convert.ToString(left, CultureInfo.InvariantCulture),
            Convert.ToString(right, CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNumeric(object value) =>
        value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;
}
