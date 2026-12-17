using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Core.Optimizer.Cardinality;

public readonly record struct TopSpecification(long? ConstantTopCount, double? PercentTop, long? OffsetCount, bool IsVariableTop, bool WithTies = false, bool IsNullTop = false, bool IsNullOffset = false);

public static class GroupByAndTopCardinalityEstimator
{
    public static double ProbSampleWithoutReplacement(double populationSize, double groupSize, double sampleSize)
    {
        if (populationSize <= 0.0 || groupSize <= 0.0 || sampleSize <= 0.0)
        {
            return 0.0;
        }

        if (sampleSize <= 1.0 || groupSize <= 1.0)
        {
            return Math.Min(1.0, (groupSize * sampleSize) / populationSize);
        }

        var remainder = populationSize - groupSize - sampleSize;
        if (remainder < 0.0)
        {
            return 1.0;
        }

        double missProb;
        if (remainder < 1.0)
        {
            var stirling = Math.Sqrt(6.283185307179586) * Math.Exp(
                NHLogN(populationSize - sampleSize)
                + NHLogN(sampleSize)
                - NHLogN(populationSize));
            missProb = stirling >= 1.0
                ? Math.Exp(Math.Min(groupSize, sampleSize) * Math.Log(1.0 - Math.Max(groupSize, sampleSize) / populationSize))
                : stirling;
        }
        else
        {
            var logMiss = NHLogN(populationSize - groupSize)
                + NHLogN(populationSize - sampleSize)
                - NHLogN(populationSize)
                - NHLogN(remainder);
            missProb = Math.Exp(Math.Min(0.0, logMiss));
        }

        return CardinalityConstants.ClampSelectivity(1.0 - missProb);
    }

    public static double ScaleDistinctCountForFilter(
        double baseRows,
        double baseDistinct,
        double filteredRows,
        CardinalityEstimator estimator = CardinalityEstimator.New)
    {
        if (baseRows <= 0.0 || baseDistinct <= 0.0 || filteredRows <= 0.0)
        {
            return 0.0;
        }

        if (filteredRows >= baseRows)
        {
            return Math.Min(baseDistinct, filteredRows);
        }

        if (estimator == CardinalityEstimator.Legacy)
        {
            if (baseDistinct <= 1.0)
            {
                return Math.Min(1.0, filteredRows);
            }

            var missProb = Math.Pow(Math.Max(0.0, 1.0 - (1.0 / baseDistinct)), filteredRows);
            var legacyEst = baseDistinct * (1.0 - missProb);
            return Math.Clamp(legacyEst, Math.Min(1.0, filteredRows), Math.Min(baseDistinct, filteredRows));
        }

        var groupSize = baseRows / baseDistinct;
        var factor = ProbSampleWithoutReplacement(baseRows, groupSize, filteredRows);
        var minDistinct = Math.Min(1.0, filteredRows);
        return Math.Clamp(baseDistinct * factor, minDistinct, filteredRows);
    }

    private static double? CardDistinctMunged(
        CatalogStatisticsInfo stat,
        CatalogTable table,
        string column,
        double selectivity,
        double baseRows,
        double baseDistinct)
    {
        var columnType = table.Columns.FirstOrDefault(c => string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase))?.Type;
        var histogram = WalkHistogram.Build(stat, columnType);
        if (histogram is null)
        {
            return null;
        }

        var totalRows = histogram.TotalRows;
        var sampleRows = EngineHistogramJoinWalk.Clamp(totalRows * selectivity);
        var distinct = EngineHistogramJoinWalk.Clamp(
            ProbSampleWithoutReplacement(totalRows, histogram.MinDensity, sampleRows) * histogram.MinDistinct);
        if (histogram.NullRows > 0.0)
        {
            distinct = EngineHistogramJoinWalk.Clamp(
                distinct + EngineHistogramJoinWalk.Clamp(
                    ProbSampleWithoutReplacement(totalRows, histogram.NullDensity, sampleRows) * histogram.NullDistinct));
        }

        foreach (var step in histogram.Steps)
        {
            var groupSize = step.Distinct > 0.0 ? EngineHistogramJoinWalk.Clamp(step.Rows / step.Distinct) : 0.0;
            var term = EngineHistogramJoinWalk.Clamp(
                step.Distinct * ProbSampleWithoutReplacement(totalRows, groupSize, sampleRows));
            distinct = EngineHistogramJoinWalk.Clamp(distinct + term);
        }

        if (histogram.TotalDistinct > 0.0 && distinct <= 0.0)
        {
            return ScaleDistinctCountForFilter(baseRows, baseDistinct, baseRows * selectivity);
        }

        return distinct;
    }

    public static double CardGuessedDistinctCount(double rows, int columnCount)
    {
        if (rows <= 1.0 || columnCount <= 0)
        {
            return Math.Max(0.0, rows);
        }

        var exponent = 1.0 - Math.Pow(0.5, columnCount);
        return Math.Clamp(Math.Pow(rows, exponent), 1.0, rows);
    }

    public static double CombineDistinctCounts(
        double rows,
        IReadOnlyList<double> distinctCounts,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(distinctCounts);
        ArgumentNullException.ThrowIfNull(options);

        if (rows <= 0.0)
        {
            return 0.0;
        }

        if (rows <= 1.0)
        {
            return rows;
        }

        var useBackoff = options.Estimator == CardinalityEstimator.New
            && options.AssumeCorrelatedDistinctValues;

        var ordered = distinctCounts.ToArray();
        if (useBackoff)
        {
            Array.Sort(ordered, (a, b) => b.CompareTo(a));
        }

        var accumulated = 1.0;
        var remaining = rows;
        var maxDistinct = 1.0;
        var exponent = 1.0;

        for (var i = 0; i < ordered.Length; i++)
        {
            var distinct = ordered[i];
            if (distinct <= 0.0)
            {
                return 1.0;
            }

            if (distinct > rows)
            {
                return rows;
            }

            if (distinct > maxDistinct)
            {
                maxDistinct = distinct;
            }

            var groupSize = rows / distinct;
            var factor = ProbSampleWithoutReplacement(rows, groupSize, remaining);
            var effective = Math.Max(1.0, distinct * factor);
            if (useBackoff)
            {
                effective = Math.Pow(effective, exponent);
                exponent *= 0.5;
            }

            accumulated *= effective;
            remaining /= effective;
        }

        return Math.Min(rows, Math.Max(maxDistinct, accumulated));
    }

    public static double EstimateUnionDistinct(
        IReadOnlyList<double> branchDistincts,
        double totalRows,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(branchDistincts);
        ArgumentNullException.ThrowIfNull(options);

        if (totalRows <= 0.0 || branchDistincts.Count == 0)
        {
            return CardinalityConstants.ApplyRowFloor(Math.Max(0.0, totalRows), options.DisableOneRowFloor);
        }

        var sum = 0.0;
        var max = 0.0;
        foreach (var d in branchDistincts)
        {
            var safeD = Math.Max(0.0, d);
            sum += safeD;
            if (safeD > max)
            {
                max = safeD;
            }
        }

        var combined = Math.Clamp((sum + max) * 0.5, max, Math.Max(max, totalRows));
        return CardinalityConstants.ApplyRowFloor(Math.Min(combined, totalRows), options.DisableOneRowFloor);
    }

    public static double EstimateGroupBy(
        CatalogTable table,
        IReadOnlyList<string> groupByColumns,
        double baseRows,
        double filteredRows,
        CardinalityModelOptions options,
        IFilterPredicate? filterPredicate = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(groupByColumns);
        ArgumentNullException.ThrowIfNull(options);

        if (groupByColumns.Count == 0)
        {
            return CardinalityConstants.ApplyRowFloor(1.0, options.DisableOneRowFloor);
        }

        var safeBase = Math.Max(1.0, baseRows);
        var safeFiltered = options.DisableOneRowFloor ? Math.Max(0.0, filteredRows) : Math.Max(1.0, filteredRows);
        if (safeFiltered <= 0.0)
        {
            return 0.0;
        }

        var groupSet = new HashSet<string>(groupByColumns, StringComparer.OrdinalIgnoreCase);
        if (table.Indexes.Any(idx =>
            idx.IsUnique
            && !idx.IsDisabled
            && (!idx.IsFiltered
                || (filterPredicate is not null
                    && FilterPredicateSubsumption.MatchesFilterDefinition(filterPredicate, idx.FilterDefinition, table)))
            && idx.KeyColumns.Count > 0
            && idx.KeyColumns.All(groupSet.Contains)))
        {
            return CardinalityConstants.ApplyRowFloor(safeFiltered, options.DisableOneRowFloor);
        }

        var multiDensity = HistogramEvaluator.FindMultiColumnDensity(table, groupByColumns);
        if (multiDensity is { } density && density > 0)
        {
            var baseDistinct = Math.Clamp(1.0 / density, 1.0, safeBase);
            double? munged = null;
            if (groupByColumns.Count == 1 && safeFiltered < safeBase && options.Estimator == CardinalityEstimator.New
                && HistogramEvaluator.FindLeadingColumnStatistics(table, groupByColumns[0]) is { } leading)
            {
                munged = CardDistinctMunged(leading, table, groupByColumns[0], safeFiltered / safeBase, safeBase, baseDistinct);
            }

            var scaled = munged is { } mungedDistinct
                ? Math.Clamp(mungedDistinct, Math.Min(1.0, safeFiltered), safeFiltered)
                : safeFiltered < safeBase
                    ? ScaleDistinctCountForFilter(safeBase, baseDistinct, safeFiltered, options.Estimator)
                    : Math.Min(baseDistinct, safeFiltered);
            return CardinalityConstants.ApplyRowFloor(scaled, options.DisableOneRowFloor);
        }

        var remainingCols = new HashSet<string>(groupByColumns, StringComparer.OrdinalIgnoreCase);
        var noStatsCount = 0;
        var columnDistincts = new List<double>(groupByColumns.Count);

        while (remainingCols.Count >= 2)
        {
            CatalogDensityVectorEntry? bestEntry = null;
            foreach (var stat in table.EffectiveStatistics)
            {
                if (stat.FilterDefinition is not null)
                {
                    continue;
                }

                foreach (var entry in stat.DensityVector)
                {
                    if (entry.Columns.Count < 2 || entry.AllDensity <= 0.0 || entry.Columns.Count > remainingCols.Count)
                    {
                        continue;
                    }

                    if (!entry.Columns.All(remainingCols.Contains))
                    {
                        continue;
                    }

                    if (bestEntry is null
                        || entry.Columns.Count > bestEntry.Columns.Count
                        || (entry.Columns.Count == bestEntry.Columns.Count && entry.AllDensity < bestEntry.AllDensity))
                    {
                        bestEntry = entry;
                    }
                }
            }

            if (bestEntry is null)
            {
                break;
            }

            var subsetBaseDistinct = Math.Clamp(1.0 / bestEntry.AllDensity, 1.0, safeBase);
            var subsetScaled = safeFiltered < safeBase
                ? ScaleDistinctCountForFilter(safeBase, subsetBaseDistinct, safeFiltered, options.Estimator)
                : Math.Min(subsetBaseDistinct, safeFiltered);
            columnDistincts.Add(Math.Max(1.0, subsetScaled));
            foreach (var col in bestEntry.Columns)
            {
                remainingCols.Remove(col);
            }
        }

        foreach (var col in remainingCols)
        {
            var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, col);
            if (stat is null)
            {
                noStatsCount++;
                if (options.Estimator == CardinalityEstimator.Legacy)
                {
                    var fourthRoot = Math.Pow(safeFiltered, 0.25);
                    var severalColumnGuess = noStatsCount == 1 ? fourthRoot * 1.1 : fourthRoot;
                    var legacyGuess = Math.Clamp(groupByColumns.Count > 1 ? severalColumnGuess : Math.Pow(safeFiltered, 0.5), 1.0, safeFiltered);
                    columnDistincts.Add(Math.Max(1.0, legacyGuess));
                }

                continue;
            }

            var baseColDistinct = HistogramEvaluator.DistinctCount(stat, safeBase);
            var mungedDistinct = safeFiltered < safeBase && options.Estimator == CardinalityEstimator.New
                ? CardDistinctMunged(stat, table, col, safeFiltered / safeBase, safeBase, baseColDistinct)
                : null;
            var scaledCol = mungedDistinct is { } munged
                ? Math.Clamp(munged, Math.Min(1.0, safeFiltered), safeFiltered)
                : safeFiltered < safeBase
                    ? ScaleDistinctCountForFilter(safeBase, baseColDistinct, safeFiltered, options.Estimator)
                    : Math.Min(baseColDistinct, safeFiltered);
            columnDistincts.Add(Math.Max(1.0, scaledCol));
        }

        if (options.Estimator == CardinalityEstimator.New && noStatsCount > 0)
        {
            var guessed = CardGuessedDistinctCount(safeFiltered, noStatsCount);
            if (columnDistincts.Count == 0)
            {
                return CardinalityConstants.ApplyRowFloor(guessed, options.DisableOneRowFloor);
            }

            columnDistincts.Add(Math.Max(1.0, guessed));
        }

        var combined = CombineDistinctCounts(safeFiltered, columnDistincts, options);
        return CardinalityConstants.ApplyRowFloor(combined, options.DisableOneRowFloor);
    }

    public static double EstimateTop(
        double childRows,
        TopSpecification top,
        CardinalityModelOptions options,
        double? orderByDistinctCount = null)
    {
        var (constantTopCount, percentTop, offsetCount, isVariableTop, withTies, isNullTop, isNullOffset) = top;

        ArgumentNullException.ThrowIfNull(options);

        var skip = !isNullOffset && offsetCount is > 0 ? (double)offsetCount.Value : 0.0;
        var available = Math.Max(0.0, childRows - skip);

        double requested;
        if (isVariableTop || isNullTop)
        {
            requested = CardinalityConstants.DefaultTopVariableRows;
        }
        else if (percentTop is { } pct)
        {
            requested = pct > 0.0 ? Math.Max(1.0, (pct / 100.0) * childRows) : 0.0;
        }
        else
        {
            requested = Math.Max(0.0, constantTopCount ?? childRows);
        }

        var estimated = Math.Max(0.0, Math.Min(requested, available));
        if (withTies && options.Estimator == CardinalityEstimator.New && estimated > 0.0 && estimated < available)
        {
            var effectiveDistinct = orderByDistinctCount is > 0.0
                ? orderByDistinctCount.Value
                : Math.Max(1.0, CardGuessedDistinctCount(available, 1));
            var avgGroupSize = Math.Max(1.0, available / effectiveDistinct);
            estimated = Math.Min(available, Math.Ceiling(estimated / avgGroupSize) * avgGroupSize);
        }

        return CardinalityConstants.ApplyRowFloor(estimated, options.DisableOneRowFloor);
    }

    private static double EstimateMultiStatementFunction(CardinalityModelOptions options, double? interleavedActualRows)
    {
        if (options.InterleavedExecutionEnabled && interleavedActualRows is { } actual)
        {
            return CardinalityConstants.ApplyRowFloor(actual, options.DisableOneRowFloor);
        }

        if (options.MstvfRowOverride is { } overrideRows)
        {
            return CardinalityConstants.ApplyRowFloor(overrideRows, options.DisableOneRowFloor);
        }

        if (options.ForceMstvfOneRow)
        {
            return 1.0;
        }

        return options.Estimator == CardinalityEstimator.Legacy
            ? CardinalityConstants.LegacyMstvfRows
            : CardinalityConstants.NewMstvfRows;
    }

    public static double EstimateTableSource(
        CatalogTable table,
        TableValuedFunctionKind? tvfKind,
        CardinalityModelOptions options,
        string? builtInTvfName = null,
        double? interleavedActualRows = null,
        double? generateSeriesConstantRows = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);

        if (!string.IsNullOrWhiteSpace(builtInTvfName)
            && IsKnownBuiltInTvf(builtInTvfName))
        {
            if (string.Equals(builtInTvfName, "GENERATE_SERIES", StringComparison.OrdinalIgnoreCase)
                && generateSeriesConstantRows is { } seriesRows)
            {
                return CardinalityConstants.ApplyRowFloor(seriesRows, options.DisableOneRowFloor);
            }

            return CardinalityConstants.ApplyRowFloor(50.0, options.DisableOneRowFloor);
        }

        if (tvfKind == TableValuedFunctionKind.MultiStatement)
        {
            return EstimateMultiStatementFunction(options, interleavedActualRows);
        }

        if (table.Kind == CatalogTableKind.TableVariable && !options.DeferredTableVariableCompilation)
        {
            return CardinalityConstants.MinRowEstimate;
        }

        return CardinalityConstants.ApplyRowFloor(table.RowCount ?? 1.0, options.DisableOneRowFloor);
    }

    private static bool IsKnownBuiltInTvf(string name) =>
        string.Equals(name, "STRING_SPLIT", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "OPENJSON", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "GENERATE_SERIES", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "REGEXP_MATCHES", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "REGEXP_SPLIT_TO_TABLE", StringComparison.OrdinalIgnoreCase);

    private static double NHLogN(double x) => x <= 0.0 ? 0.0 : (x + 0.5) * Math.Log(x);
}
