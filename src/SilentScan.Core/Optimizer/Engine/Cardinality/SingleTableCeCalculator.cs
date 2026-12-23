using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public static class SingleTableCeCalculator
{
    public static (double EstimatedRows, EngineStatsState OutputStats) EstimateSelect(
        EngineStatsState inputStats,
        ScalarOp predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        ColRefEquivalenceClasses? equivalences = null)
    {
        ArgumentNullException.ThrowIfNull(inputStats);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(colRefs);
        ArgumentNullException.ThrowIfNull(options);

        var normalized = FilterSubsumptionEngine.Normalize(predicate, ColRefSet.From(inputStats.ColumnStats.Keys), colRefs, inputStats.Constraints, equivalences);
        if (normalized.IsContradiction)
        {
            var zeroRows = CardinalityConstants.ApplyRowFloor(0.0, options.DisableOneRowFloor);
            return (zeroRows, inputStats.ScaleRows(zeroRows, ConstraintProperty.Contradiction, byFilter: true));
        }

        var selectivity = EvaluateSelection(inputStats, normalized.Conjuncts, colRefs, options, out var filteredOutput);
        var estRows = CardinalityConstants.ApplyRowFloor(inputStats.RowCount * selectivity, options.DisableOneRowFloor);
        var predConstraints = ConstraintProperty.ExtractFromScalar(predicate, ColRefSet.From(inputStats.ColumnStats.Keys), equivalences, colRefs);
        var scaled = inputStats.ScaleRowsForFilter(estRows, predConstraints, predicate.UsedColRefs(), options, ParameterBoundColumnsOf(predicate));
        var carried = FilteredStatsCarry.Apply(inputStats, scaled, filteredOutput, predConstraints, colRefs, options);
        var recorded = WithColumnSelectivities(carried, inputStats, predicate, colRefs, options);
        var ordered = WithOrderedStringRanges(recorded, predicate, colRefs, equivalences);
        return (estRows, ordered.WithLegacyDensities(FilteredLegacyDensities(inputStats, ordered, predicate, selectivity, colRefs, options)));
    }

    private static DensityGroup? FilteredLegacyDensities(
        EngineStatsState input,
        EngineStatsState filtered,
        ScalarOp predicate,
        double selectivity,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.Legacy || input.LegacyDensities is null || input.RowCount <= 0.0)
        {
            return null;
        }

        var conjuncts = ScalarOp.FlattenConjuncts(predicate)
            .Select(static c => (Conjunct: c, Columns: c.UsedColRefs().ToList()))
            .Where(static c => c.Columns.Count > 0)
            .ToList();
        if (conjuncts.Exists(static c => c.Columns.Count != 1))
        {
            return null;
        }

        var columns = new List<ColRefId>();
        var histograms = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in conjuncts.GroupBy(static c => c.Columns[0]))
        {
            columns.Add(group.Key);
            if (!input.ColumnStats.TryGetValue(group.Key, out var info) || info.LeadingStats is not { HistogramSteps.Count: > 0 })
            {
                histograms[LegacyJoinDensity.Key(group.Key)] = double.NaN;
                continue;
            }

            var parts = group.Select(static c => c.Conjunct).ToList();
            var own = parts.Count == 1 ? parts[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(parts));
            try
            {
                histograms[LegacyJoinDensity.Key(group.Key)] = EstimateSelectivity(input, own, colRefs, options);
            }
            catch (UnmodeledEstimateException)
            {
                return null;
            }
        }

        return LegacyJoinDensity.Filtered(input, columns, filtered, histograms, selectivity);
    }

    private static EngineStatsState WithColumnSelectivities(
        EngineStatsState filtered,
        EngineStatsState input,
        ScalarOp predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.Legacy || !input.IsFilteredLeaf || input.MultiColDensities.Count == 0)
        {
            return filtered;
        }

        var conjuncts = ScalarOp.FlattenConjuncts(predicate)
            .Select(static c => (Conjunct: c, Columns: c.UsedColRefs().ToList()))
            .ToList();
        if (conjuncts.Exists(static c => c.Columns.Count != 1) || conjuncts.Select(static c => c.Columns[0]).Distinct().Count() < 2)
        {
            return filtered;
        }

        var selectivities = new Dictionary<ColRefId, double>();
        foreach (var group in conjuncts.GroupBy(static c => c.Columns[0]))
        {
            if (!input.ColumnStats.TryGetValue(group.Key, out var info) || info.LeadingStats is not { HistogramSteps.Count: > 0 })
            {
                selectivities[group.Key] = double.NaN;
                continue;
            }

            var parts = group.Select(static c => c.Conjunct).ToList();
            var own = parts.Count == 1 ? parts[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(parts));
            try
            {
                selectivities[group.Key] = EstimateSelectivity(input, own, colRefs, options);
            }
            catch (UnmodeledEstimateException)
            {
                return filtered;
            }
        }

        return filtered.WithFilterColumnSelectivities(selectivities);
    }

    private static EngineStatsState WithOrderedStringRanges(
        EngineStatsState stats,
        ScalarOp predicate,
        ColRefTable colRefs,
        ColRefEquivalenceClasses? equivalences)
    {
        var used = predicate.UsedColRefs();
        var columns = stats.ColumnStats.Values
            .Where(info => used.Contains(info.ColRef)
                && info.LeadingStats is { HistogramSteps.Count: > 0 }
                && colRefs.Get(info.ColRef).Type is { IsStringFamily: true })
            .ToList();
        if (columns.Count == 0)
        {
            return stats;
        }

        ConstraintProperty ordered;
        try
        {
            using (ConstraintValueOrder.Enter())
            {
                ordered = ConstraintProperty.ExtractFromScalar(predicate, ColRefSet.From(stats.ColumnStats.Keys), equivalences, colRefs);
            }
        }
        catch (UnmodeledEstimateException)
        {
            return stats;
        }

        var replaced = new List<ColRefStatInfo>();
        foreach (var info in columns)
        {
            var domain = ordered.GetDomain(info.ColRef);
            if (domain.Intervals.Count == 0
                || (domain.Intervals.Count == 1 && domain.Intervals[0].Low.IsNegativeInfinity && domain.Intervals[0].High.IsPositiveInfinity))
            {
                continue;
            }

            replaced.Add(info with { OrderedRange = info.OrderedRange is { } previous ? previous.Intersect(domain) : domain });
        }

        return stats.WithColumns(replaced);
    }

    private static HashSet<ColRefId> ParameterBoundColumnsOf(ScalarOp predicate)
    {
        var columns = new HashSet<ColRefId>();
        Collect(predicate);
        return columns;

        void Collect(ScalarOp op)
        {
            switch (op)
            {
                case ScaLogical { Operator: LogicalBoolOp.And } and:
                    foreach (var child in and.Children)
                    {
                        Collect(child);
                    }

                    break;
                case ScaComp { Left: ScaColRef leftColumn, Right: ScaParam }:
                    columns.Add(leftColumn.ColRef);
                    break;
                case ScaComp { Left: ScaParam, Right: ScaColRef rightColumn }:
                    columns.Add(rightColumn.ColRef);
                    break;
            }
        }
    }

    public static double EstimateSelectivity(
        EngineStatsState stats,
        ScalarOp predicate,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(colRefs);
        ArgumentNullException.ThrowIfNull(options);

        var normalized = FilterSubsumptionEngine.Normalize(predicate, ColRefSet.From(stats.ColumnStats.Keys), colRefs, stats.Constraints);
        if (normalized.IsContradiction)
        {
            return 0.0;
        }

        return EvaluateSelection(stats, normalized.Conjuncts, colRefs, options, out _);
    }

    private static double EvaluateSelection(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> conjuncts,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out LegacyFilteredOutput? filteredOutput) =>
        LegacyFilteredStatsSelector.TryEstimate(
            stats,
            conjuncts,
            colRefs,
            options,
            (state, list) => EvaluateEstimatedNormally(state, list, colRefs, options),
            out var selectivity,
            out filteredOutput)
            ? selectivity
            : EvaluateConjunctList(stats, conjuncts, colRefs, options);

    private static double EvaluateEstimatedNormally(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> conjuncts,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var predicate = conjuncts.Count == 1
            ? conjuncts[0]
            : new ScaLogical(LogicalBoolOp.And, EquatableList.From(conjuncts));
        var normalized = FilterSubsumptionEngine.Normalize(predicate, ColRefSet.From(stats.ColumnStats.Keys), colRefs, stats.Constraints);
        return normalized.IsContradiction ? 0.0 : EvaluateConjunctList(stats, normalized.Conjuncts, colRefs, options);
    }

    private static double EvaluateConjunctList(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> conjuncts,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (conjuncts.Count == 0)
        {
            return 1.0;
        }

        if (options.Estimator == CardinalityEstimator.Legacy)
        {
            conjuncts = conjuncts
                .SelectMany(static conjunct => conjunct is ScaInList { IsNot: true, Column: ScaColRef } list
                        && list.Values.Any(static value => value is ScaParam)
                        && list.Values.All(static value => value is ScaParam or ScaConst { IsNull: false })
                    ? (IEnumerable<ScalarOp>)ExpandInList(list).Children
                    : [conjunct])
                .Select(conjunct => LegacyRevertedComparison.Apply(conjunct, stats, colRefs))
                .ToList();
        }

        var fullPredicate = conjuncts.Count == 1
            ? conjuncts[0]
            : new ScaLogical(LogicalBoolOp.And, EquatableList.From(conjuncts));

        var delivery = FilteredStatsSelector.Deliver(stats, fullPredicate, colRefs, options);
        if (conjuncts.Count == 1 && !delivery.InUse)
        {
            return EvaluateSingle(stats, conjuncts[0], colRefs, options);
        }

        var summaryGroups = FindStringSummaryGroups(stats, conjuncts, isAnd: true);
        var rangeGroups = GroupRangeConjuncts(stats, conjuncts);
        foreach (var group in rangeGroups.Values)
        {
            RequireModelledStringOrder(stats, group.ColRef, group.Interval.Low, group.Interval.High);
        }

        var consumed = ResolveFilteredStatConsumption(conjuncts, delivery, options);

        var exclusionGroups = GroupExclusions(stats, conjuncts);
        var convertedExclusions = GroupConvertedExclusions(conjuncts, options);
        var expressionGroups = GroupExpressionRanges(stats, conjuncts, colRefs, options);
        var comparisonGroups = delivery.InUse ? new Dictionary<int, (int Leader, double Selectivity)>() : EngineFunctionalHistogram.GroupComparisons(stats, conjuncts, colRefs, options);
        var selectivities = new List<double>(conjuncts.Count);
        var kept = new List<ScalarOp>(conjuncts.Count);
        var sourcedColumns = new HashSet<ColRefId>();
        var counted = new List<(ScalarOp Conjunct, double Alone)>();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (consumed.Contains(i))
            {
                continue;
            }

            if (options.Estimator == CardinalityEstimator.Legacy
                && !TryGetSourcedColumn(conjuncts[i], delivery, out _, out _)
                && !summaryGroups.ContainsKey(i)
                && !exclusionGroups.ContainsKey(i)
                && !rangeGroups.ContainsKey(i)
                && !expressionGroups.ContainsKey(i)
                && IsCountedGuess(stats, conjuncts[i], colRefs, options))
            {
                counted.Add((conjuncts[i], EvaluateSingle(stats, conjuncts[i], colRefs, options)));
                continue;
            }

            if (TryGetSourcedColumn(conjuncts[i], delivery, out var sourced, out var source))
            {
                if (summaryGroups.ContainsKey(i) || exclusionGroups.ContainsKey(i) || !IsIntervalConjunct(conjuncts[i]))
                {
                    throw new UnmodeledEstimateException("A filtered statistic serves a conjunct that is not an interval on its column.");
                }

                var inRange = rangeGroups.TryGetValue(i, out var range);
                if (inRange && range!.Leader != i)
                {
                    continue;
                }

                if (!sourcedColumns.Add(sourced))
                {
                    throw new UnmodeledEstimateException("Several separate conjuncts on the column of a filtered statistic are not modelled.");
                }

                var conjunct = conjuncts[i];
                selectivities.Add(EvaluateFromFiltered(stats, sourced, source, scoped => inRange
                    ? EvaluateInterval(scoped, sourced, range!.Interval, colRefs, options)
                    : EvaluateSingle(scoped, conjunct, colRefs, options)));
                kept.Add(conjunct);
                continue;
            }

            if (summaryGroups.TryGetValue(i, out var summaryMembers))
            {
                if (summaryMembers[0] != i)
                {
                    continue;
                }

                selectivities.Add(EvaluateStringSummaryGroup(stats, conjuncts, summaryMembers, isAnd: true));
                kept.Add(conjuncts[i]);
                continue;
            }

            if (comparisonGroups.TryGetValue(i, out var comparisonGroup))
            {
                if (comparisonGroup.Leader != i)
                {
                    continue;
                }

                selectivities.Add(comparisonGroup.Selectivity);
                kept.Add(conjuncts[i]);
                continue;
            }

            if (exclusionGroups.TryGetValue(i, out var exclusions))
            {
                if (exclusions.Members[0] != i)
                {
                    continue;
                }

                selectivities.Add(EvaluateExclusions(stats, conjuncts, exclusions, colRefs, options));
                kept.Add(conjuncts[i]);
                continue;
            }

            if (convertedExclusions.TryGetValue(i, out var excluded))
            {
                if (excluded.Leader != i)
                {
                    continue;
                }

                selectivities.Add(ExcludedPointsGuess(excluded.Points));
                kept.Add(conjuncts[i]);
                continue;
            }

            if (rangeGroups.TryGetValue(i, out var group))
            {
                if (group.Leader != i)
                {
                    continue;
                }

                selectivities.Add(EvaluateInterval(stats, group.ColRef, group.Interval, colRefs, options));
                kept.Add(conjuncts[i]);
                continue;
            }

            if (expressionGroups.TryGetValue(i, out var expressionGroup))
            {
                if (expressionGroup.Leader != i)
                {
                    continue;
                }

                selectivities.Add(expressionGroup.Selectivity);
                kept.Add(conjuncts[i]);
                continue;
            }

            selectivities.Add(EvaluateSingle(stats, conjuncts[i], colRefs, options));
            kept.Add(conjuncts[i]);
        }

        var countedGuess = counted.Count == 0
            ? 1.0
            : GuessedColumnsSelectivity(stats.AggregateInput?.Groups ?? stats.GuessRows ?? stats.RowCount, counted.Count);
        if (delivery.InUse)
        {
            if (counted.Count > 0)
            {
                selectivities.Add(countedGuess);
                kept.Add(counted[0].Conjunct);
            }

            if (options.FilterStrategy == FilterCombinationStrategy.MinSelectivity)
            {
                return CombineMinimumBesideFilteredStat(selectivities, kept, delivery);
            }

            return CombineBesideFilteredStat(selectivities, stats, kept, delivery.FilterSelectivity, options);
        }

        var combined = kept.Count switch
        {
            0 => 1.0,
            1 => selectivities[0],
            _ => CombineConjunctSelectivities(selectivities, stats, kept, options),
        };
        if (counted.Count == 0)
        {
            return combined;
        }

        var smallestAlone = counted.Select(static entry => entry.Alone).Concat(selectivities).Min();
        return CardinalityConstants.ClampSelectivity(Math.Min(combined * countedGuess, smallestAlone));
    }

    private static bool IsCountedGuess(
        EngineStatsState stats,
        ScalarOp conjunct,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (conjunct is ScaLogical { Operator: LogicalBoolOp.Not, Children: [ScaComp negated] }
            && ComparesAColumnWithAnUnknownValue(stats, negated, colRefs))
        {
            conjunct = negated with { Operator = NegatedComparison(negated.Operator) };
        }

        if (conjunct is not ScaComp { Operator: ComparisonOperator.Equal or ComparisonOperator.NotEqual } comparison
            || comparison is { Operator: ComparisonOperator.NotEqual, IsNullSafe: true })
        {
            return false;
        }

        var (operand, other) = comparison switch
        {
            { Right: ScaConst { IsNull: false } or ScaParam } => (comparison.Left, comparison.Right),
            { Left: ScaConst { IsNull: false } or ScaParam } => (comparison.Right, comparison.Left),
            { Left: ScaColRef left, Right: ScaColRef right } when IsOuterReferenceComparison(stats, left.ColRef, right.ColRef, colRefs, byInstance: true) =>
                stats.ColumnStats.ContainsKey(left.ColRef)
                    ? (comparison.Left, (ScalarOp)new ScaParam(string.Empty, null))
                    : (comparison.Right, new ScaParam(string.Empty, null)),
            _ => ((ScalarOp?)null, comparison.Right),
        };
        if (operand is null)
        {
            return false;
        }

        if (stats.AggregateInput is not null && AggregateFilterEstimate.TrySelectivity(stats, conjunct, colRefs, options, out _))
        {
            return other is ScaParam;
        }

        return IsGuessedOperand(stats, operand, other, comparison.Operator, colRefs, options);
    }

    private static bool IsGuessedOperand(
        EngineStatsState stats,
        ScalarOp operand,
        ScalarOp other,
        ComparisonOperator op,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (operand is ScaColRef column)
        {
            var isBit = column.ColRef.Value >= 0 && column.ColRef.Value < colRefs.Count
                && colRefs.All[column.ColRef.Value].Type is { Category: SilentScan.Core.TypeInference.SqlTypeCategory.Bit };
            return !isBit
                && (!stats.ColumnStats.ContainsKey(column.ColRef) || (other is ScaParam && op == ComparisonOperator.NotEqual));
        }

        if (op == ComparisonOperator.NotEqual
            && (HiddenOperand(operand) is not null
                || (operand is ScaConvert { Child: ScaColRef converted } convert && IsStringColumnConvertedAway(converted.ColRef, convert, colRefs))))
        {
            return true;
        }

        var constant = other as ScaConst;
        if (operand is ScaConvert { MeasuredDensity: false, Child: ScaColRef kept } keptConvert && KeepsHistogramThrough(kept.ColRef, keptConvert, colRefs))
        {
            return IsGuessedOperand(stats, kept, other, op, colRefs, options);
        }

        if (operand is ScaIntrinsic function)
        {
            if (IntrinsicStatsInfo.PreservedColumn(function, colRefs) is { } preserved)
            {
                return IsGuessedOperand(stats, new ScaColRef(preserved), other, op, colRefs, options);
            }

            if (function.UsedColRefs().IsEmpty
                || (IntrinsicStatsInfo.IsNumericCheck(function) && constant?.Value is long or int)
                || (constant is not null && IntrinsicStatsInfo.BoundedRange(function) is { } range
                    && EngineFunctionalHistogram.TryRangeSelectivity(range.Low, range.High, [(op, constant.Value)], options, out _))
                || (constant?.Value is { } compared
                    && EngineFunctionalHistogram.TrySelectivity(stats, function, [(op, compared)], colRefs, options, out _))
                || CaseExpressionSelectivity.TrySelectivity(stats, new ScaComp(op, operand, other, false), colRefs, options, out _))
            {
                return false;
            }

            return IntrinsicStatsInfo.BoundedRange(function) is not null
                || IntrinsicStatsInfo.IsNotMonotone(function)
                || LegacyFunctionHistogram.Refuses(function, colRefs)
                || (constant is not null
                    && (EngineFunctionalHistogram.IsMonotone(function, colRefs) || function.FunctionName is "DATEADD"));
        }

        if (operand is not ScaArithmetic computed
            || constant?.Value is not { } value
            || EngineFunctionalHistogram.TrySelectivity(stats, computed, [(op, value)], colRefs, options, out _))
        {
            return false;
        }

        return op != ComparisonOperator.Equal
            || EngineFunctionalHistogram.LegacyDroppedHistogramColumn(computed, colRefs) is not { } dropped
            || !stats.ColumnStats.ContainsKey(dropped);
    }

    private static bool TryGetSourcedColumn(ScalarOp conjunct, FilteredStatsDelivery delivery, out ColRefId column, out FilteredColumnSource source)
    {
        column = default;
        source = null!;
        var columns = conjunct.UsedColRefs().ToList();
        if (!columns.Exists(delivery.Columns.ContainsKey))
        {
            return false;
        }

        if (columns.Count != 1)
        {
            throw new UnmodeledEstimateException("A filtered statistic serves a conjunct over several columns.");
        }

        column = columns[0];
        source = delivery.Columns[column];
        return true;
    }

    private static double EvaluateFromFiltered(
        EngineStatsState stats,
        ColRefId column,
        FilteredColumnSource source,
        Func<EngineStatsState, double> evaluate) =>
        source.IsExact
            ? source.Multiplier
            : CardinalityConstants.ClampSelectivity(evaluate(stats.ScopedToHistogram(column, source.Statistic)) * source.Multiplier);

    private static HashSet<int> ResolveFilteredStatConsumption(
        IReadOnlyList<ScalarOp> conjuncts,
        FilteredStatsDelivery delivery,
        CardinalityModelOptions options)
    {
        var consumed = new HashSet<int>();
        if (!delivery.InUse)
        {
            return consumed;
        }

        var intervalColumns = conjuncts.Where(IsIntervalConjunct).SelectMany(static conjunct => conjunct.UsedColRefs().ToList()).ToHashSet();
        if (conjuncts.Any(conjunct => !IsIntervalConjunct(conjunct) && conjunct.UsedColRefs().ToList().Exists(intervalColumns.Contains)))
        {
            throw new UnmodeledEstimateException("A residual conjunct on a column of the intervals beside a filtered statistic is not modelled.");
        }

        var covered = new HashSet<ColRefId>();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            var columns = conjuncts[i].UsedColRefs().ToList();
            if (columns.Count > 0 && columns.TrueForAll(delivery.FilterColumns.Contains))
            {
                if (!IsIntervalConjunct(conjuncts[i]))
                {
                    throw new UnmodeledEstimateException("A conjunct on a filtered statistic's filter column is not the filter's own predicate.");
                }

                consumed.Add(i);
                covered.UnionWith(columns);
            }
        }

        if (!covered.SetEquals(delivery.FilterColumns))
        {
            throw new UnmodeledEstimateException("A filtered statistic implied without a conjunct on its filter column is not modelled.");
        }

        if (options.EffectiveCompatibilityLevel < 130 && (consumed.Count == 0 || conjuncts.Count - consumed.Count != 1))
        {
            throw new UnmodeledEstimateException("A filtered statistic is combined with the other conjuncts by a strategy that is not modelled.");
        }

        return consumed;
    }

    private static double CombineMinimumBesideFilteredStat(
        List<double> selectivities,
        List<ScalarOp> conjuncts,
        FilteredStatsDelivery delivery)
    {
        var sourced = new List<double>(1);
        var others = new List<double>(selectivities.Count);
        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (!IsIntervalConjunct(conjuncts[i]))
            {
                throw new UnmodeledEstimateException("A filtered statistic is combined with the other conjuncts by a strategy that is not modelled.");
            }

            (conjuncts[i].UsedColRefs().ToList().Exists(delivery.Columns.ContainsKey) ? sourced : others).Add(selectivities[i]);
        }

        if (sourced.Count != 1 || delivery.FilterColumns.Count == 0)
        {
            throw new UnmodeledEstimateException("A filtered statistic is combined with the other conjuncts by a strategy that is not modelled.");
        }

        var filterOutside = delivery.FilterSelectivity * others.Append(sourced[0]).Min();
        var filterInside = others.Append(delivery.FilterSelectivity * sourced[0]).Min();
        if (Math.Abs(filterOutside - filterInside) > filterOutside * 1e-9)
        {
            throw new UnmodeledEstimateException("A filtered statistic is combined with the other conjuncts by a strategy that is not modelled.");
        }

        return CardinalityConstants.ClampSelectivity(filterOutside);
    }

    private static double CombineBesideFilteredStat(
        List<double> selectivities,
        EngineStatsState stats,
        List<ScalarOp> conjuncts,
        double filterSelectivity,
        CardinalityModelOptions options)
    {
        var intervals = filterSelectivity;
        var residuals = new List<ScalarOp>();
        var residualSelectivities = new List<double>();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (IsIntervalConjunct(conjuncts[i]))
            {
                intervals *= selectivities[i];
                continue;
            }

            residuals.Add(conjuncts[i]);
            residualSelectivities.Add(selectivities[i]);
        }

        var residual = residuals.Count switch
        {
            0 => 1.0,
            1 => residualSelectivities[0],
            _ => CombineConjunctSelectivities(residualSelectivities, stats, residuals, options),
        };
        return CardinalityConstants.ClampSelectivity(intervals * residual);
    }

    private static bool IsIntervalConjunct(ScalarOp conjunct) =>
        conjunct switch
        {
            ScaComp { Left: ScaColRef, Right: ScaConst } or ScaComp { Left: ScaConst, Right: ScaColRef } => true,
            ScaBetween { Column: ScaColRef } or ScaInList { Column: ScaColRef } or ScaIsNull { Child: ScaColRef } => true,
            ScaLike { Column: ScaColRef, Escape: null, Pattern: ScaConst { Value: string pattern } } => pattern.AsSpan().IndexOfAny('%', '_', '[') < 0,
            ScaLogical logical => conjunct.UsedColRefs().Count == 1 && logical.Children.All(IsIntervalConjunct),
            _ => false,
        };

    private sealed record RangeGroup(ColRefId ColRef, int Leader, FilterCardinalityEstimator.ScalarInterval Interval);

    private sealed record ExclusionGroup(ColRefId ColRef, IReadOnlyList<int> Members);

    private static Dictionary<int, ExclusionGroup> GroupExclusions(EngineStatsState stats, IReadOnlyList<ScalarOp> conjuncts)
    {
        var groups = new Dictionary<int, ExclusionGroup>();
        var byColumn = Enumerable.Range(0, conjuncts.Count)
            .Select(i => (Index: i, Columns: conjuncts[i].UsedColRefs()))
            .Where(static entry => entry.Columns.Count == 1)
            .GroupBy(static entry => entry.Columns.ToList()[0], static entry => entry.Index);
        foreach (var column in byColumn)
        {
            var members = column.ToList();
            if (members.Count < 2
                || !members.TrueForAll(i => IsExcludedNumber(conjuncts[i]))
                || !stats.ColumnStats.TryGetValue(column.Key, out var info)
                || info.LeadingStats is null)
            {
                continue;
            }

            var group = new ExclusionGroup(column.Key, members);
            foreach (var member in members)
            {
                groups[member] = group;
            }
        }

        return groups;
    }

    private static bool IsExcludedNumber(ScalarOp conjunct) => conjunct is
        ScaComp { Operator: ComparisonOperator.NotEqual, IsNullSafe: false, Left: ScaColRef, Right: ScaConst { IsNull: false, Value: byte or short or int or long or decimal } }
        or ScaComp { Operator: ComparisonOperator.NotEqual, IsNullSafe: false, Left: ScaConst { IsNull: false, Value: byte or short or int or long or decimal }, Right: ScaColRef };

    private static double EvaluateExclusions(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> conjuncts,
        ExclusionGroup exclusions,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var sum = exclusions.Members.Sum(i => EvaluateSingle(stats, conjuncts[i], colRefs, options));
        var nonNull = EvaluateNullPredicate(stats, exclusions.ColRef, isNotNull: true);
        return CardinalityConstants.ClampSelectivity(sum - ((exclusions.Members.Count - 1) * nonNull));
    }

    private static Dictionary<int, (int Leader, double Selectivity)> GroupExpressionRanges(
        EngineStatsState stats,
        IReadOnlyList<ScalarOp> conjuncts,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var byExpression = new Dictionary<ScalarOp, List<(int Index, FilterCardinalityEstimator.ScalarInterval Interval)>>();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (!TryExtractExpressionInterval(conjuncts[i], out var expression, out var interval))
            {
                continue;
            }

            if (!byExpression.TryGetValue(expression, out var list))
            {
                list = [];
                byExpression[expression] = list;
            }

            list.Add((i, interval));
        }

        var groups = new Dictionary<int, (int Leader, double Selectivity)>();
        foreach (var (expression, members) in byExpression)
        {
            if (members.Count < 2)
            {
                continue;
            }

            if (ScalarTypeBinder.InferType(expression, colRefs) is not { } resultType
                || TryMergeExpressionIntervals(members, resultType) is not { } merged)
            {
                continue;
            }

            if (expression is ScaAggFunc)
            {
                if (AggregateFilterEstimate.TryIntervalUnion(stats, expression, [merged], colRefs, options, out var aggregated))
                {
                    foreach (var member in members)
                    {
                        groups[member.Index] = (members[0].Index, aggregated);
                    }
                }

                continue;
            }

            var bounds = new List<(ComparisonOperator Operator, object? Value)>(2);
            if (merged.Low is not null)
            {
                bounds.Add((merged.LowInclusive ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan, merged.Low));
            }

            if (merged.High is not null)
            {
                bounds.Add((merged.HighInclusive ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan, merged.High));
            }

            if (!EngineFunctionalHistogram.TrySelectivity(stats, expression, bounds, colRefs, options, out var selectivity))
            {
                continue;
            }

            foreach (var member in members)
            {
                groups[member.Index] = (members[0].Index, selectivity);
            }
        }

        return groups;
    }

    private static FilterCardinalityEstimator.ScalarInterval? TryMergeExpressionIntervals(
        List<(int Index, FilterCardinalityEstimator.ScalarInterval Interval)> members,
        SqlType resultType)
    {
        var converted = resultType.Category is not (SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar);
        if (converted
            && members.SelectMany(static member => new[] { member.Interval.Low, member.Interval.High })
                .Any(value => value is not null && EngineFunctionalHistogram.OrderValue(value, resultType) is null))
        {
            return null;
        }

        int Compare(object? left, object? right) => converted
            ? HistogramEvaluator.CompareKeys(EngineFunctionalHistogram.OrderValue(left, resultType), EngineFunctionalHistogram.OrderValue(right, resultType))
            : HistogramEvaluator.CompareKeys(left, right);

        try
        {
            var merged = members[0].Interval;
            foreach (var member in members.Skip(1))
            {
                merged = IntersectIntervals(merged, member.Interval, Compare);
            }

            return merged.Low is not null && merged.High is not null && Compare(merged.Low, merged.High) >= 0 ? null : merged;
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    private static bool TryExtractExpressionInterval(ScalarOp conjunct, out ScalarOp expression, out FilterCardinalityEstimator.ScalarInterval interval)
    {
        switch (conjunct)
        {
            case ScaComp { Left: ScaAggFunc aggregate, Right: ScaConst { IsNull: false, Value: { } value } } cmp:
                expression = aggregate;
                return TryComparisonToInterval(cmp.Operator, value, out interval);
            case ScaComp { Left: ScaConst { IsNull: false, Value: { } value }, Right: ScaAggFunc aggregate } cmp:
                expression = aggregate;
                return TryComparisonToInterval(ScalarOp.FlipComparison(cmp.Operator), value, out interval);
            case ScaBetween { IsNot: false, Column: ScaAggFunc aggregate, Low: ScaConst { IsNull: false, Value: { } low }, High: ScaConst { IsNull: false, Value: { } high } }:
                expression = aggregate;
                interval = new FilterCardinalityEstimator.ScalarInterval(low, true, high, true);
                return true;
            case ScaComp { Operator: not ComparisonOperator.Equal, Left: (ScaArithmetic or ScaIntrinsic) and { } computed, Right: ScaConst { IsNull: false, Value: { } value } } cmp:
                expression = computed;
                return TryComparisonToInterval(cmp.Operator, value, out interval);
            case ScaComp { Operator: not ComparisonOperator.Equal, Left: ScaConst { IsNull: false, Value: { } value }, Right: (ScaArithmetic or ScaIntrinsic) and { } computed } cmp:
                expression = computed;
                return TryComparisonToInterval(ScalarOp.FlipComparison(cmp.Operator), value, out interval);
            case ScaBetween { IsNot: false, Column: (ScaArithmetic or ScaIntrinsic) and { } computed, Low: ScaConst { IsNull: false, Value: { } low }, High: ScaConst { IsNull: false, Value: { } high } }:
                expression = computed;
                interval = new FilterCardinalityEstimator.ScalarInterval(low, true, high, true);
                return true;
            default:
                expression = null!;
                interval = default;
                return false;
        }
    }

    private static Dictionary<int, RangeGroup> GroupRangeConjuncts(EngineStatsState stats, IReadOnlyList<ScalarOp> conjuncts)
    {
        var byColumn = new Dictionary<ColRefId, List<(int Index, FilterCardinalityEstimator.ScalarInterval Interval)>>();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (!TryExtractConstantInterval(conjuncts[i], out var colRef, out var interval)
                || conjuncts[i] is ScaComp { Operator: ComparisonOperator.Equal })
            {
                continue;
            }

            if (!byColumn.TryGetValue(colRef, out var list))
            {
                list = [];
                byColumn[colRef] = list;
            }

            list.Add((i, interval));
        }

        var groups = new Dictionary<int, RangeGroup>();
        foreach (var (colRef, members) in byColumn)
        {
            if (members.Count < 2)
            {
                continue;
            }

            var compare = StringOrderComparison(stats, colRef);
            var merged = members[0].Interval;
            foreach (var member in members.Skip(1))
            {
                merged = IntersectIntervals(merged, member.Interval, compare);
            }

            var group = new RangeGroup(colRef, members[0].Index, merged);
            foreach (var member in members)
            {
                groups[member.Index] = group;
            }
        }

        return groups;
    }

    private static FilterCardinalityEstimator.ScalarInterval IntersectIntervals(
        FilterCardinalityEstimator.ScalarInterval left, FilterCardinalityEstimator.ScalarInterval right, Comparison<object?> compare)
    {
        object? low;
        bool lowInclusive;
        if (left.Low is null)
        {
            (low, lowInclusive) = (right.Low, right.LowInclusive);
        }
        else if (right.Low is null)
        {
            (low, lowInclusive) = (left.Low, left.LowInclusive);
        }
        else
        {
            var compared = compare(left.Low, right.Low);
            (low, lowInclusive) = compared > 0
                ? (left.Low, left.LowInclusive)
                : compared < 0
                    ? (right.Low, right.LowInclusive)
                    : (left.Low, left.LowInclusive && right.LowInclusive);
        }

        object? high;
        bool highInclusive;
        if (left.High is null)
        {
            (high, highInclusive) = (right.High, right.HighInclusive);
        }
        else if (right.High is null)
        {
            (high, highInclusive) = (left.High, left.HighInclusive);
        }
        else
        {
            var compared = compare(left.High, right.High);
            (high, highInclusive) = compared < 0
                ? (left.High, left.HighInclusive)
                : compared > 0
                    ? (right.High, right.HighInclusive)
                    : (left.High, left.HighInclusive && right.HighInclusive);
        }

        return new FilterCardinalityEstimator.ScalarInterval(low, lowInclusive, high, highInclusive);
    }

    private static double EvaluateSingle(
        EngineStatsState stats,
        ScalarOp expr,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (AggregateFilterEstimate.TrySelectivity(stats, expr, colRefs, options, out var aggregateSelectivity))
        {
            return aggregateSelectivity;
        }

        if (EngineFunctionalHistogram.TryPredicateSelectivity(stats, expr, colRefs, options, out var comparisonSelectivity))
        {
            return comparisonSelectivity;
        }

        switch (expr)
        {
            case ScaConst { IsNull: false, Value: bool b }:
                return b ? 1.0 : 0.0;

            case ScaLogical { Operator: LogicalBoolOp.And } andOp:
                return EvaluateConjunctList(stats, andOp.Children, colRefs, options);

            case ScaLogical { Operator: LogicalBoolOp.Or } orOp:
                return EvaluateDisjunction(stats, orOp.Children, colRefs, options);

            case ScaLogical { Operator: LogicalBoolOp.Not } notOp when notOp.Children.Count == 1:
            {
                if (notOp.Children[0] is ScaComp negated && ComparesAColumnWithAnUnknownValue(stats, negated, colRefs))
                {
                    return EvaluateSingle(stats, negated with { Operator = NegatedComparison(negated.Operator) }, colRefs, options);
                }

                if (notOp.Children[0] is ScaLike negatedLike && TryGetStringSummaryTerm(stats, negatedLike, out _))
                {
                    return EvaluateSingle(stats, negatedLike with { IsNot = !negatedLike.IsNot }, colRefs, options);
                }

                var innerSel = EvaluateSingle(stats, notOp.Children[0], colRefs, options);
                var nullProb = TryGetNullRejectingColumn(notOp.Children[0]) is { } nullCol
                    ? EvaluateNullPredicate(stats, nullCol, isNotNull: false)
                    : 0.0;
                return CardinalityConstants.ClampSelectivity(1.0 - innerSel - nullProb);
            }

            case ScaIsNull { Child: ScaColRef colRef } isNull:
                return options is { Estimator: CardinalityEstimator.New, EffectiveCompatibilityLevel: < 170 }
                    && stats.ColumnStats.TryGetValue(colRef.ColRef, out var tested)
                    && tested.NullsFromOneOuterJoinOnly
                        ? isNull.IsNotNull ? 1.0 - tested.NullFraction : tested.NullFraction
                        : EvaluateNullPredicate(stats, colRef.ColRef, isNull.IsNotNull);

            case ScaComp { Left: ScaColRef lCol, Right: ScaConst rConst } cmp:
                return EvaluateComparison(stats, lCol.ColRef, new ComparisonTerm(cmp.Operator, rConst.IsNull ? null : rConst.Value, cmp.IsNullSafe), colRefs, options);

            case ScaComp { Left: ScaConst lConst, Right: ScaColRef rCol } cmp:
                return EvaluateComparison(stats, rCol.ColRef, new ComparisonTerm(ScalarOp.FlipComparison(cmp.Operator), lConst.IsNull ? null : lConst.Value, cmp.IsNullSafe), colRefs, options);

            case ScaComp { Left: ScaColRef lCol, Right: ScaParam } cmp:
                return EvaluateParameterComparison(stats, lCol.ColRef, cmp.Operator, cmp.IsNullSafe, colRefs, options);

            case ScaComp { Left: ScaParam, Right: ScaColRef rCol } cmp:
                return EvaluateParameterComparison(stats, rCol.ColRef, ScalarOp.FlipComparison(cmp.Operator), cmp.IsNullSafe, colRefs, options);

            case ScaComp { Left: ScaColRef lCol, Right: ScaColRef rCol } cmp when IsOuterReferenceComparison(stats, lCol.ColRef, rCol.ColRef, colRefs, options.Estimator == CardinalityEstimator.Legacy):
                return stats.ColumnStats.ContainsKey(lCol.ColRef)
                    ? EvaluateParameterComparison(stats, lCol.ColRef, cmp.Operator, cmp.IsNullSafe, colRefs, options)
                    : EvaluateParameterComparison(stats, rCol.ColRef, ScalarOp.FlipComparison(cmp.Operator), cmp.IsNullSafe, colRefs, options);

            case ScaComp { Left: ScaColRef lCol, Right: ScaColRef rCol, Operator: ComparisonOperator.Equal or ComparisonOperator.NotEqual } cmp
                when options.Estimator == CardinalityEstimator.Legacy && lCol.ColRef != rCol.ColRef
                    && IsBitColumn(colRefs, lCol.ColRef) && IsBitColumn(colRefs, rCol.ColRef):
                var bitEquality = LegacyBitEquality(stats, colRefs, lCol.ColRef, rCol.ColRef);
                return CardinalityConstants.ClampSelectivity(cmp.Operator == ComparisonOperator.Equal ? bitEquality : 1.0 - bitEquality);

            case ScaComp { Left: ScaColRef lCol, Right: ScaColRef rCol } cmp:
                return EvaluateSameTableColComparison(stats, lCol.ColRef, rCol.ColRef, cmp.Operator, cmp.IsNullSafe, options);

            case ScaComp or ScaIsNull or ScaInList or ScaBetween or ScaLike when CaseExpressionSelectivity.TrySelectivity(stats, expr, colRefs, options, out var caseSelectivity):
                return caseSelectivity;

            case ScaComp { Left: ScaIntrinsic function, Right: ScaConst { IsNull: false } or ScaParam } cmp
                when IntrinsicSelectivity(stats, function, cmp.Operator, cmp.Right, cmp.IsNullSafe, colRefs, options) is { } intrinsicSelectivity:
                return intrinsicSelectivity;

            case ScaComp { Left: ScaConst { IsNull: false } or ScaParam, Right: ScaIntrinsic function } cmp
                when IntrinsicSelectivity(stats, function, ScalarOp.FlipComparison(cmp.Operator), cmp.Left, cmp.IsNullSafe, colRefs, options) is { } intrinsicSelectivity:
                return intrinsicSelectivity;

            case ScaBetween { Column: ScaIntrinsic function } between when IntrinsicStatsInfo.PreservedColumn(function, colRefs) is { } preserved:
                return EvaluateSingle(stats, between with { Column = new ScaColRef(preserved) }, colRefs, options);

            case ScaInList { Column: ScaIntrinsic function } list when IntrinsicStatsInfo.PreservedColumn(function, colRefs) is { } preserved:
                return EvaluateSingle(stats, list with { Column = new ScaColRef(preserved) }, colRefs, options);

            case ScaInList { Column: ScaIntrinsic function } list
                when IntrinsicStatsInfo.IsNotMonotone(function) || EngineFunctionalHistogram.IsMonotone(function, colRefs):
                return EvaluateSingle(stats, ComparisonConstantConversion.Apply(ExpandInList(list), colRefs), colRefs, options);

            case ScaComp { Left: ScaArithmetic computed, Right: ScaConst { IsNull: false } bound } cmp
                when EngineFunctionalHistogram.TrySelectivity(stats, computed, [(cmp.Operator, bound.Value)], colRefs, options, out var mappedSelectivity):
                return mappedSelectivity;

            case ScaComp { Left: ScaConst { IsNull: false } bound, Right: ScaArithmetic computed } cmp
                when EngineFunctionalHistogram.TrySelectivity(stats, computed, [(ScalarOp.FlipComparison(cmp.Operator), bound.Value)], colRefs, options, out var mappedSelectivity):
                return mappedSelectivity;

            case ScaBetween { Column: (ScaArithmetic or ScaIntrinsic) and { } computed, Low: ScaConst { IsNull: false } low, High: ScaConst { IsNull: false } high, IsNot: false }
                when EngineFunctionalHistogram.TrySelectivity(
                    stats,
                    computed,
                    [(ComparisonOperator.GreaterThanOrEqual, low.Value), (ComparisonOperator.LessThanOrEqual, high.Value)],
                    colRefs,
                    options,
                    out var mappedSelectivity):
                return mappedSelectivity;

            case ScaComp { Left: ScaConvert { MeasuredDensity: false, Child: ScaColRef converted } convert, Right: ScaConst { IsNull: false } or ScaParam } cmp
                when options.Estimator == CardinalityEstimator.Legacy && KeepsHistogramThrough(converted.ColRef, convert, colRefs):
                return ComparisonOverKeptHistogram(stats, converted.ColRef, convert, cmp.Operator, cmp.Right, cmp.IsNullSafe, colRefs, options);

            case ScaComp { Left: ScaConst { IsNull: false } or ScaParam, Right: ScaConvert { MeasuredDensity: false, Child: ScaColRef converted } convert } cmp
                when options.Estimator == CardinalityEstimator.Legacy && KeepsHistogramThrough(converted.ColRef, convert, colRefs):
                return ComparisonOverKeptHistogram(stats, converted.ColRef, convert, ScalarOp.FlipComparison(cmp.Operator), cmp.Left, cmp.IsNullSafe, colRefs, options);

            case ScaComp { Left: ScaConvert { Child: ScaColRef converted } convert, Right: ScaConst or ScaParam } cmp
                when convert.IsImplicit || IsStringColumnConvertedAway(converted.ColRef, convert, colRefs)
                    || (options.Estimator == CardinalityEstimator.Legacy && convert.Flavor is null && !KeepsHistogramThrough(converted.ColRef, convert, colRefs)):
                return ConvertedColumnSelectivity(stats, converted.ColRef, cmp.Operator, cmp.Right is ScaConst, convert.MeasuredDensity, colRefs, options);

            case ScaComp { Left: ScaIntrinsic function, Right: ScaConst { IsNull: false } } cmp
                when EngineFunctionalHistogram.IsMonotone(function, colRefs):
                return UnmappedExpressionSelectivity(stats, cmp.Operator, options);

            case ScaComp { Left: ScaConst { IsNull: false }, Right: ScaIntrinsic function } cmp
                when EngineFunctionalHistogram.IsMonotone(function, colRefs):
                return UnmappedExpressionSelectivity(stats, ScalarOp.FlipComparison(cmp.Operator), options);

            case ScaComp { Operator: ComparisonOperator.Equal, Left: ScaArithmetic computed, Right: ScaConst { IsNull: false } }
                when options.Estimator == CardinalityEstimator.Legacy
                    && EngineFunctionalHistogram.LegacyDroppedHistogramColumn(computed, colRefs) is { } dropped
                    && stats.ColumnStats.ContainsKey(dropped):
                return EvaluateParameterComparison(stats, dropped, ComparisonOperator.Equal, false, colRefs, options);

            case ScaComp { Operator: ComparisonOperator.Equal, Left: ScaConst { IsNull: false }, Right: ScaArithmetic computed }
                when options.Estimator == CardinalityEstimator.Legacy
                    && EngineFunctionalHistogram.LegacyDroppedHistogramColumn(computed, colRefs) is { } dropped
                    && stats.ColumnStats.ContainsKey(dropped):
                return EvaluateParameterComparison(stats, dropped, ComparisonOperator.Equal, false, colRefs, options);

            case ScaComp { Left: ScaArithmetic or ScaIntrinsic { FunctionName: "DATEADD" }, Right: ScaConst { IsNull: false } } cmp:
                return UnmappedExpressionSelectivity(stats, cmp.Operator, options);

            case ScaComp { Left: ScaConst { IsNull: false }, Right: ScaArithmetic or ScaIntrinsic { FunctionName: "DATEADD" } } cmp:
                return UnmappedExpressionSelectivity(stats, ScalarOp.FlipComparison(cmp.Operator), options);

            case ScaComp { Left: not (ScaConst or ScaParam or ScaSubquery), Right: not (ScaConst or ScaParam or ScaSubquery) } cmp
                when cmp.Operator is ComparisonOperator.Equal or ComparisonOperator.NotEqual or ComparisonOperator.GreaterThan
                    or ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual:
                return options.Estimator == CardinalityEstimator.Legacy
                    ? LegacyExpressionPairGuess(cmp.Operator)
                    : DefaultSelectivityForOperator(cmp.Operator);

            case ScaBetween { Column: ScaConvert { MeasuredDensity: false, Child: ScaColRef converted } convert, Low: ScaConst { IsNull: false } low, High: ScaConst { IsNull: false } high } between
                when options.Estimator == CardinalityEstimator.Legacy && KeepsHistogramThrough(converted.ColRef, convert, colRefs):
                return EvaluateSingle(
                    stats,
                    between with
                    {
                        Column = converted,
                        Low = ComparisonConstantConversion.ToColumnType(low, convert.TargetType),
                        High = ComparisonConstantConversion.ToColumnType(high, convert.TargetType),
                    },
                    colRefs,
                    options);

            case ScaInList { Column: ScaConvert { MeasuredDensity: false, Child: ScaColRef converted } convert } list
                when options.Estimator == CardinalityEstimator.Legacy && KeepsHistogramThrough(converted.ColRef, convert, colRefs)
                    && list.Values.All(static value => value is ScaConst { IsNull: false }):
                return EvaluateSingle(
                    stats,
                    list with
                    {
                        Column = converted,
                        Values = EquatableList.From(list.Values.Select(value => (ScalarOp)ComparisonConstantConversion.ToColumnType((ScaConst)value, convert.TargetType))),
                    },
                    colRefs,
                    options);

            case ScaBetween { Column: ScaColRef btwCol, Low: ScaConst low, High: ScaConst high } btw:
                return EvaluateBetween(stats, btwCol.ColRef, low.Value, high.Value, btw.IsNot, colRefs, options);

            case ScaBetween { Column: ScaColRef bounded, Low: ScaParam lowParameter, High: ScaParam highParameter, IsNot: false }
                when options.Estimator == CardinalityEstimator.Legacy:
                return CardinalityConstants.ClampSelectivity(
                    EvaluateSingle(stats, new ScaComp(ComparisonOperator.GreaterThanOrEqual, bounded, lowParameter, false), colRefs, options)
                    * EvaluateSingle(stats, new ScaComp(ComparisonOperator.LessThanOrEqual, bounded, highParameter, false), colRefs, options));

            case ScaBetween btw:
            {
                var betweenSel = FilterCardinalityEstimator.CombineAnd(
                    [CardinalityConstants.SelectivityGreaterThan, CardinalityConstants.SelectivityGreaterThan], options);
                return btw.IsNot ? CardinalityConstants.ClampSelectivity(1.0 - betweenSel) : betweenSel;
            }

            case ScaInList { Column: ScaColRef inCol } inList:
                return EvaluateInList(stats, inCol.ColRef, inList.Values, inList.IsNot, colRefs, options);

            case ScaLike { Column: ScaColRef likeCol, Pattern: ScaConst { Value: string pat } } like:
                return EvaluateLike(stats, likeCol.ColRef, pat, like.IsNot, like.Escape, colRefs, options);

            case ScaLike { Column: ScaColRef likeCol, Pattern: ScaParam or ScaColRef } like when options.Estimator == CardinalityEstimator.New:
                return LikeEstimation.Negate(CardinalityConstants.SelectivityLike, like.IsNot, EvaluateNullPredicate(stats, likeCol.ColRef, isNotNull: false));

            case ScaIntrinsic { FunctionName: var fn } when fn.Equals("REGEXP_LIKE", StringComparison.OrdinalIgnoreCase):
                return (double)0.09f;

            default:
                return CardinalityConstants.SelectivityUnknown;
        }
    }

    private static double? IntrinsicSelectivity(
        EngineStatsState stats,
        ScaIntrinsic function,
        ComparisonOperator op,
        ScalarOp other,
        bool isNullSafe,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (IntrinsicStatsInfo.PreservedColumn(function, colRefs) is { } preserved)
        {
            return EvaluateSingle(stats, new ScaComp(op, new ScaColRef(preserved), other, isNullSafe), colRefs, options);
        }

        var used = function.UsedColRefs().ToList();
        if (used.Count == 0)
        {
            return null;
        }

        var constant = other as ScaConst;
        if (IntrinsicStatsInfo.IsNumericCheck(function) && constant?.Value is long or int)
        {
            return ComparesTrue(Convert.ToInt64(constant.Value, CultureInfo.InvariantCulture), op) ? 1.0 : 0.0;
        }

        if (constant is not null && IntrinsicStatsInfo.BoundedRange(function) is { } range
            && EngineFunctionalHistogram.TryRangeSelectivity(range.Low, range.High, [(op, constant.Value)], options, out var bounded))
        {
            return bounded;
        }

        if (constant is { IsNull: false, Value: { } compared }
            && EngineFunctionalHistogram.TrySelectivity(stats, function, [(op, compared)], colRefs, options, out var mapped))
        {
            return mapped;
        }

        if (options.Estimator == CardinalityEstimator.Legacy
            && (IntrinsicStatsInfo.BoundedRange(function) is not null || IntrinsicStatsInfo.IsNotMonotone(function)
                || LegacyFunctionHistogram.Refuses(function, colRefs)))
        {
            return UnmappedExpressionSelectivity(stats, op, options);
        }

        if (!IntrinsicStatsInfo.IsNotMonotone(function))
        {
            return null;
        }

        return used.Count == 1
            ? ConvertedColumnSelectivity(stats, used[0], op, constant is not null, function.MeasuredDensity, colRefs, options)
            : UnmappedExpressionSelectivity(stats, op, options);
    }

    private static ScaLogical ExpandInList(ScaInList list) =>
        new(
            list.IsNot ? LogicalBoolOp.And : LogicalBoolOp.Or,
            EquatableList.From(list.Values.Select(value => (ScalarOp)new ScaComp(
                list.IsNot ? ComparisonOperator.NotEqual : ComparisonOperator.Equal,
                list.Column,
                value,
                false))));

    private static bool ComparesTrue(long other, ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => other == 1,
        ComparisonOperator.NotEqual => other != 1,
        ComparisonOperator.LessThan => 1 < other,
        ComparisonOperator.LessThanOrEqual => 1 <= other,
        ComparisonOperator.GreaterThan => 1 > other,
        ComparisonOperator.GreaterThanOrEqual => 1 >= other,
        _ => false,
    };

    private static bool KeepsHistogramThrough(ColRefId column, ScaConvert convert, ColRefTable colRefs) =>
        convert.Flavor is null && colRefs.Get(column).Type is { } source && LegacyConvertedColumn.KeepsHistogram(source, convert.TargetType);

    private static double ComparisonOverKeptHistogram(
        EngineStatsState stats,
        ColRefId column,
        ScaConvert convert,
        ComparisonOperator op,
        ScalarOp other,
        bool isNullSafe,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var compared = other is ScaConst constant
            ? ComparisonConstantConversion.ToColumnType(constant, convert.TargetType)
            : other;
        var source = colRefs.Get(column).Type!;
        if (stats.ColumnStats.TryGetValue(column, out var info) && info.LeadingStats is { } statistic)
        {
            if (other is ScaParam && LegacyConvertedColumn.IsSingleValued(statistic, out var onlyNulls))
            {
                return onlyNulls ? 0.0 : LegacyExpressionPairGuess(op);
            }

            var converted = LegacyConvertedColumn.Converted(statistic, source, convert.TargetType);
            if (!ReferenceEquals(converted, statistic))
            {
                stats = stats.WithColumns([info with { LeadingStats = converted }]);
            }
        }

        return EvaluateSingle(stats, new ScaComp(op, new ScaColRef(column), compared, isNullSafe), colRefs, options);
    }

    private static double ConvertedColumnSelectivity(
        EngineStatsState stats,
        ColRefId colRef,
        ComparisonOperator op,
        bool isLiteral,
        bool measuredDensity,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (op == ComparisonOperator.Equal
            && (options.Estimator == CardinalityEstimator.Legacy
                || measuredDensity
                || (options.EffectiveCompatibilityLevel < 130 && !options.QueryOptimizerHotfixesEnabled)))
        {
            return EvaluateParameterComparison(stats, colRef, op, false, colRefs, options);
        }

        if (op == ComparisonOperator.NotEqual && isLiteral && options.Estimator == CardinalityEstimator.New)
        {
            return ExcludedPointsGuess(1);
        }

        return UnmappedExpressionSelectivity(stats, op, options);
    }

    private static bool IsStringColumnConvertedAway(ColRefId column, ScaConvert convert, ColRefTable colRefs) =>
        !convert.TargetType.IsStringFamily && colRefs.Get(column).Type is { IsStringFamily: true };

    private static double GuessedColumnsSelectivity(double rows, int count)
    {
        if (rows <= 0.0)
        {
            return 0.0;
        }

        var product = 1.0;
        for (var column = 1; column <= count; column++)
        {
            product *= Math.Pow(rows, 1.0 / (1 << (2 * Math.Min(column, 4))));
        }

        return 1.0 / Math.Min(rows, product);
    }

    private static double ExcludedPointsGuess(int points)
    {
        var outer = 1.0 - CardinalityConstants.SelectivityGreaterThan;
        var miss = outer * outer;
        for (var between = 1; between < points; between++)
        {
            miss *= 1.0 - (CardinalityConstants.SelectivityGreaterThan * CardinalityConstants.SelectivityGreaterThan);
        }

        return 1.0 - miss;
    }

    private static Dictionary<int, (int Leader, int Points)> GroupConvertedExclusions(
        IReadOnlyList<ScalarOp> conjuncts,
        CardinalityModelOptions options)
    {
        var groups = new Dictionary<int, (int Leader, int Points)>();
        if (options.Estimator == CardinalityEstimator.Legacy)
        {
            return groups;
        }

        var columns = new Dictionary<ScalarOp, List<(int Index, object Value)>>();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (conjuncts[i] is ScaComp
                {
                    Operator: ComparisonOperator.NotEqual,
                    Left: { } operand,
                    Right: ScaConst { IsNull: false, Value: { } value },
                }
                && HiddenOperand(operand) is { } column)
            {
                if (!columns.TryGetValue(column, out var members))
                {
                    members = [];
                    columns[column] = members;
                }

                members.Add((i, value));
            }
        }

        foreach (var members in columns.Values)
        {
            var points = members.Select(member => member.Value).Distinct().Count();
            foreach (var member in members)
            {
                groups[member.Index] = (members[0].Index, points);
            }
        }

        return groups;
    }

    private static ScalarOp? HiddenOperand(ScalarOp operand) => operand switch
    {
        ScaConvert { IsImplicit: true, Child: ScaColRef column } => column,
        ScaIntrinsic function when IntrinsicStatsInfo.IsNotMonotone(function) => function,
        _ => null,
    };

    private static bool TryExtractExpressionArm(
        ScalarOp arm,
        ColRefTable colRefs,
        out ScalarOp expression,
        out FilterCardinalityEstimator.ScalarInterval interval)
    {
        var found = arm switch
        {
            ScaComp { Operator: ComparisonOperator.Equal, Left: (ScaArithmetic or ScaIntrinsic) and { } computed, Right: ScaConst { IsNull: false, Value: { } value } } =>
                ((ScalarOp Expression, FilterCardinalityEstimator.ScalarInterval Interval)?)(computed, new FilterCardinalityEstimator.ScalarInterval(value, true, value, true)),
            _ when TryExtractExpressionInterval(arm, out var ranged, out var bounds) => (ranged, bounds),
            _ => null,
        };
        expression = found?.Expression!;
        interval = found?.Interval ?? default;
        return found is not null && (expression is ScaAggFunc || EngineFunctionalHistogram.IsMonotone(expression, colRefs));
    }

    private static double? UnionOnMappedHistogram(
        EngineStatsState stats,
        ScalarOp expression,
        List<FilterCardinalityEstimator.ScalarInterval> intervals,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        List<FilterCardinalityEstimator.ScalarInterval> disjoint;
        if (intervals.All(static interval => interval.Low is not null && Equals(interval.Low, interval.High)))
        {
            disjoint = [.. intervals.Distinct()];
        }
        else
        {
            var types = intervals.SelectMany(static interval => new[] { interval.Low, interval.High }).OfType<object>().Select(static value => value.GetType()).Distinct().ToList();
            if (types.Count != 1 || types[0] == typeof(string))
            {
                return null;
            }

            disjoint = FilterCardinalityEstimator.MergeSortedIntervals([.. intervals], HistogramEvaluator.CompareKeys);
        }

        var total = 0.0;
        foreach (var interval in disjoint)
        {
            var bounds = new List<(ComparisonOperator Operator, object? Value)>(2);
            if (interval.Low is not null && Equals(interval.Low, interval.High))
            {
                bounds.Add((ComparisonOperator.Equal, interval.Low));
            }
            else
            {
                if (interval.Low is not null)
                {
                    bounds.Add((interval.LowInclusive ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan, interval.Low));
                }

                if (interval.High is not null)
                {
                    bounds.Add((interval.HighInclusive ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan, interval.High));
                }
            }

            if (!EngineFunctionalHistogram.TrySelectivity(stats, expression, bounds, colRefs, options, out var selectivity))
            {
                return null;
            }

            total += selectivity;
        }

        return CardinalityConstants.ClampSelectivity(total);
    }

    private static double UnmappedExpressionSelectivity(EngineStatsState stats, ComparisonOperator op, CardinalityModelOptions options) =>
        options.Estimator == CardinalityEstimator.Legacy
            ? FilterCardinalityEstimator.NoStatsComparisonSelectivity(false, false, op, stats.GuessCard, options)
            : DefaultSelectivityForOperator(op);

    private static double LegacyExpressionPairGuess(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => CardinalityConstants.SelectivityEqual,
        ComparisonOperator.NotEqual => CardinalityConstants.ClampSelectivity(1.0 - CardinalityConstants.SelectivityEqual),
        _ => CardinalityConstants.SelectivityGreaterThan,
    };

    private static IEnumerable<ScalarOp> FlattenDisjuncts(ScalarOp op) =>
        op is ScaLogical { Operator: LogicalBoolOp.Or } or
            ? or.Children.SelectMany(FlattenDisjuncts)
            : [op];

    private static double EvaluateDisjunction(
        EngineStatsState stats,
        EquatableList<ScalarOp> disjuncts,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var arms = EquatableList.From(disjuncts.SelectMany(FlattenDisjuncts));
        if (arms.Count == 0)
        {
            return 0.0;
        }

        if (arms.Count == 1)
        {
            return EvaluateSingle(stats, arms[0], colRefs, options);
        }

        var summaryGroups = FindStringSummaryGroups(stats, arms, isAnd: false);
        var functionGroups = EngineFunctionalHistogram.GroupDisjuncts(stats, arms, colRefs, options);
        var functionArms = functionGroups.SelectMany(static group => group.Arms).ToHashSet();
        var inValuesByCol = new Dictionary<ColRefId, List<object>>();
        var intervalsByCol = new Dictionary<ColRefId, List<FilterCardinalityEstimator.ScalarInterval>>();
        var isNullCols = new HashSet<ColRefId>();
        var otherArms = new List<ScalarOp>();
        var expressionArms = new Dictionary<ScalarOp, List<(ScalarOp Arm, FilterCardinalityEstimator.ScalarInterval Interval)>>();

        for (var armIndex = 0; armIndex < arms.Count; armIndex++)
        {
            var arm = arms[armIndex];
            if (summaryGroups.ContainsKey(armIndex) || functionArms.Contains(armIndex))
            {
                continue;
            }

            if (arm is ScaIsNull { IsNotNull: false, Child: ScaColRef isNullCol })
            {
                isNullCols.Add(isNullCol.ColRef);
            }
            else if (TryExtractConstantInterval(arm, out var colRef, out var interval))
            {
                if (!intervalsByCol.TryGetValue(colRef, out var list))
                {
                    list = [];
                    intervalsByCol[colRef] = list;
                }

                list.Add(interval);
            }
            else if (TryExtractConjunctionInterval(stats, arm, out var conjunctionCol, out var conjunctionInterval))
            {
                if (!intervalsByCol.TryGetValue(conjunctionCol, out var conjunctionList))
                {
                    conjunctionList = [];
                    intervalsByCol[conjunctionCol] = conjunctionList;
                }

                conjunctionList.Add(conjunctionInterval);
            }
            else if (arm is ScaInList { IsNot: false, Column: ScaColRef inCol } inList
                && inList.Values.All(v => v is ScaConst { IsNull: false, Value: not null }))
            {
                if (!inValuesByCol.TryGetValue(inCol.ColRef, out var vals))
                {
                    vals = [];
                    inValuesByCol[inCol.ColRef] = vals;
                }

                foreach (var v in inList.Values)
                {
                    vals.Add(((ScaConst)v).Value!);
                }
            }
            else if (TryExtractExpressionArm(arm, colRefs, out var computed, out var computedInterval))
            {
                if (!expressionArms.TryGetValue(computed, out var computedList))
                {
                    computedList = [];
                    expressionArms[computed] = computedList;
                }

                computedList.Add((arm, computedInterval));
            }
            else
            {
                otherArms.Add(arm);
            }
        }

        var allCols = new HashSet<ColRefId>(intervalsByCol.Keys);
        allCols.UnionWith(inValuesByCol.Keys);
        allCols.UnionWith(isNullCols);

        var armSelectivities = new List<double>(allCols.Count + otherArms.Count);
        foreach (var (column, _, selectivity) in functionGroups)
        {
            var nullPart = allCols.Remove(column) && isNullCols.Contains(column) ? EvaluateNullPredicate(stats, column, isNotNull: false) : 0.0;
            armSelectivities.Add(CardinalityConstants.ClampSelectivity(selectivity + nullPart));
        }

        foreach (var col in allCols)
        {
            var mergedIntervals = new List<FilterCardinalityEstimator.ScalarInterval>();
            if (intervalsByCol.TryGetValue(col, out var ivs))
            {
                mergedIntervals.AddRange(ivs);
            }

            if (inValuesByCol.TryGetValue(col, out var inVals))
            {
                foreach (var v in inVals)
                {
                    mergedIntervals.Add(new FilterCardinalityEstimator.ScalarInterval(v, true, v, true));
                }
            }

            if (mergedIntervals.Count > 1)
            {
                foreach (var interval in mergedIntervals)
                {
                    RequireModelledStringOrder(stats, col, interval.Low, interval.High);
                }
            }

            double nonNullSel = 0.0;
            if (mergedIntervals.Count > 0
                && AggregateFilterEstimate.IsAggregate(stats, new ScaColRef(col), colRefs)
                && AggregateFilterEstimate.TryIntervalUnion(
                    stats,
                    new ScaColRef(col),
                    FilterCardinalityEstimator.MergeSortedIntervals([.. mergedIntervals], StringOrderComparison(stats, col)),
                    colRefs,
                    options,
                    out var aggregated))
            {
                nonNullSel = aggregated;
            }
            else if (mergedIntervals.Count == 1)
            {
                nonNullSel = EvaluateInterval(stats, col, mergedIntervals[0], colRefs, options);
            }
            else if (mergedIntervals.Count > 1)
            {
                var allPoints = mergedIntervals.All(iv => iv.Low is not null && iv.High is not null && HistogramEvaluator.IsSameKey(iv.Low, iv.High));
                if (allPoints)
                {
                    var constOps = mergedIntervals
                        .Select(iv => (ScalarOp)new ScaConst(iv.Low, null, false))
                        .ToList();
                    nonNullSel = EvaluateInList(stats, col, EquatableList.From(constOps), isNot: false, colRefs, options);
                }
                else
                {
                    var unioned = FilterCardinalityEstimator.MergeSortedIntervals(mergedIntervals, StringOrderComparison(stats, col));
                    if (stats.ColumnStats.TryGetValue(col, out var columnInfo) && columnInfo.LeadingStats is not null)
                    {
                        foreach (var u in unioned)
                        {
                            nonNullSel += EvaluateInterval(stats, col, u, colRefs, options);
                        }

                        nonNullSel = CardinalityConstants.ClampSelectivity(nonNullSel);
                    }
                    else
                    {
                        var perInterval = unioned.Select(u => EvaluateInterval(stats, col, u, colRefs, options)).ToList();
                        if (!isNullCols.Contains(col))
                        {
                            armSelectivities.AddRange(perInterval.Select(CardinalityConstants.ClampSelectivity));
                            continue;
                        }

                        nonNullSel = FilterCardinalityEstimator.CombineOr(perInterval, options);
                    }
                }
            }

            var nullSel = isNullCols.Contains(col) ? EvaluateNullPredicate(stats, col, isNotNull: false) : 0.0;
            armSelectivities.Add(CardinalityConstants.ClampSelectivity(nonNullSel + nullSel));
        }

        foreach (var (computed, members) in expressionArms)
        {
            if (members.Count > 1
                && AggregateFilterEstimate.IsAggregate(stats, computed, colRefs)
                && members.All(static member => member.Interval.Low is not string && member.Interval.High is not string)
                && AggregateFilterEstimate.TryIntervalUnion(
                    stats,
                    computed,
                    FilterCardinalityEstimator.MergeSortedIntervals([.. members.Select(member => member.Interval)]),
                    colRefs,
                    options,
                    out var aggregateUnion))
            {
                armSelectivities.Add(aggregateUnion);
            }
            else if (members.Count > 1
                && UnionOnMappedHistogram(stats, computed, [.. members.Select(member => member.Interval)], colRefs, options) is { } union)
            {
                armSelectivities.Add(union);
            }
            else
            {
                otherArms.AddRange(members.Select(member => member.Arm));
            }
        }

        foreach (var other in otherArms)
        {
            armSelectivities.Add(EvaluateSingle(stats, other, colRefs, options));
        }

        foreach (var members in summaryGroups.Values.Distinct())
        {
            armSelectivities.Add(EvaluateStringSummaryGroup(stats, arms, members, isAnd: false));
        }

        return FilterCardinalityEstimator.CombineOr(armSelectivities, options);
    }

    private static bool TryExtractConjunctionInterval(
        EngineStatsState stats,
        ScalarOp arm,
        out ColRefId colRef,
        out FilterCardinalityEstimator.ScalarInterval interval)
    {
        colRef = default;
        interval = default;
        if (arm is not ScaLogical { Operator: LogicalBoolOp.And } and || and.Children.Count < 2)
        {
            return false;
        }

        FilterCardinalityEstimator.ScalarInterval? merged = null;
        ColRefId? column = null;
        foreach (var child in and.Children)
        {
            if (!TryExtractConstantInterval(child, out var childCol, out var childInterval))
            {
                return false;
            }

            if (column is { } existing && !existing.Equals(childCol))
            {
                return false;
            }

            column = childCol;
            merged = merged is { } current
                ? IntersectIntervals(current, childInterval, StringOrderComparison(stats, childCol))
                : childInterval;
        }

        if (column is not { } resolved || merged is not { } result)
        {
            return false;
        }

        if (result.Low is not null && result.High is not null)
        {
            var order = StringOrderComparison(stats, resolved)(result.Low, result.High);
            if (order > 0 || (order == 0 && !(result.LowInclusive && result.HighInclusive)))
            {
                return false;
            }
        }

        colRef = resolved;
        interval = result;
        return true;
    }

    private static bool TryExtractConstantInterval(ScalarOp expr, out ColRefId colRef, out FilterCardinalityEstimator.ScalarInterval interval)
    {
        switch (expr)
        {
            case ScaComp { Left: ScaColRef lCol, Right: ScaConst { IsNull: false, Value: { } rVal } } cmp:
                colRef = lCol.ColRef;
                return TryComparisonToInterval(cmp.Operator, rVal, out interval);
            case ScaComp { Left: ScaConst { IsNull: false, Value: { } lVal }, Right: ScaColRef rCol } cmp:
                colRef = rCol.ColRef;
                return TryComparisonToInterval(ScalarOp.FlipComparison(cmp.Operator), lVal, out interval);
            case ScaBetween { IsNot: false, Column: ScaColRef btwCol, Low: ScaConst { IsNull: false, Value: { } low }, High: ScaConst { IsNull: false, Value: { } high } }:
                colRef = btwCol.ColRef;
                interval = new FilterCardinalityEstimator.ScalarInterval(low, true, high, true);
                return true;
            default:
                colRef = default;
                interval = default;
                return false;
        }
    }

    private static bool TryComparisonToInterval(ComparisonOperator op, object value, out FilterCardinalityEstimator.ScalarInterval interval)
    {
        switch (op)
        {
            case ComparisonOperator.Equal:
                interval = new FilterCardinalityEstimator.ScalarInterval(value, true, value, true);
                return true;
            case ComparisonOperator.LessThan:
                interval = new FilterCardinalityEstimator.ScalarInterval(null, false, value, false);
                return true;
            case ComparisonOperator.LessThanOrEqual:
                interval = new FilterCardinalityEstimator.ScalarInterval(null, false, value, true);
                return true;
            case ComparisonOperator.GreaterThan:
                interval = new FilterCardinalityEstimator.ScalarInterval(value, false, null, false);
                return true;
            case ComparisonOperator.GreaterThanOrEqual:
                interval = new FilterCardinalityEstimator.ScalarInterval(value, true, null, false);
                return true;
            default:
                interval = default;
                return false;
        }
    }

    private static Comparison<object?> StringOrderComparison(EngineStatsState stats, ColRefId colRef)
    {
        var columnType = stats.ColumnStats.TryGetValue(colRef, out var info) ? ColumnTypeOf(info) : null;
        return (left, right) =>
        {
            if (left is not string leftText || right is not string rightText)
            {
                return HistogramEvaluator.CompareKeys(left, right);
            }

            return columnType is null
                ? HistogramEvaluator.CompareKeys(left, right)
                : EngineSqlSortOrder.CompareStrings(columnType, leftText, rightText);
        };
    }

    private static void RequireModelledStringOrder(EngineStatsState stats, ColRefId colRef, object? low, object? high)
    {
        if (low is not string && high is not string)
        {
            return;
        }

        if (!stats.ColumnStats.TryGetValue(colRef, out var info) || ColumnTypeOf(info) is not { } type)
        {
            return;
        }

        if (type.Category is not (SilentScan.Core.TypeInference.SqlTypeCategory.Char or SilentScan.Core.TypeInference.SqlTypeCategory.VarChar)
            || EngineSqlSortOrder.SortKeyIdOf(type.Collation) is not { } sortId
            || !EngineSqlSortOrder.IsModelledKeyOrder(sortId))
        {
            throw new UnmodeledEstimateException("Combining string ranges on a column whose collation has no modelled sort order is not modelled in the histogram estimate.");
        }
    }

    private static double EvaluateBoundedInterval(
        EngineStatsState stats,
        ColRefId colRef,
        FilterCardinalityEstimator.ScalarInterval iv,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var low = iv.Low!;
        var high = iv.High!;
        if (iv.LowInclusive && iv.HighInclusive)
        {
            return HistogramEvaluator.IsSameKey(low, high)
                ? EvaluateComparison(stats, colRef, new ComparisonTerm(ComparisonOperator.Equal, low, false), colRefs, options)
                : EvaluateBetween(stats, colRef, low, high, isNot: false, colRefs, options);
        }

        if (stats.ColumnStats.TryGetValue(colRef, out var info) && info.LeadingStats is { } stat)
        {
            return EngineHistogramCalculator.EvaluateInterval(stat, low, iv.LowInclusive, high, iv.HighInclusive, stats.BaseRowCount, options, ColumnTypeOf(info));
        }

        return CardinalityConstants.SelectivityGreaterThan * CardinalityConstants.SelectivityGreaterThan;
    }

    private static double EvaluateInterval(
        EngineStatsState stats,
        ColRefId colRef,
        FilterCardinalityEstimator.ScalarInterval iv,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (AggregateFilterEstimate.IsAggregate(stats, new ScaColRef(colRef), colRefs)
            && AggregateFilterEstimate.TryIntervalUnion(stats, new ScaColRef(colRef), [iv], colRefs, options, out var aggregated))
        {
            return aggregated;
        }

        if (iv.Low is not null && iv.High is not null)
        {
            return EvaluateBoundedInterval(stats, colRef, iv, colRefs, options);
        }

        if (iv.Low is not null)
        {
            return EvaluateComparison(
                stats,
                colRef,
                new ComparisonTerm(iv.LowInclusive ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan, iv.Low, false),
                colRefs,
                options);
        }

        if (iv.High is not null)
        {
            return EvaluateComparison(
                stats,
                colRef,
                new ComparisonTerm(iv.HighInclusive ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan, iv.High, false),
                colRefs,
                options);
        }

        return 1.0;
    }

    private static double EvaluateNullPredicate(EngineStatsState stats, ColRefId colRef, bool isNotNull)
    {
        if (stats.NullExtendedColumns.Contains(colRef))
        {
            if (stats.ColumnStats.TryGetValue(colRef, out var joined)
                && (joined.LegacyJoined?.Histogram ?? joined.LegacyPassed?.Histogram) is { TotalRows: > 0.0 } histogram)
            {
                var nullShare = CardinalityConstants.ClampSelectivity(histogram.NullRows / histogram.TotalRows);
                return isNotNull ? CardinalityConstants.ClampSelectivity(1.0 - nullShare) : nullShare;
            }

            if (!stats.KeyedNullExtendedColumns.Contains(colRef) || !stats.ColumnStats.TryGetValue(colRef, out var extendedInfo))
            {
                throw new UnmodeledEstimateException("A null test on a column that an outer join null-extends is not modelled.");
            }

            return isNotNull ? 1.0 - extendedInfo.NullFraction : extendedInfo.NullFraction;
        }

        if (!stats.ColumnStats.TryGetValue(colRef, out var info))
        {
            return isNotNull ? 1.0 : 0.0;
        }

        if (info.LeadingStats is { } stat)
        {
            return EngineHistogramCalculator.EvaluateNullCheck(stat, isNotNull, stats.BaseRowCount);
        }

        return isNotNull
            ? CardinalityConstants.ClampSelectivity(1.0 - info.NullFraction)
            : CardinalityConstants.ClampSelectivity(info.NullFraction);
    }

    private readonly record struct ComparisonTerm(ComparisonOperator Op, object? Value, bool IsNullSafe);

    private static double EvaluateComparison(
        EngineStatsState stats,
        ColRefId colRef,
        ComparisonTerm term,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var (op, value, isNullSafe) = term;

        if (value is null)
        {
            return isNullSafe && op == ComparisonOperator.Equal
                ? EvaluateNullPredicate(stats, colRef, isNotNull: false)
                : 0.0;
        }

        if (!stats.ColumnStats.TryGetValue(colRef, out var info))
        {
            var meta = colRef.Value >= 0 && colRef.Value < colRefs.Count ? colRefs.All[colRef.Value] : null;
            var isBit = meta?.Type is { Category: SilentScan.Core.TypeInference.SqlTypeCategory.Bit };
            return FilterCardinalityEstimator.NoStatsComparisonSelectivity(
                isBit, meta?.IsNullable ?? false, op, stats.GuessCard, options);
        }

        if (info.IsUnique && op == ComparisonOperator.Equal)
        {
            var useUnique = (options.EffectiveCompatibilityLevel < 160 && !options.QueryOptimizerHotfixesEnabled)
                || info.LeadingStats is null
                || HistogramEvaluator.IsValueInHistogramRange(info.LeadingStats, value);
            if (useUnique)
            {
                var cardDenom = stats.RowCount > 0.0 ? stats.RowCount : 0.0;
                return cardDenom <= 0.0
                    ? 0.0
                    : CardinalityConstants.ClampSelectivity(1.0 / cardDenom);
            }
        }

        var delivery = FilteredStatsSelector.Deliver(
            stats, new ScaComp(op, new ScaColRef(colRef), new ScaConst(value, null, false), isNullSafe), colRefs, options);
        if (delivery.FilterColumns.Contains(colRef))
        {
            return delivery.FilterSelectivity;
        }

        if (delivery.Columns.TryGetValue(colRef, out var source))
        {
            return EvaluateFromFiltered(stats, colRef, source, scoped => EvaluateComparison(scoped, colRef, term, colRefs, options));
        }

        if (info.LeadingStats is { } stat)
        {
            if (value is string literal && op is ComparisonOperator.Equal or ComparisonOperator.NotEqual
                && !EngineSqlSortOrder.EqualityOnStringLiteralIsModelled(ColumnTypeOf(info), literal))
            {
                throw new UnmodeledEstimateException("An equality predicate on a string column with a case-sensitive or binary collation, or against a value longer than the column, is not modelled in the histogram estimate.");
            }

            using var stringOrder = value is string ? HistogramEvaluator.UseStringOrder(ColumnTypeOf(info)) : null;
            return op switch
            {
                ComparisonOperator.Equal => EngineHistogramCalculator.EvaluateEquality(stat, value, stats.BaseRowCount, options),
                ComparisonOperator.NotEqual => isNullSafe
                    ? CardinalityConstants.ClampSelectivity(1.0 - EngineHistogramCalculator.EvaluateEquality(stat, value, stats.BaseRowCount, options))
                    : CardinalityConstants.ClampSelectivity(1.0 - info.NullFraction - EngineHistogramCalculator.EvaluateEquality(stat, value, stats.BaseRowCount, options)),
                ComparisonOperator.LessThan => EngineHistogramCalculator.EvaluateInterval(stat, null, false, value, false, stats.BaseRowCount, options, ColumnTypeOf(info)),
                ComparisonOperator.LessThanOrEqual => EngineHistogramCalculator.EvaluateInterval(stat, null, false, value, true, stats.BaseRowCount, options, ColumnTypeOf(info)),
                ComparisonOperator.GreaterThan => EngineHistogramCalculator.EvaluateInterval(stat, value, false, null, false, stats.BaseRowCount, options, ColumnTypeOf(info)),
                ComparisonOperator.GreaterThanOrEqual => EngineHistogramCalculator.EvaluateInterval(stat, value, true, null, false, stats.BaseRowCount, options, ColumnTypeOf(info)),
                _ => DefaultSelectivityForOperator(op),
            };
        }

        if (op == ComparisonOperator.Equal)
        {
            return CardinalityConstants.ClampSelectivity(1.0 / Math.Max(1.0, info.DistinctCount));
        }

        if (op == ComparisonOperator.NotEqual)
        {
            var eq = 1.0 / Math.Max(1.0, info.DistinctCount);
            return CardinalityConstants.ClampSelectivity(1.0 - info.NullFraction - eq);
        }

        return DefaultSelectivityForOperator(op);
    }

    private static bool IsOuterReferenceComparison(EngineStatsState stats, ColRefId left, ColRefId right, ColRefTable colRefs, bool byInstance)
    {
        if (left.Value < 0 || right.Value < 0 || left.Value >= colRefs.Count || right.Value >= colRefs.Count)
        {
            return false;
        }

        var leftTable = colRefs.All[left.Value].BaseTable;
        var rightTable = colRefs.All[right.Value].BaseTable;
        return leftTable is not null
            && rightTable is not null
            && (!ReferenceEquals(leftTable, rightTable) || (byInstance && colRefs.All[left.Value].TableReference != colRefs.All[right.Value].TableReference))
            && stats.ColumnStats.ContainsKey(left) != stats.ColumnStats.ContainsKey(right);
    }

    private static bool IsBitColumn(ColRefTable colRefs, ColRefId colRef) =>
        colRef.Value >= 0 && colRef.Value < colRefs.Count
        && colRefs.All[colRef.Value].Type is { Category: SilentScan.Core.TypeInference.SqlTypeCategory.Bit };

    private static double LegacyBitEquality(EngineStatsState stats, ColRefTable colRefs, params ColRefId[] columns) =>
        columns.Any(column => colRefs.All[column.Value].IsNullable || stats.NullExtendedColumns.Contains(column))
            ? CardinalityConstants.NullableBitEqual
            : CardinalityConstants.BitEqual;

    private static double EvaluateSameTableColComparison(
        EngineStatsState stats,
        ColRefId leftCol,
        ColRefId rightCol,
        ComparisonOperator op,
        bool isNullSafe,
        CardinalityModelOptions options)
    {
        if (leftCol == rightCol)
        {
            if (op is ComparisonOperator.Equal or ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.LessThanOrEqual)
            {
                return isNullSafe ? 1.0 : CardinalityConstants.ClampSelectivity(1.0 - EvaluateNullPredicate(stats, leftCol, isNotNull: false));
            }

            return 0.0;
        }

        if (options.Estimator == CardinalityEstimator.Legacy)
        {
            return stats.ColumnStats.TryGetValue(leftCol, out var left) && stats.ColumnStats.TryGetValue(rightCol, out var right)
                ? LegacyColumnComparisonGuess(stats, left, right, op, isNullSafe)
                : DefaultSelectivityForOperator(op);
        }

        return DefaultSelectivityForOperator(op);
    }

    private static double LegacyColumnComparisonGuess(
        EngineStatsState stats,
        ColRefStatInfo left,
        ColRefStatInfo right,
        ComparisonOperator op,
        bool isNullSafe)
    {
        var selectivity = op switch
        {
            ComparisonOperator.Equal => LegacyColumnEquality(stats, left, right),
            ComparisonOperator.NotEqual => 1.0 - LegacyColumnEquality(stats, left, right),
            _ => CardinalityConstants.SelectivityGreaterThan,
        };
        if (!isNullSafe)
        {
            foreach (var column in new[] { left, right })
            {
                if (column.LeadingStats is { HistogramSteps.Count: > 0 })
                {
                    selectivity *= EvaluateNullPredicate(stats, column.ColRef, isNotNull: true);
                }
            }
        }

        return CardinalityConstants.ClampSelectivity(selectivity);
    }

    private static double LegacyColumnEquality(EngineStatsState stats, ColRefStatInfo left, ColRefStatInfo right) =>
        LegacyColumnFrequency(stats, left) is { } first && LegacyColumnFrequency(stats, right) is { } second
            ? Math.Min(CardinalityConstants.SelectivityEqual, Math.Min(first, second) / Math.Max(first, second))
            : CardinalityConstants.SelectivityEqual;

    private static double? LegacyColumnFrequency(EngineStatsState stats, ColRefStatInfo column)
    {
        if (column.IsUnique)
        {
            return 1.0;
        }

        return column.LeadingStats?.DensityVector is { Count: > 0 } densities && densities[0].AllDensity > 0.0
            ? stats.BaseRowCount * densities[0].AllDensity
            : null;
    }

    private static double EvaluateBetween(
        EngineStatsState stats,
        ColRefId colRef,
        object? low,
        object? high,
        bool isNot,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (low is null && high is null)
        {
            return 0.0;
        }

        if (low is null || high is null)
        {
            if (!isNot)
            {
                return 0.0;
            }

            return low is null
                ? EvaluateComparison(stats, colRef, new ComparisonTerm(ComparisonOperator.GreaterThan, high, false), colRefs, options)
                : EvaluateComparison(stats, colRef, new ComparisonTerm(ComparisonOperator.LessThan, low, false), colRefs, options);
        }

        double sel;
        if (stats.ColumnStats.TryGetValue(colRef, out var info) && info.LeadingStats is { } stat)
        {
            sel = EngineHistogramCalculator.EvaluateInterval(stat, low, true, high, true, stats.BaseRowCount, options, ColumnTypeOf(info));
        }
        else
        {
            sel = CardinalityConstants.SelectivityGreaterThan * CardinalityConstants.SelectivityGreaterThan;
        }

        if (!isNot)
        {
            return sel;
        }

        var nullFraction = EvaluateNullPredicate(stats, colRef, isNotNull: false);
        return CardinalityConstants.ClampSelectivity(1.0 - sel - nullFraction);
    }

    private static double EvaluateInList(
        EngineStatsState stats,
        ColRefId colRef,
        EquatableList<ScalarOp> values,
        bool isNot,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (values.Count == 0)
        {
            return isNot ? 1.0 : 0.0;
        }

        if (isNot
            && options.Estimator == CardinalityEstimator.Legacy
            && values.Count >= 2
            && values.All(static value => value is ScaParam))
        {
            return GuessedColumnsSelectivity(stats.GuessCard, values.Count);
        }

        var seenConsts = new HashSet<object?>();
        var itemSels = new List<double>(values.Count);
        var unknownCount = 0;
        foreach (var v in values)
        {
            if (v is ScaConst c)
            {
                if (c.IsNull)
                {
                    if (isNot)
                    {
                        return 0.0;
                    }

                    continue;
                }

                if (!seenConsts.Add(c.Value))
                {
                    continue;
                }

                itemSels.Add(EvaluateComparison(stats, colRef, new ComparisonTerm(ComparisonOperator.Equal, c.Value, false), colRefs, options));
            }
            else
            {
                unknownCount++;
                if (isNot)
                {
                    continue;
                }

                itemSels.Add(stats.ColumnStats.TryGetValue(colRef, out var info)
                    ? EqualityWithAnUnknownValue(info, countsNullAsAValue: false)
                    : CardinalityConstants.SelectivityEqual);
            }
        }

        if (itemSels.Count == 0 && unknownCount == 0)
        {
            return 0.0;
        }

        var nullFraction = EvaluateNullPredicate(stats, colRef, isNotNull: false);
        if (unknownCount > 0)
        {
            if (!isNot)
            {
                return FilterCardinalityEstimator.CombineOr(itemSels, options);
            }

            var notItemSels = new List<double>(itemSels.Count + unknownCount);
            notItemSels.AddRange(Enumerable.Repeat(
                EvaluateParameterComparison(stats, colRef, ComparisonOperator.NotEqual, false, colRefs, options), unknownCount));
            foreach (var s in itemSels)
            {
                notItemSels.Add(CardinalityConstants.ClampSelectivity(1.0 - nullFraction - s));
            }

            return FilterCardinalityEstimator.CombineAnd(notItemSels, options);
        }

        var sum = 0.0;
        foreach (var s in itemSels)
        {
            sum += s;
        }

        var maxPossible = Math.Max(0.0, 1.0 - nullFraction);
        var clamped = Math.Min(maxPossible, CardinalityConstants.ClampSelectivity(sum));
        return isNot
            ? CardinalityConstants.ClampSelectivity(Math.Max(0.0, maxPossible - clamped))
            : clamped;
    }

    private static TypeInference.SqlType? ColumnTypeOf(ColRefStatInfo info) =>
        info.SourceTable?.Columns.FirstOrDefault(c => string.Equals(c.Name, info.ColumnName, StringComparison.OrdinalIgnoreCase))?.Type;

    private static double EvaluateLike(
        EngineStatsState stats,
        ColRefId colRef,
        string pattern,
        bool isNot,
        ScalarOp? escape,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        var info = stats.ColumnStats.GetValueOrDefault(colRef);
        return LikeEstimation.Estimate(
            new LikeEstimation.Predicate(pattern, isNot, escape),
            info?.LeadingStats,
            new LikeEstimation.Column(info is null ? null : ColumnTypeOf(info), EvaluateNullPredicate(stats, colRef, isNotNull: false), stats.BaseRowCount, info is { IsUnique: true } ? stats.RowCount : null),
            options,
            literal => EvaluateComparison(stats, colRef, new ComparisonTerm(ComparisonOperator.Equal, literal, false), colRefs, options));
    }

    private readonly record struct StringSummaryTerm(ColRefId Column, string Pattern, bool Negated);

    private static bool TryGetStringSummaryTerm(EngineStatsState stats, ScalarOp predicate, out StringSummaryTerm term)
    {
        term = default;
        var negated = false;
        if (predicate is ScaLogical { Operator: LogicalBoolOp.Not } notOp && notOp.Children.Count == 1)
        {
            negated = true;
            predicate = notOp.Children[0];
        }

        if (predicate is not ScaLike { Column: ScaColRef likeColumn, Pattern: ScaConst { Value: string pattern }, Escape: null } like
            || (!pattern.Contains('%') && !pattern.Contains('_'))
            || pattern.All(static ch => ch == '%')
            || !stats.ColumnStats.TryGetValue(likeColumn.ColRef, out var info)
            || info.LeadingStats is not { StatsStreamRaw: not null })
        {
            return false;
        }

        term = new StringSummaryTerm(likeColumn.ColRef, pattern, negated ^ like.IsNot);
        return true;
    }

    private static Dictionary<int, List<int>> FindStringSummaryGroups(EngineStatsState stats, IReadOnlyList<ScalarOp> predicates, bool isAnd)
    {
        var byColumn = new Dictionary<ColRefId, List<int>>();
        for (var i = 0; i < predicates.Count; i++)
        {
            if (TryGetStringSummaryTerm(stats, predicates[i], out var term))
            {
                if (!byColumn.TryGetValue(term.Column, out var members))
                {
                    members = [];
                    byColumn[term.Column] = members;
                }

                members.Add(i);
            }
        }

        var result = new Dictionary<int, List<int>>();
        foreach (var (column, members) in byColumn)
        {
            for (var j = 0; j < predicates.Count; j++)
            {
                if (!members.Contains(j)
                    && predicates[j].UsedColRefs().Contains(column)
                    && !IsIndependentCompanionOfStringSummary(stats, predicates[j], column, predicates, members, isAnd))
                {
                    throw new UnmodeledEstimateException("A pattern predicate over a string summary is combined with another predicate on the same column, which is not modelled.");
                }
            }

            if (members.Count < 2)
            {
                continue;
            }

            foreach (var member in members)
            {
                result[member] = members;
            }
        }

        return result;
    }

    private static string LiteralPrefix(string pattern)
    {
        var end = pattern.IndexOfAny(['%', '_', '[']);
        return end < 0 ? pattern : pattern[..end];
    }

    private static bool IsIndependentCompanionOfStringSummary(
        EngineStatsState stats,
        ScalarOp companion,
        ColRefId column,
        IReadOnlyList<ScalarOp> predicates,
        List<int> members,
        bool isAnd)
    {
        var info = stats.ColumnStats[column];
        if (!EngineStringSummary.IsSupportedColumn(ColumnTypeOf(info), out var sortId))
        {
            return false;
        }

        var prefixes = members
            .Select(member => TryGetStringSummaryTerm(stats, predicates[member], out var term) && !term.Negated ? LiteralPrefix(term.Pattern) : string.Empty)
            .Where(prefix => prefix.Length > 0)
            .ToList();

        bool OutsideEveryPrefix(string constant, bool lowerBound, bool upperBound, bool strictUpper = false)
        {
            if (!EngineSqlSortOrder.TryRawBytes(constant, false, out var constantBytes))
            {
                return true;
            }

            foreach (var prefix in prefixes)
            {
                EngineSqlSortOrder.TryRawBytes(prefix, false, out var prefixBytes);
                var head = constantBytes.Length >= prefixBytes.Length ? constantBytes[..prefixBytes.Length] : constantBytes;
                var relation = sortId == EngineSqlSortOrder.BinarySortId ? EngineSqlSortOrder.CompareBinary(head, prefixBytes) : EngineSqlSortOrder.TryGet(sortId, out var order) ? order.CompareStrings(head, prefixBytes) : 0;
                if (relation == 0 && constantBytes.Length >= prefixBytes.Length)
                {
                    if (strictUpper && constantBytes.Length == prefixBytes.Length)
                    {
                        return true;
                    }

                    continue;
                }

                if (lowerBound && !upperBound && relation < 0)
                {
                    continue;
                }

                if (upperBound && !lowerBound && relation > 0)
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        switch (companion)
        {
            case ScaIsNull { Child: ScaColRef, IsNotNull: true }:
                return true;
            case ScaIsNull { Child: ScaColRef }:
                return !isAnd;
            case ScaComp { IsNullSafe: false } comparison:
            {
                var (constant, op) = comparison switch
                {
                    { Left: ScaColRef, Right: ScaConst { IsNull: false, Value: string value } } => (value, comparison.Operator),
                    { Left: ScaConst { IsNull: false, Value: string value }, Right: ScaColRef } => (value, ScalarOp.FlipComparison(comparison.Operator)),
                    _ => (null, comparison.Operator),
                };
                if (constant is null)
                {
                    return false;
                }

                if (!isAnd || op == ComparisonOperator.NotEqual)
                {
                    return EngineSqlSortOrder.TryRawBytes(constant, false, out _);
                }

                var lower = op is ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.Equal;
                var upper = op is ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual or ComparisonOperator.Equal;
                return !OutsideEveryPrefix(constant, lower, upper, op == ComparisonOperator.LessThan);
            }

            case ScaBetween { IsNot: false, Column: ScaColRef, Low: ScaConst { IsNull: false, Value: string low }, High: ScaConst { IsNull: false, Value: string high } }:
                return !isAnd
                    ? EngineSqlSortOrder.TryRawBytes(low, false, out _) && EngineSqlSortOrder.TryRawBytes(high, false, out _)
                    : !OutsideEveryPrefix(low, true, false) && !OutsideEveryPrefix(high, false, true);
            default:
                return false;
        }
    }

    private static double EvaluateStringSummaryGroup(EngineStatsState stats, IReadOnlyList<ScalarOp> predicates, List<int> members, bool isAnd)
    {
        var terms = new List<(string Pattern, bool Negated)>(members.Count);
        var column = default(ColRefId);
        foreach (var member in members)
        {
            if (!TryGetStringSummaryTerm(stats, predicates[member], out var term))
            {
                throw new UnmodeledEstimateException("A pattern predicate over a string summary could not be resolved.");
            }

            column = term.Column;
            terms.Add((term.Pattern, term.Negated));
        }

        var info = stats.ColumnStats[column];
        if (info.LeadingStats is not { FilterDefinition: null, StatsStreamRaw: { } stream }
            || !EngineStringSummary.IsSupportedColumn(ColumnTypeOf(info), out var sortId)
            || EngineStringSummary.TryParse(stream, ColumnTypeOf(info)) is not { } summary
            || !summary.TryProbability(terms, isAnd, sortId, out var probability))
        {
            throw new UnmodeledEstimateException("The string summary of the column cannot answer the combined pattern predicates.");
        }

        return CardinalityConstants.ClampSelectivity(probability);
    }

    private static ColRefId? TryGetNullRejectingColumn(ScalarOp expr) => expr switch
    {
        ScaComp { IsNullSafe: false, Left: ScaColRef l, Right: ScaConst { IsNull: false } } => l.ColRef,
        ScaComp { IsNullSafe: false, Left: ScaConst { IsNull: false }, Right: ScaColRef r } => r.ColRef,
        ScaBetween { Column: ScaColRef b, Low: ScaConst { IsNull: false }, High: ScaConst { IsNull: false } } => b.ColRef,
        ScaInList { Column: ScaColRef i } => i.ColRef,
        ScaLike { Column: ScaColRef k } => k.ColRef,
        _ => null,
    };

    private static double CombineConjunctSelectivities(
        List<double> selectivities,
        EngineStatsState stats,
        List<ScalarOp> conjuncts,
        CardinalityModelOptions options)
    {
        var eqCols = new List<ColRefId>();
        var eqSels = new List<double>();
        var nonEqSels = new List<double>();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            var c = conjuncts[i];
            if (c is ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef l, Right: ScaConst })
            {
                eqCols.Add(l.ColRef);
                eqSels.Add(selectivities[i]);
            }
            else if (c is ScaComp { Operator: ComparisonOperator.Equal, Left: ScaConst, Right: ScaColRef r })
            {
                eqCols.Add(r.ColRef);
                eqSels.Add(selectivities[i]);
            }
            else
            {
                nonEqSels.Add(selectivities[i]);
            }
        }

        if (eqCols.Count >= 2 && TryGetCompositeUniqueKeySelectivity(stats, eqCols, conjuncts, options, out var uniqueSel))
        {
            if (nonEqSels.Count == 0)
            {
                return uniqueSel;
            }

            nonEqSels.Insert(0, uniqueSel);
            return FilterCardinalityEstimator.CombineAnd(nonEqSels, options);
        }

        if (options.Estimator == CardinalityEstimator.Legacy
            && LegacyMultiColumnDensity.FilterSelectivity(stats, conjuncts, selectivities) is { } legacy)
        {
            return CardinalityConstants.ClampSelectivity(legacy);
        }

        if (eqCols.Count >= 2 && stats.TryFindMultiColDensity(eqCols, out var allDensity))
        {
            var clampedDensity = CardinalityConstants.ClampSelectivity(allDensity);
            var eqCombined = CardinalityConstants.ClampSelectivity(
                FilterCardinalityEstimator.CombineMultiColumnEqualitySelectivities(
                    eqSels, clampedDensity, leadDensity: null, leadSel: null, options));

            if (nonEqSels.Count == 0)
            {
                return eqCombined;
            }

            nonEqSels.Insert(0, eqCombined);
            return FilterCardinalityEstimator.CombineAnd(nonEqSels, options);
        }

        return FilterCardinalityEstimator.CombineAnd(selectivities, options);
    }

    private static double EqualityWithAnUnknownValue(ColRefStatInfo info, bool countsNullAsAValue)
    {
        if (countsNullAsAValue || info.NullFraction <= 0.0)
        {
            return CardinalityConstants.ClampSelectivity(1.0 / Math.Max(1.0, info.DistinctCount));
        }

        return CardinalityConstants.ClampSelectivity((1.0 - info.NullFraction) / Math.Max(1.0, info.DistinctCount - 1.0));
    }

    private static bool ComparesAColumnWithAnUnknownValue(EngineStatsState stats, ScaComp comparison, ColRefTable colRefs) =>
        comparison switch
        {
            { Left: ScaColRef, Right: ScaParam } or { Left: ScaParam, Right: ScaColRef } => true,
            { Left: ScaColRef left, Right: ScaColRef right } => IsOuterReferenceComparison(stats, left.ColRef, right.ColRef, colRefs, byInstance: true),
            _ => false,
        };

    private static ComparisonOperator NegatedComparison(ComparisonOperator op) =>
        op switch
        {
            ComparisonOperator.Equal => ComparisonOperator.NotEqual,
            ComparisonOperator.NotEqual => ComparisonOperator.Equal,
            ComparisonOperator.LessThan => ComparisonOperator.GreaterThanOrEqual,
            ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThan,
            ComparisonOperator.GreaterThan => ComparisonOperator.LessThanOrEqual,
            ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThan,
            _ => op,
        };

    private static double EvaluateParameterComparison(
        EngineStatsState stats,
        ColRefId colRef,
        ComparisonOperator op,
        bool isNullSafe,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (op == ComparisonOperator.NotEqual && options.Estimator == CardinalityEstimator.New)
        {
            return DefaultSelectivityForOperator(op);
        }

        if (options.Estimator == CardinalityEstimator.Legacy
            && op == ComparisonOperator.NotEqual
            && IsBitColumn(colRefs, colRef))
        {
            return CardinalityConstants.ClampSelectivity(1.0 - LegacyBitEquality(stats, colRefs, colRef));
        }

        if (options.Estimator == CardinalityEstimator.Legacy
            && op != ComparisonOperator.Equal
            && stats.ColumnStats.TryGetValue(colRef, out var compared)
            && AggregateFilterEstimate.LegacyUnknownShare(op, isNullSafe ? 1.0 : 1.0 - compared.NullFraction, stats.GuessCard) is { } guessed)
        {
            return guessed;
        }

        if (!stats.ColumnStats.TryGetValue(colRef, out var info))
        {
            var meta = colRef.Value >= 0 && colRef.Value < colRefs.Count ? colRefs.All[colRef.Value] : null;
            var isBit = meta?.Type is { Category: SilentScan.Core.TypeInference.SqlTypeCategory.Bit };
            return FilterCardinalityEstimator.NoStatsComparisonSelectivity(
                isBit, meta?.IsNullable ?? false, op, stats.GuessCard, options);
        }

        if (op is ComparisonOperator.Equal or ComparisonOperator.NotEqual)
        {
            var uniqueSel = stats.RowCount <= 0.0 ? 0.0 : CardinalityConstants.ClampSelectivity(1.0 / stats.RowCount);
            var eqSel = info.IsUnique
                ? uniqueSel
                : EqualityWithAnUnknownValue(info, isNullSafe && options.Estimator != CardinalityEstimator.New);
            if (op == ComparisonOperator.Equal)
            {
                return eqSel;
            }

            return isNullSafe
                ? CardinalityConstants.ClampSelectivity(1.0 - eqSel)
                : CardinalityConstants.ClampSelectivity(1.0 - info.NullFraction - eqSel);
        }

        return DefaultSelectivityForOperator(op);
    }

    private static bool TryGetCompositeUniqueKeySelectivity(
        EngineStatsState stats,
        List<ColRefId> eqCols,
        List<ScalarOp> conjuncts,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (!stats.ColumnStats.TryGetValue(eqCols[0], out var firstInfo) || firstInfo.SourceTable is not { } table)
        {
            return false;
        }

        var eqByName = new Dictionary<string, (ColRefStatInfo Info, object? Value)>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < conjuncts.Count; i++)
        {
            ColRefId? col = null;
            object? val = null;
            if (conjuncts[i] is ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef l, Right: ScaConst rc })
            {
                col = l.ColRef;
                val = rc.IsNull ? null : rc.Value;
            }
            else if (conjuncts[i] is ScaComp { Operator: ComparisonOperator.Equal, Left: ScaConst lc, Right: ScaColRef r })
            {
                col = r.ColRef;
                val = lc.IsNull ? null : lc.Value;
            }

            if (col.HasValue && stats.ColumnStats.TryGetValue(col.Value, out var colInfo) && colInfo.ColumnName is not null)
            {
                eqByName[colInfo.ColumnName] = (colInfo, val);
            }
        }

        foreach (var index in table.Indexes)
        {
            if (!index.IsUnique || index.KeyColumns.Count < 2 || index.FilterDefinition is not null)
            {
                continue;
            }

            var allMatched = true;
            var inBounds = true;
            foreach (var keyCol in index.KeyColumns)
            {
                if (!eqByName.TryGetValue(keyCol, out var matched))
                {
                    allMatched = false;
                    break;
                }

                if ((options.EffectiveCompatibilityLevel >= 160 || options.QueryOptimizerHotfixesEnabled)
                    && matched.Info.LeadingStats is not null
                    && !HistogramEvaluator.IsValueInHistogramRange(matched.Info.LeadingStats, matched.Value))
                {
                    inBounds = false;
                }
            }

            if (allMatched && inBounds)
            {
                selectivity = stats.RowCount <= 0.0 ? 0.0 : CardinalityConstants.ClampSelectivity(1.0 / stats.RowCount);
                return true;
            }
        }

        return false;
    }

    private static double DefaultSelectivityForOperator(ComparisonOperator op) =>
        CardUtilSql12.ProbGuessFromCmp(EngineHistogramJoinWalk.CmpCode(op) ?? 0);
}
