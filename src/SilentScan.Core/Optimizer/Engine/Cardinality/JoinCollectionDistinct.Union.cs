using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record UnionDistinctArm(EngineStatsState State, List<ColRefId> Columns);

internal static partial class JoinCollectionDistinct
{
    private const int UnionChildPlanFlags = CardUtilSql12.DistinctRequireStatistics | CardUtilSql12.DistinctAllowPartialCover;

    private sealed record UnionColumnHistogram(List<WalkHistogram?> Histograms, List<ConstraintDomain?> Constants);

    public static double? UnionDistinct(
        double unionRows,
        IReadOnlyList<ColRefId> requested,
        IReadOnlyList<UnionDistinctArm> arms,
        CardinalityModelOptions options)
    {
        if (arms.Any(static arm => !arm.State.IsFilteredLeaf && Of(arm.State) is null))
        {
            return null;
        }

        if (requested.Count == 0 || unionRows <= TrivialOrUniqueRows)
        {
            return Math.Min(1.0, unionRows);
        }

        try
        {
            return UnionDistinctOfArms(unionRows, requested, arms, options);
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    private static double? UnionDistinctOfArms(
        double unionRows,
        IReadOnlyList<ColRefId> requested,
        IReadOnlyList<UnionDistinctArm> arms,
        CardinalityModelOptions options)
    {
        var plans = arms
            .Select(arm => PlanState(arm.State, ColRefSet.From(arm.Columns), UnionChildPlanFlags, options))
            .ToList();
        var covered = new bool[requested.Count];
        for (var i = 0; i < arms.Count; i++)
        {
            if (plans[i] is not { } plan)
            {
                continue;
            }

            for (var column = 0; column < requested.Count; column++)
            {
                covered[column] |= plan.Covered.Contains(arms[i].Columns[column]);
            }
        }

        var values = new List<double>();
        for (var column = 0; column < requested.Count; column++)
        {
            if (covered[column])
            {
                continue;
            }

            if (ArmHistograms(arms, column, options) is not { } histograms)
            {
                return null;
            }

            if (histograms.Histograms.Count == 0)
            {
                covered[column] = true;
                continue;
            }

            if (UnionHistogramDistinct(histograms, arms, options) is not { } distinct)
            {
                return null;
            }

            values.Add(CardUtilSql12.CardDistinctFromHistogram(unionRows, distinct));
        }

        var throughArms = Enumerable.Range(0, requested.Count).Where(column => covered[column]).ToList();
        var rows = 0.0;
        if (throughArms.Count > 0)
        {
            var armRows = new double[arms.Count];
            var armDistinct = new double[arms.Count];
            for (var i = 0; i < arms.Count; i++)
            {
                var columns = ColRefSet.From(throughArms.Select(column => arms[i].Columns[column]));
                var plan = plans[i] is { } known && columns.IsSubsetOf(known.Covered)
                    ? known
                    : PlanState(arms[i].State, columns, 0, options);
                if (plan is null)
                {
                    return null;
                }

                var input = new Input(true, new EngineDistinctContext(), []);
                armRows[i] = ArmCardForColumns(arms[i].State, columns, options);
                var value = plan.Value(input);
                if (value <= 0.0)
                {
                    value = Math.Min(armRows[i], 1.0);
                }

                armDistinct[i] = Math.Min(value, arms[i].State.RowCount);
                rows = EngineHistogramJoinWalk.Clamp(rows + armRows[i]);
            }

            values.Add(EngineHistogramConcat.DistinctUnionAll(armRows, armDistinct));
        }
        else if (values.Count > 1)
        {
            foreach (var arm in arms)
            {
                rows = EngineHistogramJoinWalk.Clamp(rows + ArmCardForColumns(arm.State, ColRefSet.From(arm.Columns), options));
            }
        }

        if (values.Count != 1)
        {
            return GroupByAndTopCardinalityEstimator.CombineDistinctCounts(rows, values, options);
        }

        var single = values[0];
        if (single <= 0.0)
        {
            single = Math.Min(unionRows, 1.0);
        }

        return Math.Min(single, unionRows);
    }

    private static double ArmCardForColumns(EngineStatsState state, ColRefSet columns, CardinalityModelOptions options) =>
        Of(state) is { } collection
            ? CardForColumns(collection, columns, new Input(true, new EngineDistinctContext(), []), options)
            : state.RowCount;

    private static UnionColumnHistogram? ArmHistograms(
        IReadOnlyList<UnionDistinctArm> arms,
        int column,
        CardinalityModelOptions options)
    {
        var histograms = new List<WalkHistogram?>(arms.Count);
        var constants = new List<ConstraintDomain?>(arms.Count);
        foreach (var arm in arms)
        {
            var id = arm.Columns[column];
            if (!arm.State.ColumnStats.TryGetValue(id, out var info))
            {
                var domain = arm.State.Constraints.GetDomain(id);
                if (!IsOneValue(domain))
                {
                    return null;
                }

                histograms.Add(null);
                constants.Add(domain);
                continue;
            }

            if (info.AlignedHistogram is null && (info.Context?.Statistic ?? info.LeadingStats) is not { HistogramSteps.Count: > 0 })
            {
                histograms.Add(null);
                constants.Add(null);
                continue;
            }

            if (JoinCeCalculator.JoinInputHistogram(info, arm.State, id, true, options.IntervalTranslationLevel) is not { } histogram)
            {
                return null;
            }

            histograms.Add(histogram);
            constants.Add(null);
        }

        return histograms.TrueForAll(static histogram => histogram is null) && constants.TrueForAll(static domain => domain is null)
            ? new UnionColumnHistogram([], [])
            : new UnionColumnHistogram(histograms, constants);
    }

    private static bool IsOneValue(ConstraintDomain domain) =>
        domain.Intervals.Count == 0
            ? domain.AllowsNull
            : !domain.AllowsNull
                && domain.Intervals is [var only]
                && only.Low.IsInclusive
                && only.High.IsInclusive
                && only.Low.CompareTo(only.High) == 0;

    private static double? UnionHistogramDistinct(
        UnionColumnHistogram column,
        IReadOnlyList<UnionDistinctArm> arms,
        CardinalityModelOptions options)
    {
        if (column.Histograms.Find(static histogram => histogram is not null) is not { } shape)
        {
            var points = column.Constants
                .Where(static domain => domain is { Intervals.Count: > 0 })
                .Select(static domain => domain!.Intervals[0].Low)
                .Distinct()
                .Count();
            return points + (column.Constants.Exists(static domain => domain is { Intervals.Count: 0 }) ? 1 : 0);
        }

        var inputs = new List<ConcatInput>(arms.Count);
        var allRows = 0.0;
        var rowsWithHistogram = 0.0;
        for (var i = 0; i < arms.Count; i++)
        {
            var rows = arms[i].State.RowCount;
            allRows = EngineHistogramJoinWalk.Clamp(allRows + rows);
            if (column.Histograms[i] is null && column.Constants[i] is null)
            {
                continue;
            }

            var histogram = column.Histograms[i] is { } own
                ? Homogenized(own)
                : ConstantHistogram(column.Constants[i]!, rows, shape);
            if (histogram is null)
            {
                return null;
            }

            rowsWithHistogram = EngineHistogramJoinWalk.Clamp(rowsWithHistogram + rows);
            var factor = histogram.TotalDistinctUpper > histogram.TotalDistinct && histogram.TotalRows > 0.0
                ? rows / histogram.TotalRows
                : 1.0;
            inputs.Add(new ConcatInput(histogram, factor));
        }

        var scale = rowsWithHistogram > 0.0 ? EngineHistogramJoinWalk.Clamp(allRows / rowsWithHistogram) : 1.0;
        return EngineHistogramConcat.Concat(inputs, scale, options.EffectiveCompatibilityLevel)?.TotalDistinct;
    }

    private static WalkHistogram Homogenized(WalkHistogram histogram)
    {
        if (histogram.Steps.Length <= 1)
        {
            return histogram;
        }

        var rows = 0.0;
        var distinct = 0.0;
        var upper = 0.0;
        foreach (var step in histogram.Steps)
        {
            rows = EngineHistogramJoinWalk.Clamp(rows + step.Rows);
            distinct = EngineHistogramJoinWalk.Clamp(distinct + step.Distinct);
            upper = EngineHistogramJoinWalk.Clamp(upper + step.DistinctUpper);
        }

        return new WalkHistogram(
            histogram.MinKey,
            histogram.MinDensity,
            histogram.MinDistinct,
            histogram.MinDistinctUpper,
            [new WalkStep(histogram.Steps[^1].Key, rows, distinct, upper)],
            histogram.NullDensity,
            histogram.NullDistinct,
            histogram.NullDistinctUpper,
            histogram.Kind,
            histogram.Discrete);
    }

    private static WalkHistogram? ConstantHistogram(ConstraintDomain domain, double rows, WalkHistogram shape)
    {
        if (domain.Intervals.Count == 0)
        {
            return new WalkHistogram(shape.MinKey, 0.0, 0.0, 0.0, [], rows, 1.0, 1.0, shape.Kind, shape.Discrete);
        }

        object? key = shape.Kind switch
        {
            WalkKeyKind.Numeric => domain.Intervals[0].Low.NumericValue,
            WalkKeyKind.SortOrderString when shape.MinKey.Value is SqlSortString sample
                && domain.Intervals[0].Low.StringValue is { } text => new SqlSortString(text, sample.SortId),
            _ => null,
        };
        return key is null
            ? null
            : new WalkHistogram(new WalkKey(key, 0), rows, 1.0, 1.0, [], 0.0, 0.0, 0.0, shape.Kind, shape.Discrete);
    }
}
