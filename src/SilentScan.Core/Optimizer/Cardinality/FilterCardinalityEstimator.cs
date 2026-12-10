using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Optimizer.Cardinality;

public interface IFilterPredicate;

public sealed record ColumnComparisonPredicate(
    string ColumnName,
    ComparisonOperator Operator,
    object? ConstantValue,
    bool IsUnknownVariable = false) : IFilterPredicate;

public sealed record ColumnBetweenPredicate(
    string ColumnName,
    object? LowValue,
    object? HighValue,
    bool IsUnknownVariable = false,
    bool LowInclusive = true,
    bool HighInclusive = true) : IFilterPredicate;

public sealed record ColumnInListPredicate(
    string ColumnName,
    IReadOnlyList<object?> Values,
    bool HasUnknownVariables = false,
    bool IsNot = false) : IFilterPredicate;

public sealed record ColumnNullPredicate(
    string ColumnName,
    bool IsNotNull) : IFilterPredicate;

public sealed record ColumnLikePredicate(
    string ColumnName,
    string? Pattern,
    bool IsUnknownPattern = false,
    int AverageColumnLength = 10,
    bool IsNot = false) : IFilterPredicate;

public sealed record AndFilterPredicate(IReadOnlyList<IFilterPredicate> Children) : IFilterPredicate;

public sealed record OrFilterPredicate(IReadOnlyList<IFilterPredicate> Children) : IFilterPredicate;

public sealed record OpaqueFilterPredicate(double? FixedSelectivity = null) : IFilterPredicate;

public static class FilterCardinalityEstimator
{
    public static double EstimateRows(
        CatalogTable table,
        IFilterPredicate predicate,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(options);

        var tableRows = Math.Max(1.0, table.RowCount ?? 1.0);
        var selectivity = EstimateSelectivity(table, predicate, options);
        return CardinalityConstants.ApplyRowFloor(tableRows * selectivity, options.DisableOneRowFloor);
    }

    public static double EstimateSelectivity(
        CatalogTable table,
        IFilterPredicate predicate,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(options);

        var tableRows = Math.Max(1.0, table.RowCount ?? 1.0);
        return predicate switch
        {
            ColumnComparisonPredicate cmp => EstimateComparison(table, cmp, tableRows, options),
            ColumnBetweenPredicate btw => EstimateBetween(table, btw, tableRows, options),
            ColumnInListPredicate inList => inList.IsNot
                ? CardinalityConstants.ClampSelectivity(1.0 - EstimateInList(table, inList, tableRows, options))
                : EstimateInList(table, inList, tableRows, options),
            ColumnNullPredicate nullPred => EstimateNull(table, nullPred, tableRows, options),
            ColumnLikePredicate likePred => likePred.IsNot
                ? CardinalityConstants.ClampSelectivity(1.0 - EstimateLike(table, likePred, tableRows, options))
                : EstimateLike(table, likePred, tableRows, options),
            AndFilterPredicate andPred => EstimateAnd(table, andPred.Children, tableRows, options),
            OrFilterPredicate orPred => EstimateOr(table, orPred.Children, options),
            OpaqueFilterPredicate opaque => CardinalityConstants.ClampSelectivity(opaque.FixedSelectivity ?? CardinalityConstants.SelectivityUnknown),
            _ => CardinalityConstants.SelectivityUnknown,
        };
    }

    public static double CombineAnd(IReadOnlyList<double> selectivities, CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(selectivities);
        ArgumentNullException.ThrowIfNull(options);

        if (selectivities.Count == 0)
        {
            return 1.0;
        }

        if (selectivities.Count == 1)
        {
            return CardinalityConstants.ClampSelectivity(selectivities[0]);
        }

        return options.FilterStrategy switch
        {
            FilterCombinationStrategy.MinSelectivity => CombineMin(selectivities),
            FilterCombinationStrategy.Independence => CombineProduct(selectivities),
            FilterCombinationStrategy.ExponentialBackoff => CombineBackoff(selectivities),
            _ => CombineBackoff(selectivities),
        };
    }

    public static double CombineOr(IReadOnlyList<double> selectivities, CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(selectivities);
        ArgumentNullException.ThrowIfNull(options);

        if (selectivities.Count == 0)
        {
            return 0.0;
        }

        if (selectivities.Count == 1)
        {
            return CardinalityConstants.ClampSelectivity(selectivities[0]);
        }

        var complements = new double[selectivities.Count];
        for (var i = 0; i < selectivities.Count; i++)
        {
            complements[i] = 1.0 - CardinalityConstants.ClampSelectivity(selectivities[i]);
        }

        return CardinalityConstants.ClampSelectivity(1.0 - CombineAnd(complements, options));
    }

    private static double CombineMin(IReadOnlyList<double> selectivities)
    {
        var min = 1.0;
        foreach (var sel in selectivities)
        {
            var clamped = CardinalityConstants.ClampSelectivity(sel);
            if (clamped < min)
            {
                min = clamped;
            }
        }

        return min;
    }

    private static double CombineProduct(IReadOnlyList<double> selectivities)
    {
        var product = 1.0;
        foreach (var sel in selectivities)
        {
            product *= CardinalityConstants.ClampSelectivity(sel);
        }

        return CardinalityConstants.ClampSelectivity(product);
    }

    private static double CombineBackoff(IReadOnlyList<double> selectivities)
    {
        var sorted = new double[selectivities.Count];
        for (var i = 0; i < selectivities.Count; i++)
        {
            var clamped = CardinalityConstants.ClampSelectivity(selectivities[i]);
            if (clamped <= 0.0)
            {
                return 0.0;
            }

            sorted[i] = clamped;
        }

        Array.Sort(sorted);
        var limit = Math.Min(4, sorted.Length);
        var logSum = 0.0;
        var divisor = 1.0;
        for (var i = 0; i < limit; i++)
        {
            logSum += Math.Log(sorted[i]) / divisor;
            divisor *= 2.0;
        }

        return CardinalityConstants.ClampSelectivity(Math.Exp(logSum));
    }

    private static double EstimateComparison(
        CatalogTable table,
        ColumnComparisonPredicate cmp,
        double tableRows,
        CardinalityModelOptions options)
    {
        var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, cmp.ColumnName);

        if (cmp.Operator == ComparisonOperator.Equal
            && (cmp.IsUnknownVariable || cmp.ConstantValue is not null)
            && IsSingleColumnUniqueKey(table, cmp.ColumnName))
        {
            return CardinalityConstants.ClampSelectivity(1.0 / tableRows);
        }

        if (cmp.IsUnknownVariable)
        {
            return EstimateUnknownVariableComparison(cmp.Operator, stat, tableRows, options);
        }

        if (cmp.ConstantValue is null)
        {
            return 0.0;
        }

        if (stat is not null)
        {
            return HistogramEvaluator.EvaluateRange(stat, cmp.Operator, cmp.ConstantValue, tableRows, options);
        }

        return EstimateNoStatsComparison(cmp.Operator, tableRows, options);
    }

    private static double EstimateUnknownVariableComparison(
        ComparisonOperator op,
        CatalogStatisticsInfo? stat,
        double tableRows,
        CardinalityModelOptions options)
    {
        if (op == ComparisonOperator.Equal)
        {
            return EstimateUnknownEquality(stat, tableRows, options);
        }

        if (op == ComparisonOperator.NotEqual)
        {
            if (stat is not null)
            {
                var total = HistogramEvaluator.TotalHistogramRows(stat, tableRows);
                var distinct = HistogramEvaluator.DistinctCount(stat, total);
                var nullProb = HistogramEvaluator.NullProbability(stat, total);
                return CardinalityConstants.ClampSelectivity(1.0 - nullProb - (1.0 / Math.Max(1.0, distinct)));
            }

            if (options.Estimator == CardinalityEstimator.Legacy)
            {
                return CardinalityConstants.ClampSelectivity(1.0 - NoStatsEqualitySelectivity(tableRows, options));
            }

            return CardinalityConstants.SelectivityNotEqual;
        }

        return CardinalityConstants.SelectivityGreaterThan;
    }

    private static double EstimateUnknownEquality(
        CatalogStatisticsInfo? stat,
        double tableRows,
        CardinalityModelOptions options)
    {
        if (stat is null)
        {
            return NoStatsEqualitySelectivity(tableRows, options);
        }

        var total = HistogramEvaluator.TotalHistogramRows(stat, tableRows);
        var distinct = HistogramEvaluator.DistinctCount(stat, total);
        if (options.Estimator == CardinalityEstimator.New
            && (options.EffectiveCompatibilityLevel >= 150 || options.QueryOptimizerHotfixesEnabled))
        {
            var nullRows = HistogramEvaluator.NullRows(stat);
            var nonNullRows = Math.Max(0.0, total - nullRows);
            var distinctNonNull = Math.Clamp(distinct - (nullRows > 0 ? 1.0 : 0.0), 1.0, total);
            return CardinalityConstants.ClampSelectivity((nonNullRows / distinctNonNull) / total);
        }

        return CardinalityConstants.ClampSelectivity(1.0 / distinct);
    }

    private static double EstimateNoStatsComparison(
        ComparisonOperator op,
        double tableRows,
        CardinalityModelOptions options)
    {
        return op switch
        {
            ComparisonOperator.Equal => NoStatsEqualitySelectivity(tableRows, options),
            ComparisonOperator.NotEqual => options.Estimator == CardinalityEstimator.Legacy
                ? CardinalityConstants.ClampSelectivity(1.0 - NoStatsEqualitySelectivity(tableRows, options))
                : 0.51,
            _ => CardinalityConstants.SelectivityGreaterThan,
        };
    }

    private static double NoStatsEqualitySelectivity(double tableRows, CardinalityModelOptions options)
    {
        if (tableRows <= 1.0)
        {
            return 1.0;
        }

        return options.Estimator == CardinalityEstimator.Legacy
            ? Math.Pow(tableRows, -0.25)
            : Math.Pow(tableRows, -0.5);
    }

    private static double EstimateBetween(
        CatalogTable table,
        ColumnBetweenPredicate btw,
        double tableRows,
        CardinalityModelOptions options)
    {
        if (btw.IsUnknownVariable)
        {
            if (options.Estimator == CardinalityEstimator.Legacy)
            {
                return CardinalityConstants.SelectivityGreaterThan * CardinalityConstants.SelectivityGreaterThan;
            }

            return CombineAnd([CardinalityConstants.SelectivityGreaterThan, CardinalityConstants.SelectivityGreaterThan], options);
        }

        var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, btw.ColumnName);
        if (stat is not null)
        {
            return HistogramEvaluator.EvaluateInterval(stat, btw.LowValue, btw.LowInclusive, btw.HighValue, btw.HighInclusive, tableRows, options);
        }

        if (btw.LowValue is not null
            && btw.HighValue is not null
            && HistogramEvaluator.CompareKeys(btw.LowValue, btw.HighValue) == 0)
        {
            return NoStatsEqualitySelectivity(tableRows, options);
        }

        return CardinalityConstants.SelectivityGreaterThan * CardinalityConstants.SelectivityGreaterThan;
    }

    private static double EstimateInList(
        CatalogTable table,
        ColumnInListPredicate inList,
        double tableRows,
        CardinalityModelOptions options)
    {
        if (inList.Values.Count == 0)
        {
            return 0.0;
        }

        if (inList.HasUnknownVariables)
        {
            var unknownTerms = new double[inList.Values.Count];
            var unknownEq = EstimateUnknownEquality(
                HistogramEvaluator.FindLeadingColumnStatistics(table, inList.ColumnName),
                tableRows,
                options);
            Array.Fill(unknownTerms, unknownEq);
            return CombineOr(unknownTerms, options);
        }

        var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, inList.ColumnName);
        if (stat is not null)
        {
            var sum = 0.0;
            var seen = new List<object?>();
            foreach (var val in inList.Values)
            {
                if (val is null || seen.Any(existing => HistogramEvaluator.CompareKeys(existing, val) == 0))
                {
                    continue;
                }

                seen.Add(val);
                sum += HistogramEvaluator.EvaluateEquality(stat, val, tableRows, options);
            }

            return CardinalityConstants.ClampSelectivity(sum);
        }

        var distinctCount = CountDistinctConstants(inList.Values);
        if (distinctCount == 0)
        {
            return 0.0;
        }

        var eqGuess = NoStatsEqualitySelectivity(tableRows, options);
        var guessTerms = new double[distinctCount];
        Array.Fill(guessTerms, eqGuess);
        return CombineOr(guessTerms, options);
    }

    private static int CountDistinctConstants(IReadOnlyList<object?> values)
    {
        var seen = new List<object?>();
        foreach (var val in values.Where(v => v is not null && !seen.Any(existing => HistogramEvaluator.CompareKeys(existing, v) == 0)))
        {
            seen.Add(val);
        }

        return seen.Count;
    }

    private static double EstimateNull(
        CatalogTable table,
        ColumnNullPredicate nullPred,
        double tableRows,
        CardinalityModelOptions options)
    {
        var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, nullPred.ColumnName);
        if (stat is null || stat.HistogramSteps.Count == 0)
        {
            var isNullGuess = NoStatsEqualitySelectivity(tableRows, options);
            return nullPred.IsNotNull
                ? CardinalityConstants.ClampSelectivity(1.0 - isNullGuess)
                : isNullGuess;
        }

        return HistogramEvaluator.EvaluateNullCheck(stat, nullPred.IsNotNull, tableRows);
    }

    private static double EstimateLike(CatalogTable table, ColumnLikePredicate likePred, double tableRows, CardinalityModelOptions options)
    {
        if (options.Estimator == CardinalityEstimator.New)
        {
            if (!likePred.IsUnknownPattern
                && !string.IsNullOrEmpty(likePred.Pattern)
                && TryExtractLiteralPrefix(likePred.Pattern, out var prefix))
            {
                var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, likePred.ColumnName);
                if (stat is not null)
                {
                    var upper = NextPrefix(prefix);
                    return HistogramEvaluator.EvaluateInterval(stat, prefix, true, upper, false, tableRows, options);
                }
            }

            return CardinalityConstants.SelectivityLike;
        }

        if (likePred.IsUnknownPattern || likePred.Pattern is null)
        {
            const double defaultLiteralChars = 6.0;
            const double defaultAvgWidth = 10.0;
            const double defaultWildcards = 1.0;
            var factor = Math.Max(1.0, Math.Log(defaultAvgWidth)) * defaultWildcards * 0.09 / defaultLiteralChars;
            return CardinalityConstants.ClampSelectivity(factor);
        }

        var (literalChars, wildcardRuns) = AnalyzeLikePattern(likePred.Pattern);
        if (wildcardRuns == 0)
        {
            return 0.1;
        }

        if (literalChars == 0)
        {
            return likePred.Pattern.Contains('%', StringComparison.Ordinal) ? 1.0 : CardinalityConstants.SelectivityLike;
        }

        var width = Math.Max(1.0, likePred.AverageColumnLength);
        var legacyLike = Math.Max(1.0, Math.Log(width)) * Math.Max(1, wildcardRuns) * 0.09 / literalChars;
        return CardinalityConstants.ClampSelectivity(legacyLike);
    }

    private static (int LiteralChars, int WildcardRuns) AnalyzeLikePattern(string pattern)
    {
        var literals = 0;
        var runs = 0;
        var inWildcard = false;
        foreach (var ch in pattern)
        {
            if (ch == '%' || ch == '_')
            {
                if (!inWildcard)
                {
                    runs++;
                    inWildcard = true;
                }
            }
            else
            {
                literals++;
                inWildcard = false;
            }
        }

        return (literals, runs);
    }

    private static bool TryExtractLiteralPrefix(string pattern, out string prefix)
    {
        var idx = pattern.IndexOfAny(['%', '_', '[']);
        if (idx <= 0)
        {
            prefix = string.Empty;
            return false;
        }

        prefix = pattern[..idx];
        return true;
    }

    private static string? NextPrefix(string prefix)
    {
        var chars = prefix.ToCharArray();
        for (var i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] < char.MaxValue)
            {
                chars[i] = (char)(chars[i] + 1);
                return new string(chars, 0, i + 1);
            }
        }

        return null;
    }

    private static double EstimateAnd(
        CatalogTable table,
        IReadOnlyList<IFilterPredicate> children,
        double tableRows,
        CardinalityModelOptions options)
    {
        if (children.Count == 0)
        {
            return 1.0;
        }

        var merged = MergeSameColumnRangeBounds(children);
        var uniqueCap = HasUniqueKeyEquality(table, merged)
            ? CardinalityConstants.ClampSelectivity(1.0 / tableRows)
            : 1.0;

        if (TryEstimateWithMultiColumnDensity(table, merged, tableRows, options, out var multiDensitySel))
        {
            return Math.Min(uniqueCap, multiDensitySel);
        }

        if (options.Estimator == CardinalityEstimator.Legacy
            && options.FilterStrategy == FilterCombinationStrategy.Independence)
        {
            var guessedEqCount = 0;
            var otherSelectivities = new List<double>(merged.Count);
            foreach (var child in merged)
            {
                if (IsNoStatsEqualityGuess(table, child))
                {
                    guessedEqCount++;
                }
                else
                {
                    otherSelectivities.Add(EstimateSelectivity(table, child, options));
                }
            }

            if (guessedEqCount >= 2)
            {
                otherSelectivities.Add(LegacyGuessedEqualitySelectivity(guessedEqCount, tableRows));
                return Math.Min(uniqueCap, CombineProduct(otherSelectivities));
            }
        }

        var selectivities = new List<double>(merged.Count);
        foreach (var child in merged)
        {
            selectivities.Add(EstimateSelectivity(table, child, options));
        }

        return Math.Min(uniqueCap, CombineAnd(selectivities, options));
    }

    private static bool IsNoStatsEqualityGuess(CatalogTable table, IFilterPredicate predicate) =>
        predicate is ColumnComparisonPredicate { Operator: ComparisonOperator.Equal } cmp
        && !IsSingleColumnUniqueKey(table, cmp.ColumnName)
        && HistogramEvaluator.FindLeadingColumnStatistics(table, cmp.ColumnName) is null;

    private static double LegacyGuessedEqualitySelectivity(int count, double tableRows)
    {
        if (tableRows <= 1.0 || count <= 0)
        {
            return 1.0;
        }

        var expSum = 0.0;
        for (var i = 0; i < count; i++)
        {
            var shift = Math.Min(i + 1, 4) * 2;
            expSum += 1.0 / (1 << shift);
        }

        return CardinalityConstants.ClampSelectivity(Math.Pow(tableRows, -expSum));
    }

    private static double EstimateOr(
        CatalogTable table,
        IReadOnlyList<IFilterPredicate> children,
        CardinalityModelOptions options)
    {
        if (children.Count == 0)
        {
            return 0.0;
        }

        if (TryMergeSameColumnOrEqualities(children, out var mergedIn))
        {
            return EstimateSelectivity(table, mergedIn, options);
        }

        var selectivities = new List<double>(children.Count);
        foreach (var child in children)
        {
            selectivities.Add(EstimateSelectivity(table, child, options));
        }

        return CombineOr(selectivities, options);
    }

    private static bool TryMergeSameColumnOrEqualities(IReadOnlyList<IFilterPredicate> children, out ColumnInListPredicate inList)
    {
        inList = null!;
        if (children.Count < 2)
        {
            return false;
        }

        string? columnName = null;
        var values = new List<object?>(children.Count);
        var hasUnknown = false;
        foreach (var child in children)
        {
            if (child is not ColumnComparisonPredicate { Operator: ComparisonOperator.Equal } cmp)
            {
                return false;
            }

            if (columnName is null)
            {
                columnName = cmp.ColumnName;
            }
            else if (!string.Equals(columnName, cmp.ColumnName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            values.Add(cmp.ConstantValue);
            hasUnknown |= cmp.IsUnknownVariable;
        }

        if (columnName is null)
        {
            return false;
        }

        inList = new ColumnInListPredicate(columnName, values, hasUnknown);
        return true;
    }

    private static List<IFilterPredicate> MergeSameColumnRangeBounds(IReadOnlyList<IFilterPredicate> children)
    {
        var remaining = new List<IFilterPredicate>();
        var lowerBounds = new Dictionary<string, (ComparisonOperator Op, object? Value)>(StringComparer.OrdinalIgnoreCase);
        var upperBounds = new Dictionary<string, (ComparisonOperator Op, object? Value)>(StringComparer.OrdinalIgnoreCase);

        foreach (var child in children)
        {
            if (child is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } cmp
                && (cmp.Operator is ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual))
            {
                if (!lowerBounds.TryGetValue(cmp.ColumnName, out var existing)
                    || IsTighterLowerBound(cmp.Operator, cmp.ConstantValue, existing.Op, existing.Value))
                {
                    lowerBounds[cmp.ColumnName] = (cmp.Operator, cmp.ConstantValue);
                }

                continue;
            }

            if (child is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } cmpHi
                && (cmpHi.Operator is ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual))
            {
                if (!upperBounds.TryGetValue(cmpHi.ColumnName, out var existing)
                    || IsTighterUpperBound(cmpHi.Operator, cmpHi.ConstantValue, existing.Op, existing.Value))
                {
                    upperBounds[cmpHi.ColumnName] = (cmpHi.Operator, cmpHi.ConstantValue);
                }

                continue;
            }

            remaining.Add(child);
        }

        foreach (var (col, lower) in lowerBounds)
        {
            if (upperBounds.Remove(col, out var upper))
            {
                remaining.Add(new ColumnBetweenPredicate(
                    col,
                    lower.Value,
                    upper.Value,
                    IsUnknownVariable: false,
                    LowInclusive: lower.Op == ComparisonOperator.GreaterThanOrEqual,
                    HighInclusive: upper.Op == ComparisonOperator.LessThanOrEqual));
            }
            else
            {
                remaining.Add(new ColumnComparisonPredicate(col, lower.Op, lower.Value, IsUnknownVariable: false));
            }
        }

        foreach (var (col, upper) in upperBounds)
        {
            remaining.Add(new ColumnComparisonPredicate(col, upper.Op, upper.Value, IsUnknownVariable: false));
        }

        return remaining;
    }

    private static bool IsTighterLowerBound(ComparisonOperator newOp, object? newVal, ComparisonOperator oldOp, object? oldVal)
    {
        var cmp = HistogramEvaluator.CompareKeys(newVal, oldVal);
        return cmp > 0 || (cmp == 0 && newOp == ComparisonOperator.GreaterThan && oldOp == ComparisonOperator.GreaterThanOrEqual);
    }

    private static bool IsTighterUpperBound(ComparisonOperator newOp, object? newVal, ComparisonOperator oldOp, object? oldVal)
    {
        var cmp = HistogramEvaluator.CompareKeys(newVal, oldVal);
        return cmp < 0 || (cmp == 0 && newOp == ComparisonOperator.LessThan && oldOp == ComparisonOperator.LessThanOrEqual);
    }

    private static bool IsSingleColumnUniqueKey(CatalogTable table, string columnName) =>
        table.Indexes.Any(idx =>
            idx.IsUnique
            && !idx.IsDisabled
            && !idx.IsFiltered
            && idx.KeyColumns.Count == 1
            && string.Equals(idx.KeyColumns[0], columnName, StringComparison.OrdinalIgnoreCase));

    private static bool HasUniqueKeyEquality(CatalogTable table, List<IFilterPredicate> predicates)
    {
        var equalityCols = predicates
            .OfType<ColumnComparisonPredicate>()
            .Where(p => p.Operator == ComparisonOperator.Equal && (p.ConstantValue is not null || p.IsUnknownVariable))
            .Select(p => p.ColumnName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (equalityCols.Count == 0)
        {
            return false;
        }

        return table.Indexes.Any(idx =>
            idx.IsUnique
            && !idx.IsDisabled
            && !idx.IsFiltered
            && idx.KeyColumns.Count > 0
            && idx.KeyColumns.All(k => equalityCols.Contains(k)));
    }

    private static bool TryEstimateWithMultiColumnDensity(
        CatalogTable table,
        List<IFilterPredicate> predicates,
        double tableRows,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (options.Estimator == CardinalityEstimator.New
            && options.FilterStrategy != FilterCombinationStrategy.ExponentialBackoff)
        {
            return false;
        }

        var eqPreds = predicates
            .OfType<ColumnComparisonPredicate>()
            .Where(p => p.Operator == ComparisonOperator.Equal)
            .ToList();

        if (eqPreds.Count < 2)
        {
            return false;
        }

        var cols = eqPreds.Select(p => p.ColumnName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (cols.Count < 2)
        {
            return false;
        }

        var density = HistogramEvaluator.FindMultiColumnDensity(table, cols);
        if (density is not { } multiDensity || multiDensity <= 0)
        {
            return false;
        }

        var individualSels = eqPreds.Select(p => EstimateComparison(table, p, tableRows, options)).ToList();
        double eqCombined;
        if (options.Estimator == CardinalityEstimator.Legacy)
        {
            eqCombined = Math.Min(multiDensity, individualSels.Min());
        }
        else if (options.EffectiveCompatibilityLevel >= 140 || options.QueryOptimizerHotfixesEnabled)
        {
            var indep = CombineProduct(individualSels);
            eqCombined = Math.Max(multiDensity, indep);
        }
        else
        {
            eqCombined = Math.Min(multiDensity, individualSels.Min());
        }

        var remaining = predicates.Where(p => !eqPreds.Contains(p)).ToList();
        if (remaining.Count == 0)
        {
            selectivity = eqCombined;
            return true;
        }

        var allSels = new List<double>(remaining.Count + 1) { eqCombined };
        foreach (var rem in remaining)
        {
            allSels.Add(EstimateSelectivity(table, rem, options));
        }

        selectivity = CombineAnd(allSels, options);
        return true;
    }
}
