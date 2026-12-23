using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Optimizer.Cardinality;

public interface IFilterPredicate;

public sealed record ColumnComparisonPredicate(
    string ColumnName,
    ComparisonOperator Operator,
    object? ConstantValue,
    bool IsUnknownVariable = false,
    bool IsDistinctFrom = false) : IFilterPredicate;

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

public sealed record ColumnToColumnPredicate(
    string LeftColumn,
    ComparisonOperator Operator,
    string RightColumn,
    bool IsDistinctFrom = false) : IFilterPredicate;

public sealed record AndFilterPredicate(IReadOnlyList<IFilterPredicate> Children) : IFilterPredicate;

public sealed record OrFilterPredicate(IReadOnlyList<IFilterPredicate> Children) : IFilterPredicate;

public sealed record OpaqueFilterPredicate(double? FixedSelectivity = null) : IFilterPredicate;

public sealed record ColumnExpressionPredicate(IReadOnlyList<string> ColumnNames) : IFilterPredicate;

public static class FilterCardinalityEstimator
{
    private const double SmallestNormalDouble = 2.2250738585072014e-308;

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

    public static bool TryEstimateSelectivity(
        CatalogTable table,
        IFilterPredicate predicate,
        CardinalityModelOptions options,
        out double selectivity)
    {
        try
        {
            selectivity = EstimateSelectivity(table, predicate, options);
            return true;
        }
        catch (Engine.Cardinality.UnmodeledEstimateException)
        {
            selectivity = 0.0;
            return false;
        }
    }

    public static bool TryEstimateRows(
        CatalogTable table,
        IFilterPredicate predicate,
        CardinalityModelOptions options,
        out double rows)
    {
        try
        {
            rows = EstimateRows(table, predicate, options);
            return true;
        }
        catch (Engine.Cardinality.UnmodeledEstimateException)
        {
            rows = 0.0;
            return false;
        }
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
        return EstimateSelectivityWithStat(table, predicate, tableRows, options, statOverride: null);
    }

    private static double EstimateSelectivityWithStat(
        CatalogTable table,
        IFilterPredicate predicate,
        double tableRows,
        CardinalityModelOptions options,
        CatalogStatisticsInfo? statOverride)
    {
        if (statOverride is null
            && predicate is not AndFilterPredicate and not OrFilterPredicate
            && HistogramEvaluator.TryFindMatchingFilteredStatistics(table, [predicate], options, out var standaloneFilt, out var standaloneRem)
            && standaloneFilt is not null)
        {
            var filtRows = HistogramEvaluator.TotalHistogramRows(standaloneFilt, tableRows);
            var filtBaseSel = CardinalityConstants.ClampSelectivity(filtRows / tableRows);
            if (standaloneRem.Count == 0)
            {
                return filtBaseSel;
            }

            var keyCol = standaloneFilt.KeyColumns[0];
            var remSel = TargetsColumn(standaloneRem[0], keyCol)
                ? EstimateSelectivityWithStat(table, standaloneRem[0], filtRows, options, standaloneFilt)
                : EstimateSelectivityWithStat(table, standaloneRem[0], tableRows, options, statOverride: null);
            return CardinalityConstants.ClampSelectivity(filtBaseSel * remSel);
        }

        using var stringOrder = PredicateColumnName(predicate) is { } orderColumn
            ? HistogramEvaluator.UseStringOrder(ColumnTypeByName(table, orderColumn))
            : null;
        return predicate switch
        {
            ColumnComparisonPredicate cmp => EstimateComparison(table, cmp, tableRows, options, statOverride),
            ColumnBetweenPredicate btw => EstimateBetween(table, btw, tableRows, options, statOverride),
            ColumnInListPredicate inList => EstimateInListWithNegation(table, inList, tableRows, options, statOverride),
            ColumnNullPredicate nullPred => EstimateNull(table, nullPred, tableRows, options, statOverride),
            ColumnLikePredicate likePred => EstimateLikeWithNegation(table, likePred, tableRows, options, statOverride),
            ColumnToColumnPredicate colCmp => EstimateColumnToColumn(table, colCmp, tableRows),
            AndFilterPredicate andPred => EstimateAnd(table, andPred.Children, tableRows, options),
            OrFilterPredicate orPred => EstimateOr(table, orPred.Children, tableRows, options, statOverride),
            OpaqueFilterPredicate opaque => CardinalityConstants.ClampSelectivity(opaque.FixedSelectivity ?? CardinalityConstants.SelectivityUnknown),
            _ => CardinalityConstants.SelectivityUnknown,
        };
    }

    private static string? PredicateColumnName(IFilterPredicate predicate) => predicate switch
    {
        ColumnComparisonPredicate cmp => cmp.ColumnName,
        ColumnBetweenPredicate btw => btw.ColumnName,
        ColumnInListPredicate inList => inList.ColumnName,
        ColumnNullPredicate nullPred => nullPred.ColumnName,
        ColumnLikePredicate like => like.ColumnName,
        _ => null,
    };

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

        return logSum < Math.Log(SmallestNormalDouble) ? 0.0 : CardinalityConstants.ClampSelectivity(Math.Exp(logSum));
    }

    private static CatalogStatisticsInfo? ResolveHistogram(
        CatalogTable table,
        string columnName,
        CatalogStatisticsInfo? statOverride,
        double tableRows,
        CardinalityModelOptions options) =>
        Engine.Cardinality.WalkHistogram.ForUniqueColumn(table, columnName, ResolveStatForColumn(table, columnName, statOverride), tableRows, options);

    private static CatalogStatisticsInfo? ResolveStatForColumn(
        CatalogTable table,
        string columnName,
        CatalogStatisticsInfo? statOverride)
    {
        if (statOverride is not null
            && statOverride.KeyColumns.Count > 0
            && string.Equals(statOverride.KeyColumns[0], columnName, StringComparison.OrdinalIgnoreCase)
            && statOverride.HistogramSteps.Count > 0)
        {
            return statOverride;
        }

        return HistogramEvaluator.FindLeadingColumnStatistics(table, columnName);
    }

    private static double EstimateColumnToColumn(
        CatalogTable table,
        ColumnToColumnPredicate colCmp,
        double tableRows)
    {
        if (string.Equals(colCmp.LeftColumn, colCmp.RightColumn, StringComparison.OrdinalIgnoreCase))
        {
            if (colCmp.IsDistinctFrom)
            {
                return colCmp.Operator == ComparisonOperator.Equal ? 1.0 : 0.0;
            }

            var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, colCmp.LeftColumn);
            var nullProb = stat is not null ? HistogramEvaluator.NullProbability(stat, tableRows) : 0.0;
            return colCmp.Operator is ComparisonOperator.Equal or ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.LessThanOrEqual
                ? CardinalityConstants.ClampSelectivity(1.0 - nullProb)
                : 0.0;
        }

        return colCmp.Operator switch
        {
            ComparisonOperator.Equal => CardinalityConstants.SelectivityEqual,
            ComparisonOperator.NotEqual => CardinalityConstants.SelectivityNotEqual,
            _ => CardinalityConstants.SelectivityGreaterThan,
        };
    }

    private static double EstimateComparison(
        CatalogTable table,
        ColumnComparisonPredicate cmp,
        double tableRows,
        CardinalityModelOptions options,
        CatalogStatisticsInfo? statOverride = null)
    {
        var stat = ResolveHistogram(table, cmp.ColumnName, statOverride, tableRows, options);

        if (cmp.IsDistinctFrom)
        {
            if (!cmp.IsUnknownVariable && cmp.ConstantValue is null)
            {
                return EstimateNull(table, new ColumnNullPredicate(cmp.ColumnName, IsNotNull: cmp.Operator == ComparisonOperator.NotEqual), tableRows, options, statOverride);
            }

            if (cmp.Operator == ComparisonOperator.NotEqual)
            {
                if (cmp.IsUnknownVariable)
                {
                    return CardinalityConstants.SelectivityNotEqual;
                }

                var eqSel = EstimateComparison(table, cmp with { Operator = ComparisonOperator.Equal, IsDistinctFrom = false }, tableRows, options, statOverride);
                return CardinalityConstants.ClampSelectivity(1.0 - eqSel);
            }
        }

        if (cmp.Operator == ComparisonOperator.Equal
            && (cmp.IsUnknownVariable || cmp.ConstantValue is not null)
            && statOverride is null
            && IsSingleColumnUniqueKey(table, cmp.ColumnName))
        {
            var useUnique = (options.EffectiveCompatibilityLevel < 160 && !options.QueryOptimizerHotfixesEnabled)
                || cmp.IsUnknownVariable
                || stat is null
                || HistogramEvaluator.IsValueInHistogramRange(stat, cmp.ConstantValue);
            if (useUnique)
            {
                return CardinalityConstants.ClampSelectivity(1.0 / tableRows);
            }
        }

        if (cmp.IsUnknownVariable)
        {
            return EstimateUnknownVariableComparison(cmp.Operator, stat, tableRows, options);
        }

        if (cmp.ConstantValue is null)
        {
            return 0.0;
        }

        if (stat is not null && cmp.ConstantValue is string)
        {
            return EstimateStringComparison(table, stat, cmp, tableRows, options);
        }

        if (stat is not null)
        {
            return HistogramEvaluator.EvaluateRange(stat, cmp.Operator, cmp.ConstantValue, tableRows, options);
        }

        return EstimateNoStatsComparison(table, cmp.ColumnName, cmp.Operator, tableRows, options);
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
            if (options.Estimator == CardinalityEstimator.New)
            {
                return CardinalityConstants.SelectivityNotEqual;
            }

            if (stat is not null)
            {
                var total = HistogramEvaluator.TotalHistogramRows(stat, tableRows);
                var nullProb = HistogramEvaluator.NullProbability(stat, total);
                return CardinalityConstants.ClampSelectivity(CardinalityConstants.SelectivityNotEqual * (1.0 - nullProb));
            }

            return CardinalityConstants.ClampSelectivity(1.0 - NoStatsEqualitySelectivity(tableRows, options));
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
        var (distinct, fromAllDensity) = HistogramEvaluator.DistinctCountWithSource(stat, total);
        var nullRows = HistogramEvaluator.NullRows(stat);

        if (options.Estimator == CardinalityEstimator.Legacy
            || options.EffectiveCompatibilityLevel >= 150
            || options.QueryOptimizerHotfixesEnabled)
        {
            var nonNullRows = Math.Max(0.0, total - nullRows);
            var distinctNonNull = fromAllDensity && nullRows > 0
                ? Math.Clamp(distinct - 1.0, 1.0, total)
                : Math.Clamp(distinct, 1.0, total);
            return CardinalityConstants.ClampSelectivity((nonNullRows / distinctNonNull) / total);
        }

        var distinctAll = !fromAllDensity && nullRows > 0
            ? Math.Clamp(distinct + 1.0, 1.0, total)
            : distinct;
        return CardinalityConstants.ClampSelectivity(1.0 / distinctAll);
    }

    internal static double NoStatsComparisonSelectivity(
        bool isBit,
        bool isNullable,
        ComparisonOperator op,
        double tableRows,
        CardinalityModelOptions options)
    {
        if (options.Estimator == CardinalityEstimator.Legacy && isBit)
        {
            var bitEq = isNullable ? CardinalityConstants.NullableBitEqual : CardinalityConstants.BitEqual;
            return op switch
            {
                ComparisonOperator.Equal => bitEq,
                ComparisonOperator.NotEqual => CardinalityConstants.ClampSelectivity(1.0 - bitEq),
                _ => CardinalityConstants.SelectivityGreaterThan,
            };
        }

        return op switch
        {
            ComparisonOperator.Equal => NoStatsEqualitySelectivity(tableRows, options),
            ComparisonOperator.NotEqual => options.Estimator == CardinalityEstimator.Legacy
                ? CardinalityConstants.ClampSelectivity(1.0 - NoStatsEqualitySelectivity(tableRows, options))
                : 1.0 - 0.7 * 0.7,
            _ => CardinalityConstants.SelectivityGreaterThan,
        };
    }

    private static double EstimateNoStatsComparison(
        CatalogTable table,
        string columnName,
        ComparisonOperator op,
        double tableRows,
        CardinalityModelOptions options)
    {
        var col = table.FindColumn(columnName);
        var isBit = col is { Type.Category: SilentScan.Core.TypeInference.SqlTypeCategory.Bit };
        return NoStatsComparisonSelectivity(isBit, col?.IsNullable ?? false, op, tableRows, options);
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

    private static double EstimateStringComparison(
        CatalogTable table,
        CatalogStatisticsInfo stat,
        ColumnComparisonPredicate cmp,
        double tableRows,
        CardinalityModelOptions options)
    {
        var columnType = ColumnTypeByName(table, cmp.ColumnName);
        switch (cmp.Operator)
        {
            case ComparisonOperator.LessThan:
                return Engine.Cardinality.EngineHistogramCalculator.EvaluateInterval(stat, null, false, cmp.ConstantValue, false, tableRows, options, columnType);
            case ComparisonOperator.LessThanOrEqual:
                return Engine.Cardinality.EngineHistogramCalculator.EvaluateInterval(stat, null, false, cmp.ConstantValue, true, tableRows, options, columnType);
            case ComparisonOperator.GreaterThan:
                return Engine.Cardinality.EngineHistogramCalculator.EvaluateInterval(stat, cmp.ConstantValue, false, null, false, tableRows, options, columnType);
            case ComparisonOperator.GreaterThanOrEqual:
                return Engine.Cardinality.EngineHistogramCalculator.EvaluateInterval(stat, cmp.ConstantValue, true, null, false, tableRows, options, columnType);
            case ComparisonOperator.Equal or ComparisonOperator.NotEqual
                when !Engine.Cardinality.EngineSqlSortOrder.EqualityOnStringLiteralIsModelled(columnType, (string)cmp.ConstantValue!):
                throw new Engine.Cardinality.UnmodeledEstimateException("An equality predicate on a string column with a case-sensitive or binary collation, or against a value longer than the column, is not modelled in the histogram estimate.");
            default:
                return HistogramEvaluator.EvaluateRange(stat, cmp.Operator, cmp.ConstantValue, tableRows, options);
        }
    }

    private static Comparison<object?> StringOrderComparison(CatalogTable table, string columnName)
    {
        var columnType = ColumnTypeByName(table, columnName);
        return (left, right) =>
        {
            if (left is not string leftText || right is not string rightText)
            {
                return HistogramEvaluator.CompareKeys(left, right);
            }

            return Engine.Cardinality.EngineSqlSortOrder.CompareStrings(columnType, leftText, rightText);
        };
    }

    private static TypeInference.SqlType? ColumnTypeByName(CatalogTable table, string columnName) =>
        table.Columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase))?.Type;

    private static double EstimateBetween(
        CatalogTable table,
        ColumnBetweenPredicate btw,
        double tableRows,
        CardinalityModelOptions options,
        CatalogStatisticsInfo? statOverride = null)
    {
        if (btw.IsUnknownVariable)
        {
            if (options.Estimator == CardinalityEstimator.Legacy)
            {
                return CardinalityConstants.SelectivityGreaterThan * CardinalityConstants.SelectivityGreaterThan;
            }

            return CombineAnd([CardinalityConstants.SelectivityGreaterThan, CardinalityConstants.SelectivityGreaterThan], options);
        }

        var stat = ResolveHistogram(table, btw.ColumnName, statOverride, tableRows, options);
        if (stat is not null)
        {
            return Engine.Cardinality.EngineHistogramCalculator.EvaluateInterval(stat, btw.LowValue, btw.LowInclusive, btw.HighValue, btw.HighInclusive, tableRows, options, ColumnTypeByName(table, btw.ColumnName));
        }

        if (btw.LowValue is not null && btw.HighValue is not null)
        {
            var cmp = HistogramEvaluator.CompareKeys(btw.LowValue, btw.HighValue);
            if (cmp > 0 || (cmp == 0 && (!btw.LowInclusive || !btw.HighInclusive)))
            {
                return 0.0;
            }

            if (cmp == 0)
            {
                return NoStatsEqualitySelectivity(tableRows, options);
            }
        }

        return CardinalityConstants.SelectivityGreaterThan * CardinalityConstants.SelectivityGreaterThan;
    }

    private static double EstimateInListWithNegation(
        CatalogTable table,
        ColumnInListPredicate inList,
        double tableRows,
        CardinalityModelOptions options,
        CatalogStatisticsInfo? statOverride = null)
    {
        if (!inList.IsNot)
        {
            return EstimateInList(table, inList, tableRows, options, statOverride);
        }

        if (!inList.HasUnknownVariables && inList.Values.Any(v => v is null))
        {
            return 0.0;
        }

        if (inList.HasUnknownVariables)
        {
            if (inList.Values.Count == 0)
            {
                return 1.0;
            }

            var neqTerms = new double[inList.Values.Count];
            var neqSel = EstimateComparison(
                table,
                new ColumnComparisonPredicate(inList.ColumnName, ComparisonOperator.NotEqual, null, IsUnknownVariable: true),
                tableRows,
                options,
                statOverride);
            Array.Fill(neqTerms, neqSel);
            return CombineAnd(neqTerms, options);
        }

        var stat = ResolveHistogram(table, inList.ColumnName, statOverride, tableRows, options);
        if (stat is null)
        {
            var distinctCount = CountDistinctConstants(inList.Values);
            if (distinctCount == 0)
            {
                return 1.0;
            }

            if (options.Estimator == CardinalityEstimator.New)
            {
                return CardinalityConstants.ClampSelectivity(1.0 - 0.7 * 0.7 * Math.Pow(0.91, distinctCount - 1));
            }

            if (distinctCount == 1)
            {
                return EstimateNoStatsComparison(table, inList.ColumnName, ComparisonOperator.NotEqual, tableRows, options);
            }

            var exponent = (1.0 - Math.Pow(0.25, distinctCount)) / 3.0;
            return CardinalityConstants.ClampSelectivity(Math.Pow(Math.Max(1.0, tableRows), -exponent));
        }

        var nullProb = HistogramEvaluator.NullProbability(stat, tableRows);
        var positiveSel = EstimateInList(table, inList, tableRows, options, statOverride);
        return CardinalityConstants.ClampSelectivity(1.0 - positiveSel - nullProb);
    }

    private static double EstimateInList(
        CatalogTable table,
        ColumnInListPredicate inList,
        double tableRows,
        CardinalityModelOptions options,
        CatalogStatisticsInfo? statOverride = null)
    {
        if (inList.Values.Count == 0)
        {
            return 0.0;
        }

        if (inList.HasUnknownVariables)
        {
            var unknownTerms = new double[inList.Values.Count];
            var unknownEq = EstimateUnknownEquality(
                ResolveHistogram(table, inList.ColumnName, statOverride, tableRows, options),
                tableRows,
                options);
            Array.Fill(unknownTerms, unknownEq);
            return CombineOr(unknownTerms, options);
        }

        var stat = ResolveHistogram(table, inList.ColumnName, statOverride, tableRows, options);
        if (stat is not null)
        {
            return HistogramEvaluator.EvaluateInList(stat, inList.Values, tableRows, options);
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
        CardinalityModelOptions options,
        CatalogStatisticsInfo? statOverride = null)
    {
        if (table.FindColumn(nullPred.ColumnName) is { IsNullable: false })
        {
            return nullPred.IsNotNull ? 1.0 : 0.0;
        }

        var stat = ResolveHistogram(table, nullPred.ColumnName, statOverride, tableRows, options);
        if (stat is null || stat.HistogramSteps.Count == 0)
        {
            if (nullPred.IsNotNull)
            {
                return options.Estimator == CardinalityEstimator.Legacy
                    ? CardinalityConstants.ClampSelectivity(1.0 - NoStatsEqualitySelectivity(tableRows, options))
                    : CardinalityConstants.SelectivityNotEqual;
            }

            return NoStatsEqualitySelectivity(tableRows, options);
        }

        return HistogramEvaluator.EvaluateNullCheck(stat, nullPred.IsNotNull, tableRows);
    }

    private static double EstimateLikeWithNegation(
        CatalogTable table,
        ColumnLikePredicate likePred,
        double tableRows,
        CardinalityModelOptions options,
        CatalogStatisticsInfo? statOverride = null)
    {
        var positiveSel = EstimateLike(table, likePred, tableRows, options, statOverride);
        if (!likePred.IsNot)
        {
            return positiveSel;
        }

        var stat = ResolveHistogram(table, likePred.ColumnName, statOverride, tableRows, options);
        var nullProb = stat is not null ? HistogramEvaluator.NullProbability(stat, tableRows) : 0.0;
        return CardinalityConstants.ClampSelectivity(1.0 - positiveSel - nullProb);
    }

    private static double EstimateLike(
        CatalogTable table,
        ColumnLikePredicate likePred,
        double tableRows,
        CardinalityModelOptions options,
        CatalogStatisticsInfo? statOverride = null)
    {
        var stat = ResolveHistogram(table, likePred.ColumnName, statOverride, tableRows, options);
        if (!likePred.IsUnknownPattern && likePred.Pattern is not null)
        {
            if (likePred.Pattern.Length > 0 && likePred.Pattern.All(c => c == '%'))
            {
                var nullProb = stat is not null ? HistogramEvaluator.NullProbability(stat, tableRows) : 0.0;
                return CardinalityConstants.ClampSelectivity(1.0 - nullProb);
            }

            if (likePred.Pattern.IndexOfAny(['%', '_', '[']) < 0)
            {
                if (stat is not null)
                {
                    return HistogramEvaluator.EvaluateEquality(stat, likePred.Pattern, tableRows, options);
                }

                return options.Estimator == CardinalityEstimator.New ? CardinalityConstants.SelectivityLike : 0.1;
            }

            if (TryExtractLiteralPrefix(likePred.Pattern, out var prefix) && stat is not null)
            {
                var upper = NextPrefix(prefix);
                var intervalSel = Engine.Cardinality.EngineHistogramCalculator.EvaluateInterval(stat, prefix, true, upper, false, tableRows, options, ColumnTypeByName(table, likePred.ColumnName));
                var hasTrailingResidual = prefix.Length + 1 < likePred.Pattern.Length || likePred.Pattern[prefix.Length] != '%';
                return hasTrailingResidual
                    ? CardinalityConstants.ClampSelectivity(intervalSel * CardinalityConstants.SelectivityLike)
                    : intervalSel;
            }
        }

        if (options.Estimator == CardinalityEstimator.New)
        {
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
        var colMaxLen = table.FindColumn(likePred.ColumnName)?.Type?.Length;
        if (colMaxLen is > 0 && literalChars > colMaxLen.Value)
        {
            return 0.0;
        }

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
        var i = -1;
        while (++i < pattern.Length)
        {
            var ch = pattern[i];
            var closeIdx = ch == '[' ? pattern.IndexOf(']', i + 1) : -1;
            if (ch == '%' || ch == '_' || closeIdx > i)
            {
                i = Math.Max(i, closeIdx);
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

    internal static string? NextPrefix(string prefix)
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

        if (!TryNormalizeAndConjuncts(children, out var merged))
        {
            return 0.0;
        }

        if (merged.Count == 0)
        {
            return 1.0;
        }

        var uniqueCap = HasUniqueKeyEquality(table, merged, options)
            ? CardinalityConstants.ClampSelectivity(1.0 / tableRows)
            : 1.0;

        if (HistogramEvaluator.TryFindMatchingFilteredStatistics(table, merged, options, out var filteredStat, out var remainingConjuncts)
            && filteredStat is not null)
        {
            var filteredRows = HistogramEvaluator.TotalHistogramRows(filteredStat, tableRows);
            var filteredBaseSel = CardinalityConstants.ClampSelectivity(filteredRows / tableRows);
            var statFilterPred = filteredStat.FilterDefinition is not null
                ? FilterDefinitionParser.ParseFilterDefinition(filteredStat.FilterDefinition, table)
                : null;
            IReadOnlyList<IFilterPredicate> statFilterConjuncts = statFilterPred switch
            {
                AndFilterPredicate af => af.Children,
                not null => [statFilterPred],
                _ => [],
            };
            var keyCol = filteredStat.KeyColumns[0];
            var keyConjuncts = new List<double>();
            var otherConjuncts = new List<double>();
            foreach (var rem in remainingConjuncts)
            {
                if (TargetsColumn(rem, keyCol))
                {
                    keyConjuncts.Add(EstimateSelectivityWithStat(table, rem, filteredRows, options, filteredStat));
                }
                else
                {
                    var remSel = EstimateSelectivityWithStat(table, rem, tableRows, options, statOverride: null);
                    var subsumedStatConj = statFilterConjuncts.FirstOrDefault(sc => FilterPredicateSubsumption.ConjunctSubsumes(rem, sc, table));
                    if (subsumedStatConj is not null)
                    {
                        var statConjSel = EstimateSelectivityWithStat(table, subsumedStatConj, tableRows, options, statOverride: null);
                        if (statConjSel > 0.0)
                        {
                            remSel = Math.Clamp(remSel / statConjSel, 0.0, 1.0);
                        }
                    }

                    otherConjuncts.Add(remSel);
                }
            }

            var keyCombined = keyConjuncts.Count == 0 ? 1.0 : CombineAnd(keyConjuncts, options);
            var jointFilteredSel = CardinalityConstants.ClampSelectivity(filteredBaseSel * keyCombined);
            if (otherConjuncts.Count == 0)
            {
                return Math.Min(uniqueCap, jointFilteredSel);
            }

            if (options.FilterStrategy == FilterCombinationStrategy.MinSelectivity)
            {
                var minSel = jointFilteredSel;
                foreach (var otherSel in otherConjuncts.Where(otherSel => otherSel < minSel))
                {
                    minSel = otherSel;
                }

                return Math.Min(uniqueCap, CardinalityConstants.ClampSelectivity(minSel));
            }

            double adjusted;
            if (options.FilterStrategy == FilterCombinationStrategy.ExponentialBackoff)
            {
                adjusted = CombineAnd([jointFilteredSel, .. otherConjuncts], options);
            }
            else
            {
                adjusted = jointFilteredSel;
                foreach (var otherSel in otherConjuncts)
                {
                    adjusted *= otherSel;
                }
            }

            return Math.Min(uniqueCap, CardinalityConstants.ClampSelectivity(adjusted));
        }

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

    private static bool TargetsColumn(IFilterPredicate predicate, string columnName) => predicate switch
    {
        ColumnComparisonPredicate cmp => string.Equals(cmp.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnBetweenPredicate btw => string.Equals(btw.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnInListPredicate inList => string.Equals(inList.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnNullPredicate nullPred => string.Equals(nullPred.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnLikePredicate likePred => string.Equals(likePred.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static bool IsNoStatsEqualityGuess(CatalogTable table, IFilterPredicate predicate) =>
        predicate is ColumnComparisonPredicate { Operator: ComparisonOperator.Equal } cmp
        && !IsSingleColumnUniqueKey(table, cmp.ColumnName)
        && HistogramEvaluator.FindLeadingColumnStatistics(table, cmp.ColumnName) is null;

    internal static double LegacyGuessedEqualitySelectivity(int count, double tableRows)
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
        double tableRows,
        CardinalityModelOptions options,
        CatalogStatisticsInfo? statOverride = null)
    {
        if (children.Count == 0)
        {
            return 0.0;
        }

        if (TryMergeSameColumnOrEqualities(children, out var mergedIn))
        {
            return EstimateSelectivityWithStat(table, mergedIn, tableRows, options, statOverride);
        }

        var intervalsByCol = new Dictionary<string, List<ScalarInterval>>(StringComparer.OrdinalIgnoreCase);
        var isNullByCol = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var otherSelectivities = new List<double>();
        foreach (var child in children)
        {
            if (TryExtractConstantInterval(child, out var colName, out var interval))
            {
                if (!intervalsByCol.TryGetValue(colName, out var list))
                {
                    list = [];
                    intervalsByCol[colName] = list;
                }

                list.Add(interval);
            }
            else if (child is ColumnInListPredicate { IsNot: false, HasUnknownVariables: false } inList && inList.Values.Count > 0)
            {
                if (!intervalsByCol.TryGetValue(inList.ColumnName, out var list))
                {
                    list = [];
                    intervalsByCol[inList.ColumnName] = list;
                }

                foreach (var val in inList.Values.Where(val => val is not null))
                {
                    list.Add(new ScalarInterval(val, true, val, true));
                }
            }
            else if (child is ColumnNullPredicate { IsNotNull: false } isNullPred)
            {
                isNullByCol.Add(isNullPred.ColumnName);
            }
            else
            {
                otherSelectivities.Add(EstimateSelectivityWithStat(table, child, tableRows, options, statOverride));
            }
        }

        foreach (var (colName, intervals) in intervalsByCol)
        {
            double colNonNullSel;
            if (intervals.Count == 0)
            {
                colNonNullSel = 0.0;
            }
            else if (intervals.Count == 1)
            {
                colNonNullSel = EstimateSelectivityWithStat(table, IntervalToPredicate(colName, intervals[0]), tableRows, options, statOverride);
            }
            else
            {
                var mergedIntervals = MergeSortedIntervals(intervals, StringOrderComparison(table, colName));
                var sumSel = 0.0;
                foreach (var mergedInterval in mergedIntervals)
                {
                    sumSel += EstimateSelectivityWithStat(table, IntervalToPredicate(colName, mergedInterval), tableRows, options, statOverride);
                }

                var colStat = statOverride ?? HistogramEvaluator.FindLeadingColumnStatistics(table, colName);
                var maxNonNull = colStat is not null ? 1.0 - HistogramEvaluator.NullProbability(colStat, tableRows) : 1.0;
                colNonNullSel = Math.Min(maxNonNull, CardinalityConstants.ClampSelectivity(sumSel));
            }

            if (isNullByCol.Remove(colName))
            {
                var nullSel = EstimateSelectivityWithStat(table, new ColumnNullPredicate(colName, IsNotNull: false), tableRows, options, statOverride);
                otherSelectivities.Add(CardinalityConstants.ClampSelectivity(colNonNullSel + nullSel));
            }
            else
            {
                otherSelectivities.Add(colNonNullSel);
            }
        }

        foreach (var colName in isNullByCol)
        {
            otherSelectivities.Add(EstimateSelectivityWithStat(table, new ColumnNullPredicate(colName, IsNotNull: false), tableRows, options, statOverride));
        }

        return otherSelectivities.Count == 1 ? otherSelectivities[0] : CombineOr(otherSelectivities, options);
    }

    internal readonly record struct ScalarInterval(object? Low, bool LowInclusive, object? High, bool HighInclusive);

    private static bool TryExtractConstantInterval(IFilterPredicate predicate, out string columnName, out ScalarInterval interval)
    {
        switch (predicate)
        {
            case ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null, IsDistinctFrom: false } cmp
                when cmp.Operator != ComparisonOperator.NotEqual:
                columnName = cmp.ColumnName;
                interval = cmp.Operator switch
                {
                    ComparisonOperator.Equal => new ScalarInterval(cmp.ConstantValue, true, cmp.ConstantValue, true),
                    ComparisonOperator.GreaterThan => new ScalarInterval(cmp.ConstantValue, false, null, false),
                    ComparisonOperator.GreaterThanOrEqual => new ScalarInterval(cmp.ConstantValue, true, null, false),
                    ComparisonOperator.LessThan => new ScalarInterval(null, false, cmp.ConstantValue, false),
                    ComparisonOperator.LessThanOrEqual => new ScalarInterval(null, false, cmp.ConstantValue, true),
                    _ => default,
                };
                return true;
            case ColumnBetweenPredicate { IsUnknownVariable: false, LowValue: not null, HighValue: not null } btw:
                columnName = btw.ColumnName;
                interval = new ScalarInterval(btw.LowValue, btw.LowInclusive, btw.HighValue, btw.HighInclusive);
                return true;
            default:
                columnName = string.Empty;
                interval = default;
                return false;
        }
    }

    private static int CompareByLowBound(ScalarInterval a, ScalarInterval b, Comparison<object?> compare)
    {
        if (a.Low is null || b.Low is null)
        {
            return (a.Low is null ? 0 : 1) - (b.Low is null ? 0 : 1);
        }

        var cmp = compare(a.Low, b.Low);
        if (cmp != 0 || a.LowInclusive == b.LowInclusive)
        {
            return cmp;
        }

        return a.LowInclusive ? -1 : 1;
    }

    internal static List<ScalarInterval> MergeSortedIntervals(List<ScalarInterval> intervals, Comparison<object?>? compare = null)
    {
        compare ??= HistogramEvaluator.CompareKeys;
        intervals.Sort((a, b) => CompareByLowBound(a, b, compare));

        var merged = new List<ScalarInterval>(intervals.Count) { intervals[0] };
        for (var i = 1; i < intervals.Count; i++)
        {
            var prev = merged[^1];
            var curr = intervals[i];
            if (IntervalsOverlapOrTouch(prev, curr, compare))
            {
                merged[^1] = UnionIntervals(prev, curr, compare);
            }
            else
            {
                merged.Add(curr);
            }
        }

        return merged;
    }

    private static bool IntervalsOverlapOrTouch(ScalarInterval left, ScalarInterval right, Comparison<object?> compare)
    {
        if (left.High is null || right.Low is null)
        {
            return true;
        }

        var cmp = compare(left.High, right.Low);
        return cmp > 0 || (cmp == 0 && (left.HighInclusive || right.LowInclusive));
    }

    private static ScalarInterval UnionIntervals(ScalarInterval left, ScalarInterval right, Comparison<object?> compare)
    {
        if (left.High is null || right.High is null)
        {
            return new ScalarInterval(left.Low, left.LowInclusive, null, false);
        }

        var cmp = compare(left.High, right.High);
        if (cmp > 0)
        {
            return left;
        }

        if (cmp < 0)
        {
            return new ScalarInterval(left.Low, left.LowInclusive, right.High, right.HighInclusive);
        }

        return new ScalarInterval(left.Low, left.LowInclusive, left.High, left.HighInclusive || right.HighInclusive);
    }

    private static IFilterPredicate IntervalToPredicate(string columnName, ScalarInterval interval)
    {
        if (interval.Low is null && interval.High is null)
        {
            return new ColumnNullPredicate(columnName, IsNotNull: true);
        }

        if (interval.Low is not null && interval.High is not null)
        {
            if (interval.LowInclusive && interval.HighInclusive && HistogramEvaluator.CompareKeys(interval.Low, interval.High) == 0)
            {
                return new ColumnComparisonPredicate(columnName, ComparisonOperator.Equal, interval.Low, IsUnknownVariable: false);
            }

            return new ColumnBetweenPredicate(columnName, interval.Low, interval.High, IsUnknownVariable: false, interval.LowInclusive, interval.HighInclusive);
        }

        if (interval.Low is not null)
        {
            return new ColumnComparisonPredicate(
                columnName,
                interval.LowInclusive ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan,
                interval.Low,
                IsUnknownVariable: false);
        }

        return new ColumnComparisonPredicate(
            columnName,
            interval.HighInclusive ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan,
            interval.High,
            IsUnknownVariable: false);
    }

    private static bool TryMergeSameColumnOrEqualities(IReadOnlyList<IFilterPredicate> children, out ColumnInListPredicate inList)
    {
        inList = null!;
        if (children.Count < 20)
        {
            return false;
        }

        string? columnName = null;
        var values = new List<object?>(children.Count);
        var hasUnknown = false;
        foreach (var child in children)
        {
            if (child is not ColumnComparisonPredicate { Operator: ComparisonOperator.Equal } cmp
                || (cmp.IsDistinctFrom && !cmp.IsUnknownVariable && cmp.ConstantValue is null))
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

    private static bool TryNormalizeAndConjuncts(IReadOnlyList<IFilterPredicate> children, out List<IFilterPredicate> normalized)
    {
        normalized = [];
        var flat = new List<IFilterPredicate>();
        foreach (var child in children)
        {
            flat.AddRange(FilterPredicateSubsumption.FlattenAndConjuncts(child));
        }

        var remaining = new List<IFilterPredicate>();
        var lowerBounds = new Dictionary<string, (ComparisonOperator Op, object? Value)>(StringComparer.OrdinalIgnoreCase);
        var upperBounds = new Dictionary<string, (ComparisonOperator Op, object? Value)>(StringComparer.OrdinalIgnoreCase);
        var equalities = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var nullChecks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        foreach (var child in flat)
        {
            if (child is ColumnNullPredicate nullPred)
            {
                if (nullChecks.TryGetValue(nullPred.ColumnName, out var prevIsNotNull))
                {
                    if (prevIsNotNull != nullPred.IsNotNull)
                    {
                        return false;
                    }
                }
                else
                {
                    nullChecks[nullPred.ColumnName] = nullPred.IsNotNull;
                }

                continue;
            }

            if (child is ColumnComparisonPredicate { IsUnknownVariable: false, Operator: ComparisonOperator.NotEqual, IsDistinctFrom: true, ConstantValue: null } distinctNullCmp)
            {
                if (nullChecks.TryGetValue(distinctNullCmp.ColumnName, out var prevNullCheck))
                {
                    if (!prevNullCheck)
                    {
                        return false;
                    }
                }
                else
                {
                    nullChecks[distinctNullCmp.ColumnName] = true;
                }

                continue;
            }

            if (child is ColumnComparisonPredicate { IsUnknownVariable: false, Operator: ComparisonOperator.Equal } eqCmp)
            {
                if (eqCmp.ConstantValue is null)
                {
                    if (!eqCmp.IsDistinctFrom)
                    {
                        return false;
                    }

                    if (nullChecks.TryGetValue(eqCmp.ColumnName, out var prevNullCheck))
                    {
                        if (prevNullCheck)
                        {
                            return false;
                        }
                    }
                    else
                    {
                        nullChecks[eqCmp.ColumnName] = false;
                    }

                    continue;
                }

                if (equalities.TryGetValue(eqCmp.ColumnName, out var prevVal))
                {
                    if (HistogramEvaluator.CompareKeys(eqCmp.ConstantValue, prevVal) != 0)
                    {
                        return false;
                    }
                }
                else
                {
                    equalities[eqCmp.ColumnName] = eqCmp.ConstantValue;
                }

                continue;
            }

            if (child is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } cmp
                && cmp.Operator is ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual)
            {
                if (!lowerBounds.TryGetValue(cmp.ColumnName, out var existing)
                    || IsTighterLowerBound(cmp.Operator, cmp.ConstantValue, existing.Op, existing.Value))
                {
                    lowerBounds[cmp.ColumnName] = (cmp.Operator, cmp.ConstantValue);
                }

                continue;
            }

            if (child is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } cmpHi
                && cmpHi.Operator is ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual)
            {
                if (!upperBounds.TryGetValue(cmpHi.ColumnName, out var existing)
                    || IsTighterUpperBound(cmpHi.Operator, cmpHi.ConstantValue, existing.Op, existing.Value))
                {
                    upperBounds[cmpHi.ColumnName] = (cmpHi.Operator, cmpHi.ConstantValue);
                }

                continue;
            }

            if (child is ColumnBetweenPredicate { IsUnknownVariable: false, LowValue: not null, HighValue: not null } btw)
            {
                var lowOp = btw.LowInclusive ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan;
                var highOp = btw.HighInclusive ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan;
                if (!lowerBounds.TryGetValue(btw.ColumnName, out var existingLow)
                    || IsTighterLowerBound(lowOp, btw.LowValue, existingLow.Op, existingLow.Value))
                {
                    lowerBounds[btw.ColumnName] = (lowOp, btw.LowValue);
                }

                if (!upperBounds.TryGetValue(btw.ColumnName, out var existingHigh)
                    || IsTighterUpperBound(highOp, btw.HighValue, existingHigh.Op, existingHigh.Value))
                {
                    upperBounds[btw.ColumnName] = (highOp, btw.HighValue);
                }

                continue;
            }

            remaining.Add(child);
        }

        foreach (var (col, isNotNull) in nullChecks)
        {
            if (!isNotNull)
            {
                if (equalities.ContainsKey(col) || lowerBounds.ContainsKey(col) || upperBounds.ContainsKey(col))
                {
                    return false;
                }

                if (remaining.Any(r => IsNullRejectingForColumn(r, col)))
                {
                    return false;
                }

                remaining.Add(new ColumnNullPredicate(col, IsNotNull: false));
            }
            else
            {
                var alreadyImplied = equalities.ContainsKey(col)
                    || lowerBounds.ContainsKey(col)
                    || upperBounds.ContainsKey(col)
                    || remaining.Any(r => IsNullRejectingForColumn(r, col));
                if (!alreadyImplied)
                {
                    remaining.Add(new ColumnNullPredicate(col, IsNotNull: true));
                }
            }
        }

        foreach (var (col, eqVal) in equalities)
        {
            if (lowerBounds.Remove(col, out var lower))
            {
                var cmp = HistogramEvaluator.CompareKeys(eqVal, lower.Value);
                if (cmp < 0 || (cmp == 0 && lower.Op == ComparisonOperator.GreaterThan))
                {
                    return false;
                }
            }

            if (upperBounds.Remove(col, out var upper))
            {
                var cmp = HistogramEvaluator.CompareKeys(eqVal, upper.Value);
                if (cmp > 0 || (cmp == 0 && upper.Op == ComparisonOperator.LessThan))
                {
                    return false;
                }
            }

            for (var i = remaining.Count - 1; i >= 0; i--)
            {
                if (remaining[i] is ColumnComparisonPredicate { IsUnknownVariable: false, Operator: ComparisonOperator.NotEqual } neq
                    && string.Equals(neq.ColumnName, col, StringComparison.OrdinalIgnoreCase))
                {
                    if (neq.ConstantValue is not null && HistogramEvaluator.CompareKeys(eqVal, neq.ConstantValue) == 0)
                    {
                        return false;
                    }

                    remaining.RemoveAt(i);
                }
            }

            remaining.Add(new ColumnComparisonPredicate(col, ComparisonOperator.Equal, eqVal, IsUnknownVariable: false));
        }

        var notEqualByCol = new Dictionary<string, List<object?>>(StringComparer.OrdinalIgnoreCase);
        var notEqualIndices = new HashSet<int>();
        for (var i = 0; i < remaining.Count; i++)
        {
            if (remaining[i] is ColumnComparisonPredicate { IsUnknownVariable: false, Operator: ComparisonOperator.NotEqual, IsDistinctFrom: false, ConstantValue: not null } neq)
            {
                if (!notEqualByCol.TryGetValue(neq.ColumnName, out var vals))
                {
                    vals = [];
                    notEqualByCol[neq.ColumnName] = vals;
                }

                if (!vals.Any(v => HistogramEvaluator.CompareKeys(v, neq.ConstantValue) == 0))
                {
                    vals.Add(neq.ConstantValue);
                }

                notEqualIndices.Add(i);
            }
            else if (remaining[i] is ColumnInListPredicate { IsNot: true, HasUnknownVariables: false } notIn)
            {
                if (!notEqualByCol.TryGetValue(notIn.ColumnName, out var vals))
                {
                    vals = [];
                    notEqualByCol[notIn.ColumnName] = vals;
                }

                foreach (var v in notIn.Values.Where(v => v is not null && !vals.Any(existing => HistogramEvaluator.CompareKeys(existing, v) == 0)))
                {
                    vals.Add(v);
                }

                notEqualIndices.Add(i);
            }
        }

        foreach (var (col, excluded) in notEqualByCol)
        {
            for (var eIdx = excluded.Count - 1; eIdx >= 0; eIdx--)
            {
                var exVal = excluded[eIdx];
                if (lowerBounds.TryGetValue(col, out var lb))
                {
                    var cmp = HistogramEvaluator.CompareKeys(exVal, lb.Value);
                    if (cmp < 0)
                    {
                        excluded.RemoveAt(eIdx);
                        continue;
                    }

                    if (cmp == 0)
                    {
                        if (lb.Op == ComparisonOperator.GreaterThanOrEqual)
                        {
                            lowerBounds[col] = (ComparisonOperator.GreaterThan, lb.Value);
                        }

                        excluded.RemoveAt(eIdx);
                        continue;
                    }
                }

                if (upperBounds.TryGetValue(col, out var ub))
                {
                    var cmp = HistogramEvaluator.CompareKeys(exVal, ub.Value);
                    if (cmp > 0)
                    {
                        excluded.RemoveAt(eIdx);
                        continue;
                    }

                    if (cmp == 0)
                    {
                        if (ub.Op == ComparisonOperator.LessThanOrEqual)
                        {
                            upperBounds[col] = (ComparisonOperator.LessThan, ub.Value);
                        }

                        excluded.RemoveAt(eIdx);
                    }
                }
            }
        }

        foreach (var (col, lower) in lowerBounds)
        {
            if (upperBounds.Remove(col, out var upper))
            {
                var cmp = HistogramEvaluator.CompareKeys(lower.Value, upper.Value);
                if (cmp > 0 || (cmp == 0 && (lower.Op == ComparisonOperator.GreaterThan || upper.Op == ComparisonOperator.LessThan)))
                {
                    return false;
                }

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

        if (notEqualIndices.Count > 0)
        {
            var compacted = new List<IFilterPredicate>(remaining.Count);
            for (var i = 0; i < remaining.Count; i++)
            {
                if (!notEqualIndices.Contains(i))
                {
                    compacted.Add(remaining[i]);
                }
            }

            foreach (var (col, vals) in notEqualByCol)
            {
                if (vals.Count == 1)
                {
                    compacted.Add(new ColumnComparisonPredicate(col, ComparisonOperator.NotEqual, vals[0], IsUnknownVariable: false));
                }
                else if (vals.Count >= 2)
                {
                    compacted.Add(new ColumnInListPredicate(col, vals, HasUnknownVariables: false, IsNot: true));
                }
            }

            remaining = compacted;
        }

        normalized = remaining;
        return true;
    }

    private static bool IsNullRejectingForColumn(IFilterPredicate predicate, string columnName) => predicate switch
    {
        ColumnComparisonPredicate cmp => string.Equals(cmp.ColumnName, columnName, StringComparison.OrdinalIgnoreCase)
            && (!cmp.IsDistinctFrom
                || (cmp.Operator == ComparisonOperator.Equal && !cmp.IsUnknownVariable && cmp.ConstantValue is not null)
                || (cmp.Operator == ComparisonOperator.NotEqual && !cmp.IsUnknownVariable && cmp.ConstantValue is null)),
        ColumnBetweenPredicate btw => string.Equals(btw.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnInListPredicate inList => string.Equals(inList.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        ColumnLikePredicate likePred => string.Equals(likePred.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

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

    private static bool IsOutsideHistogram(CatalogTable table, ColumnComparisonPredicate predicate)
    {
        if (predicate.IsUnknownVariable || predicate.ConstantValue is null)
        {
            return false;
        }

        var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, predicate.ColumnName);
        return stat is not null && !HistogramEvaluator.IsValueInHistogramRange(stat, predicate.ConstantValue);
    }

    private static bool HasUniqueKeyEquality(CatalogTable table, List<IFilterPredicate> predicates, CardinalityModelOptions options)
    {
        var checkOob = options.EffectiveCompatibilityLevel >= 160 || options.QueryOptimizerHotfixesEnabled;
        var equalityCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in predicates.OfType<ColumnComparisonPredicate>())
        {
            if (p.Operator != ComparisonOperator.Equal || (!p.IsUnknownVariable && p.ConstantValue is null))
            {
                continue;
            }

            if (checkOob && IsOutsideHistogram(table, p))
            {
                continue;
            }

            equalityCols.Add(p.ColumnName);
        }

        if (equalityCols.Count == 0)
        {
            return false;
        }

        var combined = predicates.Count == 1 ? predicates[0] : new AndFilterPredicate(predicates);
        return table.Indexes.Any(idx =>
            idx.IsUnique
            && !idx.IsDisabled
            && (!idx.IsFiltered || FilterPredicateSubsumption.MatchesFilterDefinition(combined, idx.FilterDefinition, table))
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

        if (options.Estimator == CardinalityEstimator.New && eqPreds.Count != predicates.Count)
        {
            return false;
        }

        var densityMatch = HistogramEvaluator.FindMultiColumnDensityWithLead(table, cols);
        var matchedEqPreds = eqPreds;
        if (options.Estimator == CardinalityEstimator.Legacy
            && (densityMatch is null || densityMatch.Value.Density <= 0)
            && cols.Count > 2)
        {
            var foundSubset = false;
            for (var i = 0; i < cols.Count && !foundSubset; i++)
            {
                for (var j = i + 1; j < cols.Count && !foundSubset; j++)
                {
                    var pair = new List<string> { cols[i], cols[j] };
                    if (HistogramEvaluator.FindMultiColumnDensityWithLead(table, pair) is { Density: > 0 } pairMatch)
                    {
                        densityMatch = pairMatch;
                        matchedEqPreds = eqPreds.Where(p => pair.Contains(p.ColumnName, StringComparer.OrdinalIgnoreCase)).ToList();
                        foundSubset = true;
                    }
                }
            }
        }

        if (densityMatch is not { Density: > 0 } resolvedMatch)
        {
            return false;
        }

        var resolvedDensity = resolvedMatch.Density;

        if (options.Estimator == CardinalityEstimator.New
            && options.EffectiveCompatibilityLevel < 130
            && !options.QueryOptimizerHotfixesEnabled)
        {
            return false;
        }

        var individualSels = matchedEqPreds.Select(p => EstimateComparison(table, p, tableRows, options)).ToList();
        double? leadDensity = null;
        double? leadSel = null;
        if (options.Estimator == CardinalityEstimator.Legacy)
        {
            var leadIndex = matchedEqPreds.FindIndex(p => string.Equals(p.ColumnName, resolvedMatch.LeadingColumn, StringComparison.OrdinalIgnoreCase));
            if (leadIndex < 0)
            {
                leadIndex = 0;
            }

            leadSel = individualSels[leadIndex];
            leadDensity = HistogramEvaluator.FindMultiColumnDensity(table, [matchedEqPreds[leadIndex].ColumnName]);
        }

        var eqCombined = CombineMultiColumnEqualitySelectivities(individualSels, resolvedDensity, leadDensity, leadSel, options);

        var remaining = predicates.Where(p => !matchedEqPreds.Contains(p)).ToList();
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

    internal static double CombineMultiColumnEqualitySelectivities(
        IReadOnlyList<double> eqSels,
        double resolvedDensity,
        double? leadDensity,
        double? leadSel,
        CardinalityModelOptions options)
    {
        if (options.Estimator == CardinalityEstimator.Legacy)
        {
            if (leadDensity is > 0.0 && leadSel is { } lead)
            {
                var condFactor = Math.Clamp(resolvedDensity / leadDensity.Value, 0.0, 1.0);
                return Math.Min(lead * condFactor, eqSels.Min());
            }

            return Math.Min(resolvedDensity, eqSels.Min());
        }

        if (options.FilterStrategy == FilterCombinationStrategy.Independence)
        {
            return resolvedDensity;
        }

        if (options.EffectiveCompatibilityLevel >= 140 || options.QueryOptimizerHotfixesEnabled)
        {
            var indep = CombineProduct(eqSels);
            var cappedDensity = Math.Min(resolvedDensity, eqSels.Min());
            return Math.Max(cappedDensity, indep);
        }

        return Math.Min(resolvedDensity, eqSels.Min());
    }
}
