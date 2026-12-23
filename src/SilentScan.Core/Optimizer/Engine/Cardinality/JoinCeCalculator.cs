using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public static class JoinCeCalculator
{
    private const double LegacyDensityEffectLimit = 0.9;
    private const int MaxLegacyContextEdges = 4;
    private const int FixesEnabledCompatibilityLevel = 150;
    private const double CardinalityAssumedUniqueDensity = 1.1;

    private static bool TryGuessSpanningComparison(
        RelJoin join,
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        LogicalProperties? leftProps,
        LogicalProperties? rightProps,
        out double selectivity)
    {
        selectivity = 1.0;
        if (options.Estimator == CardinalityEstimator.Legacy)
        {
            return TryGuessLegacyEquality(join, leftStats, rightStats, out selectivity);
        }

        if (NullCheckedEquality(join, leftStats, rightStats, options) is { } nullChecked)
        {
            selectivity = PlannedJoinSelectivity(
                leftStats,
                rightStats,
                new PlannedJoinPredicate(join.ResidualPredicate!, [nullChecked.Left], [nullChecked.Right], []),
                JoinUtility.TypeOf(join.Kind),
                options,
                leftProps,
                rightProps);
            return true;
        }

        if (options.Estimator != CardinalityEstimator.New
            || join.Predicates.Count != 0
            || join.ResidualPredicate is not ScaComp comparison
            || !(SpansBothSides(comparison.Left, leftStats, rightStats) || SpansBothSides(comparison.Right, leftStats, rightStats)))
        {
            return false;
        }

        var coarseGate = options.EffectiveCompatibilityLevel >= 130 || options.QueryOptimizerHotfixesEnabled;
        if (coarseGate && comparison.Operator == ComparisonOperator.Equal)
        {
            var used = comparison.UsedColRefs().ToList();
            if (!TryGetSource(used.Where(leftStats.ColumnStats.ContainsKey), colRefs, out _)
                || !TryGetSource(used.Where(rightStats.ColumnStats.ContainsKey), colRefs, out _))
            {
                return false;
            }
        }

        JoinComparisonCalculator? guess = coarseGate && comparison.Operator != ComparisonOperator.Equal
            ? new JoinComparisonCalculator(
                new FixedSelectivityCalculator(CardUtilSql12.ProbGuessFromCmp(EngineHistogramJoinWalk.CmpCode(comparison.Operator) ?? 0)),
                SupportsCoarseEstimation: true)
            : null;
        var request = new SemiSimpleJoinRequest(
            comparison,
            [SideProperties(leftStats, null, []), SideProperties(rightStats, null, [])],
            JoinUtility.TypeOf(join.Kind),
            coarseGate,
            UseDistinctCounts: false,
            ImpliedClasses: null,
            PlanComparison: _ => guess,
            PlanOneSidedConjuncts: null,
            CountOneSidedColumns: referenced => TryGetSource(referenced.ToList(), colRefs, out var source) && source.Kind == ScalarSourceKind.OneSource ? 1 : 2,
            PlanOneSidedPredicate: (_, _) => new FixedSelectivityCalculator(CardinalityConstants.SelectivityEqual),
            CardDistinct: (_, _, _) => throw new UnmodeledEstimateException("A distinct count for an expression comparison spanning both inputs is not modelled."),
            long.MaxValue,
            UnmodeledErrorSink.Instance)
        {
            ChildCardForColumns = JoinCardinalityEstimator.UseSimpleContainment(options)
                ? null
                : (side, columns) => SimpleJoinSideCard(side == 0 ? leftStats : rightStats, columns, options),
            SelfJoinFilterAdjustment = JoinCardinalityEstimator.UseSimpleContainment(options)
                ? null
                : () => SelfJoinPairsFilterFactor(leftStats, rightStats, options),
        };
        selectivity = SemiSimpleJoinProbability(request);
        return true;
    }

    private static double SimpleJoinSideCard(EngineStatsState state, ColRefSet columns, CardinalityModelOptions options) =>
        JoinCollectionDistinct.SimpleJoinCardForColumns(state, columns, options) ?? LeafCardForColumns(state, columns, false, options);

    private static bool TryGetSource(IEnumerable<ColRefId> columns, ColRefTable colRefs, out ScalarStatsInfo source)
    {
        var tables = new Dictionary<string, int>(StringComparer.Ordinal);
        var children = new List<ScalarStatsInfo>();
        foreach (var column in columns)
        {
            var metadata = colRefs.Get(column);
            if (metadata.BaseTable is null)
            {
                source = ScalarStatsInfo.None;
                return false;
            }

            var name = metadata.DebugName;
            var dot = name.LastIndexOf('.');
            var table = dot < 0 ? name : name[..dot];
            if (!tables.TryGetValue(table, out var id))
            {
                id = tables.Count;
                tables.Add(table, id);
            }

            children.Add(new ScalarStatsInfo(ScalarSourceKind.OneSource, id));
        }

        source = CardUtilSql12.CombineChildStatsInfo(children);
        return true;
    }

    private static double SemiSimpleJoinProbability(SemiSimpleJoinRequest request) =>
        CardUtilSql12.ProbCalculateJoin(
            null,
            null,
            () => null,
            () => CardUtilSql12.PlanSemiSimpleJoinEstimate(request),
            () => throw new UnmodeledEstimateException("The join predicate's own selectivity calculator is not modelled.")).Probability;

    private static DistinctPlanProperties SideProperties(EngineStatsState stats, LogicalProperties? props, IEnumerable<ColRefId> joinColumns) => new(
        stats.RowCount,
        ColRefSet.From(stats.ColumnStats.Keys.Where(c => stats.Constraints.IsConstant(c))),
        null,
        ColRefSet.From(stats.ColumnStats.Keys.Concat(joinColumns)),
        props?.UniqueKeys.Aggregate(ColRefSet.Empty, (all, key) => all.Union(key)) ?? ColRefSet.Empty,
        ColRefSet.Empty,
        columns => props?.HasUniqueKey(ColRefSet.From(columns)) ?? false,
        (included, _) => new DistinctPlan(DistinctPlanKind.Collection, included));

    private static double PlannedJoinSelectivity(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        PlannedJoinPredicate predicate,
        int joinType,
        CardinalityModelOptions options,
        LogicalProperties? leftProps,
        LogicalProperties? rightProps)
    {
        EngineStatsState[] stats = [leftStats, rightStats];
        DistinctPlanProperties[] sides =
        [
            SideProperties(leftStats, leftProps, predicate.LeftColumns),
            SideProperties(rightStats, rightProps, predicate.RightColumns),
        ];

        ColRefEquivalenceClasses? classes = null;
        if (options.EffectiveCompatibilityLevel >= 140)
        {
            classes = (leftProps?.EquivalenceClasses ?? ColRefEquivalenceClasses.Empty)
                .Merge(rightProps?.EquivalenceClasses ?? ColRefEquivalenceClasses.Empty);
            foreach (var (left, right) in predicate.Equalities)
            {
                classes = classes.AddEquality(left, right);
            }
        }

        double Distinct(int side, ColRefSet columns, bool useContext)
        {
            if (UsesCollectionDistinct(stats[side], columns.ToList(), options))
            {
                return LeafColumnsDistinct(stats[side], columns, useContext, options);
            }

            if (!useContext && !JoinUtility.FilteringJoin(joinType) && ReadsUnfilteredDistinct(stats[side], columns.ToList(), options))
            {
                return LeafColumnsDistinct(stats[side], columns, false, options);
            }

            return JoinUtility.FilteringJoin(joinType)
                ? FilteringSideDistinct(stats[side], columns.ToList(), JoinUtility.SideExposed(joinType, side == 0), options)
                : MultiColDistinct(stats[side], columns.ToList(), InnerSideCardinality(stats[side], options), options);
        }

        var request = new SemiSimpleJoinRequest(
            predicate.Condition,
            sides,
            joinType,
            options.EffectiveCompatibilityLevel >= 130 || options.QueryOptimizerHotfixesEnabled,
            UseDistinctCounts: !JoinCardinalityEstimator.UseSimpleContainment(options),
            classes,
            PlanComparison: _ => null,
            PlanOneSidedConjuncts: null,
            CountOneSidedColumns: columns => columns.Count,
            PlanOneSidedPredicate: (_, _) => null,
            CardDistinct: (side, plan, useContext) => CardUtilSql12.CardDistinct(
                plan.Kind,
                useContext,
                stats[side].RowCount,
                () => LeafCardForColumns(stats[side], plan.CoveredColumns, useContext, options),
                () => Distinct(side, plan.CoveredColumns.Except(sides[side].OffsetB0Columns), useContext)),
            long.MaxValue,
            UnmodeledErrorSink.Instance)
        {
            ChildCardForColumns = JoinCardinalityEstimator.UseSimpleContainment(options)
                ? null
                : (side, columns) => SimpleJoinSideCard(stats[side], columns, options),
            RedundantFilterAdjustment = (left, right) => RedundantFilterFactor(
                leftStats,
                rightStats,
                new JoinColPredicate(left, right, ComparisonOperator.Equal),
                JoinKind.Inner,
                options),
            SelfJoinFilterAdjustment = JoinCardinalityEstimator.UseSimpleContainment(options)
                ? null
                : () => SelfJoinPairsFilterFactor(leftStats, rightStats, options),
        };
        return SemiSimpleJoinProbability(request);
    }

    private static (ColRefId Left, ColRefId Right)? NullCheckedEquality(
        RelJoin join,
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.New
            || !(options.EffectiveCompatibilityLevel >= 130 || options.QueryOptimizerHotfixesEnabled)
            || join.Kind is not (JoinKind.Inner or JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi)
            || join.Predicates.Count != 0
            || join.ResidualPredicate is not ScaLogical { Operator: LogicalBoolOp.Or } disjunction)
        {
            return null;
        }

        (ColRefId Left, ColRefId Right)? found = null;
        var checkedColumns = new List<ColRefId>();
        foreach (var child in ScalarOp.FlattenDisjuncts(disjunction))
        {
            if (child is ScaIsNull { IsNotNull: false, Child: ScaColRef column })
            {
                checkedColumns.Add(column.ColRef);
                continue;
            }

            if (found is not null
                || child is not ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef first, Right: ScaColRef second })
            {
                return null;
            }

            if (leftStats.ColumnStats.ContainsKey(first.ColRef) && rightStats.ColumnStats.ContainsKey(second.ColRef))
            {
                found = (first.ColRef, second.ColRef);
            }
            else if (leftStats.ColumnStats.ContainsKey(second.ColRef) && rightStats.ColumnStats.ContainsKey(first.ColRef))
            {
                found = (second.ColRef, first.ColRef);
            }
            else
            {
                return null;
            }
        }

        return found is { } pair && checkedColumns.All(c => c == pair.Left || c == pair.Right) ? pair : null;
    }

    private sealed record PlannedJoinPredicate(
        ScalarOp Condition,
        IReadOnlyList<ColRefId> LeftColumns,
        IReadOnlyList<ColRefId> RightColumns,
        IReadOnlyList<(ColRefId Left, ColRefId Right)> Equalities)
    {
        public static PlannedJoinPredicate From(RelJoin join) => new(
            new ScaLogical(
                LogicalBoolOp.And,
                EquatableList.From<ScalarOp>(join.Predicates
                    .Select(p => (ScalarOp)new ScaComp(p.Operator, new ScaColRef(p.LeftCol), new ScaColRef(p.RightCol), p.IsNullSafeEqual))
                    .ToList())),
            join.Predicates.Select(p => p.LeftCol).ToList(),
            join.Predicates.Select(p => p.RightCol).ToList(),
            join.Predicates
                .Where(p => p.Operator == ComparisonOperator.Equal && !p.IsNullSafeEqual)
                .Select(p => (p.LeftCol, p.RightCol))
                .ToList());

        public static PlannedJoinPredicate WithResidual(RelJoin join)
        {
            var columnsOnly = From(join);
            var comparisons = (ScaLogical)columnsOnly.Condition;
            return columnsOnly with
            {
                Condition = comparisons with
                {
                    Children = EquatableList.From<ScalarOp>(comparisons.Children.Concat(ScalarOp.FlattenConjuncts(join.ResidualPredicate!)).ToList()),
                },
            };
        }
    }

    private static double InnerSideCardinality(EngineStatsState stats, CardinalityModelOptions options) =>
        Math.Max(1.0, JoinCardinalityEstimator.UseSimpleContainment(options) ? Math.Max(0.0, stats.RowCount) : stats.BaseRowCount);

    private static double FilteringSideDistinct(EngineStatsState stats, IReadOnlyList<ColRefId> columns, bool exposed, CardinalityModelOptions options)
    {
        var rows = Math.Max(0.0, stats.RowCount);
        if (exposed)
        {
            return MultiColDistinct(stats, columns, rows, options);
        }

        var distinct = MultiColDistinct(stats, columns, stats.BaseRowCount, options);
        return rows < stats.BaseRowCount
            ? GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(stats.BaseRowCount, distinct, rows, options.Estimator)
            : distinct;
    }

    private sealed class UnmodeledErrorSink : IEngineErrorSink
    {
        public static readonly UnmodeledErrorSink Instance = new();

        public void Report(EngineError raised) =>
            throw new UnmodeledEstimateException("The join estimate reached an engine error path.");
    }

    private static bool TryGuessLegacyEquality(
        RelJoin join,
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        out double selectivity)
    {
        selectivity = 1.0;
        if (join.ResidualPredicate is ScaComp { Left: not (ScaConst or ScaParam or ScaSubquery), Right: not (ScaConst or ScaParam or ScaSubquery) } expressions
            && (expressions.Left is not ScaColRef || expressions.Right is not ScaColRef)
            && SpansBothSides(expressions, leftStats, rightStats)
            && LegacyExpressionComparisonGuess(expressions.Operator) is { } guess)
        {
            selectivity = guess;
            return true;
        }

        return false;
    }

    private static double? LegacyExpressionComparisonGuess(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => CardinalityConstants.SelectivityEqual,
        ComparisonOperator.NotEqual => 1.0 - CardinalityConstants.SelectivityEqual,
        ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual
            or ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual => CardinalityConstants.SelectivityGreaterThan,
        _ => null,
    };

    private static bool TryEstimateOneSidedResiduals(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        ScalarOp residual,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        out double leftSel,
        out double rightSel)
    {
        leftSel = 1.0;
        rightSel = 1.0;
        var conjuncts = new List<ScalarOp>();
        FlattenConjuncts(residual, conjuncts);
        var left = new List<ScalarOp>();
        var right = new List<ScalarOp>();
        foreach (var conjunct in conjuncts)
        {
            var used = conjunct.UsedColRefs().ToList();
            if (used.Count == 0)
            {
                return false;
            }

            var onLeft = used.All(leftStats.ColumnStats.ContainsKey);
            var onRight = used.All(rightStats.ColumnStats.ContainsKey);
            if (onLeft == onRight)
            {
                return false;
            }

            (onLeft ? left : right).Add(conjunct);
        }

        var leftResult = OneSidedSelectivity(leftStats, left, colRefs, options);
        var rightResult = OneSidedSelectivity(rightStats, right, colRefs, options);
        leftSel = leftResult ?? 1.0;
        rightSel = rightResult ?? 1.0;
        return leftResult is not null && rightResult is not null;
    }

    private static double? OneSidedSelectivity(
        EngineStatsState stats,
        List<ScalarOp> conjuncts,
        ColRefTable colRefs,
        CardinalityModelOptions options)
    {
        if (conjuncts.Count == 0)
        {
            return 1.0;
        }

        if (conjuncts.Count == 1)
        {
            return SingleTableCeCalculator.EstimateSelectivity(stats, conjuncts[0], colRefs, options);
        }

        if (options.Estimator != CardinalityEstimator.Legacy)
        {
            return null;
        }

        var selectivities = conjuncts.Select(c => SingleTableCeCalculator.EstimateSelectivity(stats, c, colRefs, options)).ToList();
        return LegacyMultiColumnDensity.FilterSelectivity(stats, conjuncts, selectivities);
    }

    private static void FlattenConjuncts(ScalarOp predicate, List<ScalarOp> conjuncts)
    {
        if (predicate is ScaLogical { Operator: LogicalBoolOp.And } and)
        {
            foreach (var child in and.Children)
            {
                FlattenConjuncts(child, conjuncts);
            }

            return;
        }

        conjuncts.Add(predicate);
    }

    private static bool SpansBothSides(ScalarOp operand, EngineStatsState leftStats, EngineStatsState rightStats)
    {
        var used = operand.UsedColRefs().ToList();
        return used.Any(leftStats.ColumnStats.ContainsKey) && used.Any(rightStats.ColumnStats.ContainsKey);
    }

    public static (double EstimatedRows, EngineStatsState OutputStats) EstimateJoin(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        ColRefTable colRefs,
        CardinalityModelOptions options,
        LogicalProperties? leftProps = null,
        LogicalProperties? rightProps = null)
    {
        ArgumentNullException.ThrowIfNull(leftStats);
        ArgumentNullException.ThrowIfNull(rightStats);
        ArgumentNullException.ThrowIfNull(join);
        ArgumentNullException.ThrowIfNull(colRefs);
        ArgumentNullException.ThrowIfNull(options);

        var leftRows = Math.Max(0.0, leftStats.RowCount);
        var rightRows = Math.Max(0.0, rightStats.RowCount);

        double residualSel = 1.0;
        var leftResidualSel = 1.0;
        var rightResidualSel = 1.0;
        var guessed = TryGuessSpanningComparison(join, leftStats, rightStats, colRefs, options, leftProps, rightProps, out var guessSel);
        if (guessed)
        {
            residualSel = guessSel;
            leftResidualSel = guessSel;
            rightResidualSel = guessSel;
        }
        else if (join.ResidualPredicate is not null && !QueryNormalizer.IsAlwaysTrueScalar(join.ResidualPredicate))
        {
            if (join.Kind is JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter
                && TryEstimateOneSidedResiduals(leftStats, rightStats, join.ResidualPredicate, colRefs, options, out leftResidualSel, out rightResidualSel))
            {
                residualSel = leftResidualSel * rightResidualSel;
            }
            else
            {
                var combined = leftStats.CombineForJoin(rightStats, Math.Max(1.0, leftRows * rightRows), JoinKind.Inner);
                if (options.Estimator == CardinalityEstimator.Legacy)
                {
                    combined.GuessRows = join.Kind switch
                    {
                        JoinKind.LeftSemi or JoinKind.LeftAntiSemi => leftRows,
                        JoinKind.RightSemi or JoinKind.RightAntiSemi => rightRows,
                        _ => leftRows * rightRows,
                    };
                }

                residualSel = SingleTableCeCalculator.EstimateSelectivity(combined, join.ResidualPredicate, colRefs, options);
                leftResidualSel = residualSel;
                rightResidualSel = residualSel;
            }
        }

        double estRows;
        var leftNullExtFrac = 0.0;
        var rightNullExtFrac = 0.0;
        if (join.Predicates.Count == 0)
        {
            estRows = join.ResidualPredicate is null && IsEstimatedWithoutCondition(join.Kind, options.Estimator)
                ? EstimateUnconditionedFilteringRows(leftRows, rightRows, join.Kind, options)
                : guessed && join.Kind is JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi
                    ? EstimateGuessedAntiRows(leftRows, rightRows, join.Kind, residualSel, options)
                    : JoinCardinalityEstimator.EstimateCrossOrEmptyPredicateJoin(leftRows, rightRows, join.Kind, options, residualSel);
            if (estRows > 0.0)
            {
                if (join.Kind is JoinKind.LeftOuter or JoinKind.FullOuter && rightRows <= 0.0)
                {
                    rightNullExtFrac = 1.0;
                }

                if (join.Kind is JoinKind.RightOuter or JoinKind.FullOuter && leftRows <= 0.0)
                {
                    leftNullExtFrac = 1.0;
                }
            }
        }
        else
        {
            var leftKeyed = SideIsDistinct(leftStats, leftProps, join.Predicates.Select(p => p.LeftCol));
            var rightKeyed = SideIsDistinct(rightStats, rightProps, join.Predicates.Select(p => p.RightCol));
            estRows = EstimatePredicateJoinRows(leftStats, rightStats, join, residualSel, leftResidualSel, rightResidualSel, options, leftProps, rightProps, leftKeyed, rightKeyed, out var leftAnti, out var rightAnti);
            if (estRows > 0.0)
            {
                leftNullExtFrac = Math.Clamp(rightAnti / estRows, 0.0, 1.0);
                rightNullExtFrac = Math.Clamp(leftAnti / estRows, 0.0, 1.0);
            }
        }

        var outStats = leftStats.CombineForJoin(rightStats, estRows, join.Kind, leftNullExtFrac, rightNullExtFrac, leftProps?.OutputCols ?? default, rightProps?.OutputCols ?? default);
        var innerRows = options.Estimator == CardinalityEstimator.Legacy
            ? LegacyMatchedRows(leftStats, rightStats, join, estRows, (rightNullExtFrac + leftNullExtFrac) * estRows, options, leftProps, rightProps)
            : estRows;
        var carried = options.Estimator == CardinalityEstimator.Legacy
            ? LegacyJoinColumns(leftStats, rightStats, join, (estRows, innerRows, rightNullExtFrac * estRows, leftNullExtFrac * estRows), options, outStats)
            : AlignedJoinColumns(leftStats, rightStats, join, options, outStats, (estRows, leftNullExtFrac * estRows, rightNullExtFrac * estRows));
        var sideKept = new[] { 1.0, 1.0, 1.0 };
        var densities = options.Estimator == CardinalityEstimator.Legacy
            ? LegacyOutputDensities(leftStats, rightStats, join, (estRows, innerRows, rightNullExtFrac * estRows, leftNullExtFrac * estRows), options, leftProps, rightProps, sideKept)
            : null;
        var output = outStats.WithColumns(carried);
        if (densities is not null
            || (options.Estimator == CardinalityEstimator.Legacy
                && join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi or JoinKind.RightSemi or JoinKind.RightAntiSemi))
        {
            output = output.WithColumns(LegacyPassedColumns(leftStats, rightStats, join, (estRows, innerRows, rightNullExtFrac * estRows, leftNullExtFrac * estRows), sideKept, output));
        }

        var result = output.WithJoinShape(JoinShape.Of(leftStats, rightStats, join, estRows, rightNullExtFrac * estRows, leftNullExtFrac * estRows)).WithLegacyDensities(densities);
        return (estRows, result);
    }

    private static double LegacyMatchedRows(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        double rows,
        double unmatchedRows,
        CardinalityModelOptions options,
        LogicalProperties? leftProps,
        LogicalProperties? rightProps)
    {
        if (join.Kind is not (JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter) || join.Predicates.Count == 0)
        {
            return rows;
        }

        try
        {
            var leftKeyed = SideIsDistinct(leftStats, leftProps, join.Predicates.Select(static p => p.LeftCol));
            var rightKeyed = SideIsDistinct(rightStats, rightProps, join.Predicates.Select(static p => p.RightCol));
            return EstimatePredicateJoinRows(leftStats, rightStats, join with { Kind = JoinKind.Inner }, 1.0, 1.0, 1.0, options, leftProps, rightProps, leftKeyed, rightKeyed, out _, out _);
        }
        catch (UnmodeledEstimateException)
        {
            return Math.Max(0.0, rows - unmatchedRows);
        }
    }

    private static DensityGroup? LegacyOutputDensities(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        (double Rows, double Inner, double LeftUnmatched, double RightUnmatched) card,
        CardinalityModelOptions options,
        LogicalProperties? leftProps,
        LogicalProperties? rightProps,
        double[] sideKept)
    {
        if (join.Predicates.Count == 0
            || join.Predicates.Any(static p => p.Operator != ComparisonOperator.Equal)
            || (join.ResidualPredicate is not null && !QueryNormalizer.IsAlwaysTrueScalar(join.ResidualPredicate)))
        {
            return null;
        }

        if (join.Kind == JoinKind.RightSemi)
        {
            return null;
        }

        if (join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi)
        {
            var exposedLeft = join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
            var exposed = exposedLeft ? leftStats : rightStats;
            var filtered = join.Predicates.Select(p => exposedLeft ? p.LeftCol : p.RightCol).ToList();
            if (join.Kind is JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi)
            {
                filtered.AddRange(join.Predicates.Select(p => exposedLeft ? p.RightCol : p.LeftCol));
            }

            if (exposed.RowCount <= 0.0)
            {
                return null;
            }

            var kept = Math.Min(1.0, card.Rows / exposed.RowCount);
            var histograms = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (join.Predicates.Count == 1)
            {
                foreach (var column in filtered)
                {
                    histograms[LegacyJoinDensity.Key(column)] = kept;
                }
            }

            return LegacyJoinDensity.Filtered(exposed, filtered, exposed, histograms, kept);
        }

        var selectivities = new List<double>(join.Predicates.Count);
        try
        {
            foreach (var predicate in join.Predicates)
            {
                selectivities.Add(EstimateSingleJoinPredicateSelectivity(leftStats, rightStats, predicate, JoinKind.Inner, options));
            }
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }

        var keyed = (
            SideIsDistinct(leftStats, leftProps, join.Predicates.Select(static p => p.LeftCol)),
            SideIsDistinct(rightStats, rightProps, join.Predicates.Select(static p => p.RightCol)));
        return LegacyJoinDensity.Output(leftStats, rightStats, join, selectivities, keyed, card.Inner, (card.RightUnmatched, card.LeftUnmatched), sideKept);
    }

    private static List<ColRefStatInfo> LegacyPassedColumns(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        (double Rows, double Inner, double LeftUnmatched, double RightUnmatched) card,
        double[] sideKept,
        EngineStatsState output)
    {
        var rows = card.Rows;
        var passed = new List<ColRefStatInfo>();
        if (rows <= 0.0)
        {
            return passed;
        }

        var joined = join.Predicates.SelectMany(static p => new[] { p.LeftCol, p.RightCol }).ToHashSet();
        var leftJoinColumns = join.Predicates.Select(static p => p.LeftCol).ToList();
        var rightJoinColumns = join.Predicates.Select(static p => p.RightCol).ToList();
        var residual = sideKept[2];
        switch (join.Kind)
        {
            case JoinKind.Inner:
                Pass(leftStats, sideKept[0]);
                Pass(rightStats, sideKept[1]);
                break;
            case JoinKind.LeftSemi or JoinKind.LeftAntiSemi when leftStats.RowCount > 0.0:
                Pass(leftStats, Math.Min(1.0, rows / leftStats.RowCount));
                break;
            case JoinKind.RightSemi:
                Pass(rightStats, 1.0);
                break;
            case JoinKind.RightAntiSemi when rightStats.RowCount > 0.0:
                Pass(rightStats, Math.Min(1.0, rows / rightStats.RowCount));
                break;
            case JoinKind.LeftOuter:
                Pass(leftStats, sideKept[0]);
                Pass(rightStats, sideKept[1], card.LeftUnmatched, card.Inner);
                break;
            case JoinKind.RightOuter:
                Pass(leftStats, sideKept[0], card.RightUnmatched, card.Inner);
                Pass(rightStats, sideKept[1]);
                break;
            case JoinKind.FullOuter:
                Pass(leftStats, sideKept[0], card.RightUnmatched, card.Inner + card.LeftUnmatched);
                Pass(rightStats, sideKept[1], card.LeftUnmatched, card.Inner);
                break;
        }

        return passed;

        void Pass(EngineStatsState side, double kept, double nullRows = 0.0, double matched = 0.0)
        {
            foreach (var (column, info) in side.ColumnStats)
            {
                if (joined.Contains(column) || side.RowCount <= 0.0 || !output.ColumnStats.TryGetValue(column, out var target))
                {
                    continue;
                }

                var histogram = info.LegacyJoined?.Histogram ?? info.LegacyPassed?.Histogram;
                if (histogram is null && LegacySide(side, info) is { } loaded)
                {
                    histogram = ReducedByOtherColumns(side, info, loaded).Histogram;
                }

                if (histogram is not { TotalRows: > 0.0 })
                {
                    continue;
                }

                var filtered = WithRows(histogram, side.RowCount);
                var applied = 1.0;
                if (kept <= LegacyDensityEffectLimit)
                {
                    var sideColumns = ReferenceEquals(side, leftStats) ? leftJoinColumns : rightJoinColumns;
                    var (predicate, distinct) = LegacyMultiColumnDensity.Correlated(side, column, sideColumns, kept);
                    if (distinct < 1.0)
                    {
                        filtered = LegacyDistinctOutput.Histogram(filtered, side.RowCount, distinct);
                    }

                    if (predicate < 1.0)
                    {
                        filtered = filtered.ReducedBy(predicate, side.RowCount);
                    }

                    applied = kept;
                }

                if (filtered.TotalRows > 0.0 && applied > 0.0)
                {
                    var reached = nullRows > 0.0 ? matched : rows;
                    var repeated = join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi or JoinKind.RightSemi or JoinKind.RightAntiSemi
                        ? 1.0
                        : reached / (residual * side.RowCount * applied);
                    var joinedRows = WithRows(filtered, reached / residual, repeated);
                    if (residual < 1.0)
                    {
                        joinedRows = WithRows(joinedRows.ReducedBy(residual, reached / residual), reached);
                    }

                    var scaled = nullRows > 0.0
                        ? WithRows(LegacyHistogramWalk.MergeByRows(joinedRows, matched, LegacyHistogramWalk.NullsOnly(), nullRows), rows)
                        : joinedRows;
                    passed.Add(target with { LegacyJoined = null, LegacyPassed = new LegacyJoinedHistogram(scaled, rows) });
                }
            }
        }
    }

    private static LegacyHistogramWalk WithRows(LegacyHistogramWalk histogram, double rows, double repeated = 1.0)
    {
        var factor = rows / histogram.TotalRows;
        var steps = histogram.AggregateSteps()
            .Select(step => step with
            {
                RangeRows = step.RangeRows * factor,
                EqualRows = step.EqualRows * factor,
                AverageRangeRows = step.AverageRangeRows * repeated,
            })
            .ToList();
        return histogram.Rerowed(steps, histogram.NullRows * factor);
    }

    private static List<ColRefStatInfo> LegacyJoinColumns(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        (double Total, double Inner, double LeftUnmatched, double RightUnmatched) rows,
        CardinalityModelOptions options,
        EngineStatsState outStats)
    {
        var carried = new List<ColRefStatInfo>();
        if (join.Predicates.Count == 0
            || join.ResidualPredicate is not null
            || rows.Total <= 0.0
            || join.Predicates.Any(static p => p.Operator != ComparisonOperator.Equal))
        {
            return carried;
        }

        var pred = join.Predicates[0];
        try
        {
            if (join.Predicates.Count > 1)
            {
                CarryEach();
                return carried;
            }

            switch (join.Kind)
            {
                case JoinKind.Inner:
                    var inner = LegacyInnerHistogram(leftStats, rightStats, pred, join.Kind, options);
                    Carry(pred.LeftCol, inner);
                    Carry(pred.RightCol, inner);
                    break;
                case JoinKind.LeftSemi:
                    var leftSemi = LegacySemiHistogram(leftStats, rightStats, pred, true, options);
                    Carry(pred.LeftCol, leftSemi);
                    Carry(pred.RightCol, leftSemi);
                    break;
                case JoinKind.RightSemi:
                    var rightSemi = LegacySemiHistogram(rightStats, leftStats, pred, false, options);
                    Carry(pred.LeftCol, rightSemi);
                    Carry(pred.RightCol, rightSemi);
                    break;
                case JoinKind.LeftAntiSemi:
                    Carry(pred.LeftCol, LegacyAntiHistogram(leftStats, rightStats, pred, true, options));
                    break;
                case JoinKind.RightAntiSemi:
                    Carry(pred.RightCol, LegacyAntiHistogram(rightStats, leftStats, pred, false, options));
                    break;
                case JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter:
                    CarryOuter();
                    break;
            }
        }
        catch (UnmodeledEstimateException)
        {
            carried.Clear();
        }

        return carried;

        void CarryEach()
        {
            if (join.Kind is not (JoinKind.Inner or JoinKind.LeftSemi or JoinKind.RightSemi))
            {
                return;
            }

            var histograms = new Dictionary<ColRefId, LegacyHistogramWalk>();
            foreach (var each in join.Predicates)
            {
                var histogram = join.Kind switch
                {
                    JoinKind.LeftSemi => LegacySemiHistogram(leftStats, rightStats, each, true, options),
                    JoinKind.RightSemi => LegacySemiHistogram(rightStats, leftStats, each, false, options),
                    _ => LegacyInnerHistogram(leftStats, rightStats, each, join.Kind, options),
                };
                if (histogram is null)
                {
                    continue;
                }

                foreach (var column in new[] { each.LeftCol, each.RightCol })
                {
                    histograms[column] = histograms.TryGetValue(column, out var earlier) ? earlier.And(histogram) : histogram;
                }
            }

            foreach (var (column, histogram) in histograms)
            {
                Carry(column, histogram);
            }
        }

        void CarryOuter()
        {
            var matched = LegacyInnerHistogram(leftStats, rightStats, pred, join.Kind, options);
            var leftAnti = join.Kind == JoinKind.RightOuter ? null : LegacyAntiHistogram(leftStats, rightStats, pred, true, options);
            var rightAnti = join.Kind == JoinKind.LeftOuter ? null : LegacyAntiHistogram(rightStats, leftStats, pred, false, options);
            if (matched is null
                || (join.Kind != JoinKind.RightOuter && leftAnti is null)
                || (join.Kind != JoinKind.LeftOuter && rightAnti is null))
            {
                return;
            }

            var matchedRows = rows.Inner;
            var left = matched;
            var right = matched;
            var mergedRows = matchedRows;
            if (leftAnti is not null)
            {
                left = LegacyHistogramWalk.MergeByRows(left, mergedRows, leftAnti, rows.LeftUnmatched);
                right = LegacyHistogramWalk.MergeByRows(right, mergedRows, LegacyHistogramWalk.NullsOnly(), rows.LeftUnmatched);
                mergedRows += rows.LeftUnmatched;
            }

            if (rightAnti is not null)
            {
                left = LegacyHistogramWalk.MergeByRows(left, mergedRows, LegacyHistogramWalk.NullsOnly(), rows.RightUnmatched);
                right = LegacyHistogramWalk.MergeByRows(right, mergedRows, rightAnti, rows.RightUnmatched);
            }

            Carry(pred.LeftCol, left);
            Carry(pred.RightCol, right);
        }

        void Carry(ColRefId column, LegacyHistogramWalk? histogram)
        {
            if (histogram is { TotalRows: > 0.0 } && outStats.ColumnStats.TryGetValue(column, out var info))
            {
                carried.Add(info with { LegacyJoined = new LegacyJoinedHistogram(histogram, histogram.TotalRows) });
            }
        }
    }

    private static LegacyHistogramWalk? LegacyInnerHistogram(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        JoinColPredicate pred,
        JoinKind kind,
        CardinalityModelOptions options) =>
        LegacyKeyDensitySelectivity(leftStats, rightStats, pred, kind, options) is null
        && LegacyWalkInputs(leftStats, rightStats, pred, kind, options) is { } inputs
            ? LegacyInnerOutput(leftStats, rightStats, inputs.Left, inputs.Right, pred.IsNullSafeEqual)
            : null;

    private static LegacyHistogramWalk? LegacySemiHistogram(
        EngineStatsState exposedStats,
        EngineStatsState otherStats,
        JoinColPredicate pred,
        bool isLeftExposed,
        CardinalityModelOptions options) =>
        LegacySemiInputs(exposedStats, otherStats, pred, isLeftExposed, options) is { } inputs
            ? LegacySemiOutput(exposedStats, otherStats, inputs.Exposed, inputs.Other, pred.IsNullSafeEqual)
            : null;

    private static LegacyHistogramWalk? LegacyAntiHistogram(
        EngineStatsState exposedStats,
        EngineStatsState otherStats,
        JoinColPredicate pred,
        bool isLeftExposed,
        CardinalityModelOptions options)
    {
        if (LegacySemiInputs(exposedStats, otherStats, pred, isLeftExposed, options) is not { } inputs
            || inputs.Exposed.ColumnRows <= 0.0
            || LegacySemiOutput(exposedStats, otherStats, inputs.Exposed, inputs.Other, pred.IsNullSafeEqual) is not { } semi)
        {
            return null;
        }

        return LegacyHistogramWalk.Complement(
            inputs.Exposed.Histogram,
            semi,
            inputs.Exposed.ColumnRows,
            options.EffectiveCompatibilityLevel >= 130 || options.QueryOptimizerHotfixesEnabled);
    }

    private static LegacyHistogramWalk? LegacyInnerOutput(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        (LegacyHistogramWalk Histogram, double ColumnRows) left,
        (LegacyHistogramWalk Histogram, double ColumnRows) right,
        bool matchesNulls)
    {
        try
        {
            return LegacyHistogramWalk.JoinOutput(
                left.Histogram,
                left.ColumnRows / leftStats.RowCount,
                right.Histogram,
                right.ColumnRows / rightStats.RowCount,
                matchesNulls);
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    private static LegacyHistogramWalk? LegacySemiOutput(
        EngineStatsState exposedStats,
        EngineStatsState otherStats,
        (LegacyHistogramWalk Histogram, double ColumnRows) exposed,
        (LegacyHistogramWalk Histogram, double ColumnRows) other,
        bool matchesNulls)
    {
        try
        {
            return LegacyHistogramWalk.SemiOutput(
                exposed.Histogram,
                exposed.ColumnRows / exposedStats.RowCount,
                other.Histogram,
                other.ColumnRows / otherStats.RowCount,
                matchesNulls);
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    private static List<ColRefStatInfo> AlignedJoinColumns(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        CardinalityModelOptions options,
        EngineStatsState outStats,
        (double Total, double LeftNull, double RightNull) rows)
    {
        var aligned = new List<ColRefStatInfo>();
        if (options.Estimator != CardinalityEstimator.New)
        {
            return aligned;
        }

        Extend(leftStats, rows.LeftNull);
        Extend(rightStats, rows.RightNull);
        if (join.Kind is JoinKind.Inner or JoinKind.LeftSemi or JoinKind.RightSemi)
        {
            CarrySide(leftStats);
            CarrySide(rightStats);
        }

        if (join.Kind is not (JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter or JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi)
            || join.Predicates.Count != 1
            || join.ResidualPredicate is not null
            || join.Predicates[0] is not { Operator: ComparisonOperator.Equal, IsNullSafeEqual: false } pred
            || EngineHistogramJoinWalk.CmpCode(pred.Operator) is not { } cmp
            || !leftStats.ColumnStats.TryGetValue(pred.LeftCol, out var lInfo)
            || !rightStats.ColumnStats.TryGetValue(pred.RightCol, out var rInfo)
            || ColumnType(lInfo)?.Category != ColumnType(rInfo)?.Category
            || !string.Equals(ColumnType(lInfo)?.Collation?.Name, ColumnType(rInfo)?.Collation?.Name, StringComparison.OrdinalIgnoreCase))
        {
            return aligned;
        }

        var assumeDependent = options.AssumeJoinPredicateDependsOnFilters;
        var preserveLeft = join.Kind is JoinKind.LeftOuter or JoinKind.FullOuter;
        var preserveRight = join.Kind is JoinKind.RightOuter or JoinKind.FullOuter;
        var leftHist = JoinInputHistogram(lInfo, leftStats, pred.LeftCol, assumeDependent || preserveRight || join.Kind == JoinKind.RightAntiSemi, options.IntervalTranslationLevel);
        var rightHist = JoinInputHistogram(rInfo, rightStats, pred.RightCol, assumeDependent || preserveLeft || join.Kind == JoinKind.LeftAntiSemi, options.IntervalTranslationLevel);
        if (leftHist is null || rightHist is null)
        {
            return aligned;
        }

        var walkKind = join.Kind is JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi ? HistogramJoinKind.Anti : HistogramJoinKind.Inner;
        if (join.Kind != JoinKind.RightAntiSemi)
        {
            Carry(pred.LeftCol, EngineHistogramJoinWalk.JoinOutput(leftHist, rightHist, cmp, assumeDependent, options.HistogramWalker, walkKind, preserveLeft, preserveRight));
        }

        if (join.Kind != JoinKind.LeftAntiSemi)
        {
            Carry(pred.RightCol, EngineHistogramJoinWalk.JoinOutput(rightHist, leftHist, EngineHistogramJoinWalk.Commute(cmp), assumeDependent, options.HistogramWalker, walkKind, preserveRight, preserveLeft));
        }

        return aligned;

        void Extend(EngineStatsState side, double nullRows)
        {
            if (nullRows <= 0.0)
            {
                return;
            }

            foreach (var (column, info) in side.ColumnStats)
            {
                if (!join.Predicates.Any(p => p.LeftCol == column || p.RightCol == column))
                {
                    Carry(column, SideColumnHistogram(info, side, column, options)?.ExtendedForOuterJoin(rows.Total - nullRows, nullRows));
                }
            }
        }

        void CarrySide(EngineStatsState side)
        {
            EngineDistinctContext? context = null;
            foreach (var (column, info) in side.ColumnStats)
            {
                if (!JoinShape.EdgesOf(join).Any(p => p.LeftCol == column || p.RightCol == column)
                    && SideColumnHistogram(info, side, column, options) is { } histogram
                    && outStats.ColumnStats.TryGetValue(column, out var carriedInfo))
                {
                    context ??= SideContext(leftStats, rightStats, join, ReferenceEquals(side, leftStats), rows.Total, options);
                    aligned.Add(carriedInfo with
                    {
                        AlignedHistogram = histogram,
                        AlignedDomain = side.Constraints.GetDomain(column),
                        AlignedContextShare = EngineHistogramJoinWalk.Clamp((info.AlignedHistogram is null ? 1.0 : info.AlignedContextShare) * context.Selectivity(column)),
                    });
                }
            }
        }

        void Carry(ColRefId column, WalkHistogram? histogram)
        {
            if (histogram is not null && outStats.ColumnStats.TryGetValue(column, out var info))
            {
                aligned.Add(info with { AlignedHistogram = histogram, AlignedContextShare = 1.0 });
            }
        }
    }

    private static EngineDistinctContext SideContext(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        bool isLeft,
        double joinRows,
        CardinalityModelOptions options)
    {
        var context = new EngineDistinctContext();
        if (join.Predicates.Count == 0)
        {
            var side = isLeft ? leftStats : rightStats;
            context.AddJoinRowShare(JoinShape.LeavesOf(side), joinRows, side.RowCount, options.EffectiveCompatibilityLevel);
            return context;
        }

        return CollectSideShares(leftStats, rightStats, join.Predicates, isLeft, joinRows, context, options)
            ? context
            : new EngineDistinctContext();
    }

    private static WalkHistogram? SideColumnHistogram(ColRefStatInfo info, EngineStatsState side, ColRefId column, CardinalityModelOptions options)
    {
        try
        {
            using var order = HistogramEvaluator.UseStringOrder(ColumnType(info));
            return JoinInputHistogram(info, side, column, false, options.IntervalTranslationLevel);
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    internal static WalkHistogram? JoinInputHistogram(ColRefStatInfo? info, EngineStatsState stats, ColRefId column, bool munge, int compatibilityLevel) =>
        info?.AlignedHistogram is { } aligned
        && (HasNoValueConstraint(stats.Constraints.GetDomain(column)) || HasSameValues(info.AlignedDomain, stats.Constraints.GetDomain(column)))
            ? munge ? aligned.Munged(EngineHistogramJoinWalk.Clamp(stats.ContextSelectivity(column) * info.AlignedContextShare)) : aligned
            : BuildRangeJoinHistogram(info, stats, munge, compatibilityLevel);

    private static bool HasSameValues(ConstraintDomain? left, ConstraintDomain right) =>
        left is not null && left.AllowsNull == right.AllowsNull && left.Intervals.SequenceEqual(right.Intervals);

    private static bool IsEstimatedWithoutCondition(JoinKind kind, CardinalityEstimator estimator) =>
        kind is JoinKind.LeftSemi or JoinKind.RightSemi
        || (estimator == CardinalityEstimator.New && kind is JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi);

    private static double EstimateUnconditionedFilteringRows(double leftRows, double rightRows, JoinKind kind, CardinalityModelOptions options)
    {
        var exposedRows = kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi ? leftRows : rightRows;
        var otherRows = kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi ? rightRows : leftRows;
        var selectivity = kind is JoinKind.LeftSemi or JoinKind.RightSemi ? Math.Min(1.0, otherRows) : Math.Max(1.0, 1.0 - otherRows);
        return CardinalityConstants.ApplyRowFloor(exposedRows * selectivity, options.DisableOneRowFloor);
    }

    private static double EstimateGuessedAntiRows(double leftRows, double rightRows, JoinKind kind, double selectivity, CardinalityModelOptions options)
    {
        var exposedRows = kind == JoinKind.LeftAntiSemi ? leftRows : rightRows;
        var otherRows = kind == JoinKind.LeftAntiSemi ? rightRows : leftRows;
        return CardinalityConstants.ApplyRowFloor(otherRows > 0.0 ? exposedRows * selectivity : exposedRows, options.DisableOneRowFloor);
    }

    private static double EstimatePredicateJoinRows(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        double residualSel,
        double leftResidualSel,
        double rightResidualSel,
        CardinalityModelOptions options,
        LogicalProperties? leftProps,
        LogicalProperties? rightProps,
        bool leftKeyed,
        bool rightKeyed,
        out double leftAnti,
        out double rightAnti)
    {
        if (join.Kind == JoinKind.RightOuter
            && LegacyColumnComparison.SemiSelectivity(leftStats, rightStats, join.Predicates, false, options) is not null)
        {
            var exchanged = join with
            {
                Left = join.Right,
                Right = join.Left,
                Kind = JoinKind.LeftOuter,
                Predicates = EquatableList.From(join.Predicates.Select(static p =>
                    new JoinColPredicate(p.RightCol, p.LeftCol, ScalarOp.FlipComparison(p.Operator), p.IsNullSafeEqual))),
            };
            return EstimatePredicateJoinRows(rightStats, leftStats, exchanged, residualSel, rightResidualSel, leftResidualSel, options, rightProps, leftProps, rightKeyed, leftKeyed, out rightAnti, out leftAnti);
        }

        leftAnti = 0.0;
        rightAnti = 0.0;
        var leftRows = Math.Max(0.0, leftStats.RowCount);
        var rightRows = Math.Max(0.0, rightStats.RowCount);

        var predSelectivities = new List<double>(join.Predicates.Count);
        foreach (var p in join.Predicates)
        {
            predSelectivities.Add(EstimateSingleJoinPredicateSelectivity(leftStats, rightStats, p, join.Kind, options));
        }

        var compared = LegacyColumnComparison.ReplaceInnerSelectivities(leftStats, rightStats, join.Predicates, predSelectivities, options);
        var matchPredicates = compared
            ? join.Predicates.Where(static p => p.Operator == ComparisonOperator.Equal).ToList()
            : join.Predicates.ToList();
        if (compared)
        {
            leftKeyed = matchPredicates.Count > 0 && SideIsDistinct(leftStats, leftProps, matchPredicates.Select(p => p.LeftCol));
            rightKeyed = matchPredicates.Count > 0 && SideIsDistinct(rightStats, rightProps, matchPredicates.Select(p => p.RightCol));
        }

        var filteredMultiColumn = join.Predicates.Count > 1
            && !leftKeyed
            && !rightKeyed
            && join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal
                && leftStats.ColumnStats.TryGetValue(p.LeftCol, out var constrainedLeft)
                && rightStats.ColumnStats.TryGetValue(p.RightCol, out var constrainedRight)
                && constrainedLeft.LeadingStats is { HistogramSteps.Count: > 0 }
                && constrainedRight.LeadingStats is { HistogramSteps.Count: > 0 }
                && (!HasNoValueConstraint(leftStats.Constraints.GetDomain(p.LeftCol)) || !HasNoValueConstraint(rightStats.Constraints.GetDomain(p.RightCol))));
        if (filteredMultiColumn
            && !ModelsFilteredMultiColumnJoin(join, options)
            && !(options.Estimator == CardinalityEstimator.Legacy
                && join.Kind == JoinKind.Inner
                && LegacyMultiColumnDensity.JoinSelectivity(leftStats, rightStats, join.Predicates, predSelectivities, join.Kind) is not null))
        {
            throw new UnmodeledEstimateException("A multi-column join with a filter on one of its join columns is not modelled.");
        }

        if (join.Kind is JoinKind.LeftOuter or JoinKind.RightOuter
            && join.ResidualPredicate is { } outerResidual
            && ScalarOp.FlattenConjuncts(outerResidual).Any(c => c is ScaComp { Operator: ComparisonOperator.Equal } eq
                && ((eq.Left is ScaColRef lc && eq.Right is ScaConst && join.Predicates.Any(p => p.LeftCol == lc.ColRef || p.RightCol == lc.ColRef))
                    || (eq.Right is ScaColRef rc && eq.Left is ScaConst && join.Predicates.Any(p => p.LeftCol == rc.ColRef || p.RightCol == rc.ColRef)))))
        {
            throw new UnmodeledEstimateException("An outer join whose ON clause pins a join column to a constant is not modelled.");
        }

        var planned = options.Estimator == CardinalityEstimator.New
            && join.Predicates.Count > 1
            && join.Predicates[0].Operator == ComparisonOperator.Equal
            && (join.ResidualPredicate is null || join.Predicates.All(p => p.Operator == ComparisonOperator.Equal));

        if (join.Kind is JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi)
        {
            var exposedLeft = join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
            var exposedStats = exposedLeft ? leftStats : rightStats;
            if (join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal
                && IsSinglePoint(exposedStats.Constraints.GetDomain(exposedLeft ? p.LeftCol : p.RightCol))))
            {
                if (join.Predicates.Count != 1)
                {
                    throw new UnmodeledEstimateException("A semi or anti join whose exposed input is pinned to one value on a join column is not modelled for several join columns.");
                }

                return CardinalityConstants.ApplyRowFloor(exposedStats.RowCount, options.DisableOneRowFloor);
            }

            var leadingNonEquality = options.Estimator == CardinalityEstimator.New
                && join.Predicates.Count > 1
                && join.Predicates[0].Operator != ComparisonOperator.Equal
                && join.Predicates.Select(p => p.LeftCol).Distinct().Count() > 1
                && join.Predicates.Select(p => p.RightCol).Distinct().Count() > 1;

            if ((planned || leadingNonEquality) && join.ResidualPredicate is null && (exposedLeft ? rightRows : leftRows) > 0.0)
            {
                var probability = PlannedJoinSelectivity(leftStats, rightStats, PlannedJoinPredicate.From(join), JoinUtility.TypeOf(join.Kind), options, leftProps, rightProps);
                return CardinalityConstants.ApplyRowFloor((exposedLeft ? leftRows : rightRows) * probability, options.DisableOneRowFloor);
            }
        }

        var boundedByResidual = options.Estimator == CardinalityEstimator.New && JoinShape.HasSpanningResidual(leftStats, rightStats, join);
        var multiColumnEquality = filteredMultiColumn && join.Kind == JoinKind.Inner && options.Estimator == CardinalityEstimator.New;
        double innerSel;
        if (boundedByResidual)
        {
            innerSel = PlannedJoinSelectivity(leftStats, rightStats, PlannedJoinPredicate.WithResidual(join), JoinUtility.Inner, options, leftProps, rightProps);
        }
        else if (multiColumnEquality)
        {
            innerSel = MultiColumnJoinCalculators.EqualsSelectivity(
                JoinSideDistinct(leftStats, join.Predicates.Select(p => p.LeftCol), options),
                JoinSideDistinct(rightStats, join.Predicates.Select(p => p.RightCol), options),
                predSelectivities);
        }
        else if (predSelectivities.Count == 1)
        {
            innerSel = predSelectivities[0];
        }
        else if (planned && !JoinUtility.FilteringJoin(JoinUtility.TypeOf(join.Kind)))
        {
            innerSel = PlannedJoinSelectivity(leftStats, rightStats, PlannedJoinPredicate.From(join), JoinUtility.Inner, options, leftProps, rightProps);
        }
        else if (options.Estimator == CardinalityEstimator.New)
        {
            innerSel = FilterCardinalityEstimator.CombineAnd(predSelectivities, options);
        }
        else if (compared)
        {
            innerSel = LegacyGroupedSelectivity(leftStats, rightStats, join.Predicates, predSelectivities)
                ?? predSelectivities.Aggregate(1.0, (acc, s) => acc * s);
        }
        else if (LegacyGroupedSelectivity(leftStats, rightStats, join.Predicates, predSelectivities) is { } grouped)
        {
            innerSel = grouped;
        }
        else
        {
            var leftCols = join.Predicates.Select(p => p.LeftCol).ToList();
            var rightCols = join.Predicates.Select(p => p.RightCol).ToList();
            if (leftStats.TryFindMultiColDensity(leftCols, out var lDens)
                && rightStats.TryFindMultiColDensity(rightCols, out var rDens))
            {
                innerSel = Math.Min(lDens, rDens);
            }
            else
            {
                innerSel = predSelectivities.Aggregate(1.0, (acc, s) => acc * s);
            }
        }

        innerSel = CardinalityConstants.ClampSelectivity(innerSel * (boundedByResidual ? 1.0 : residualSel));
        var innerRows = leftRows * rightRows * innerSel;
        if (join.Kind is JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi)
        {
            var filteringRows = EstimateFilteringJoinRows(leftStats, rightStats, join.Predicates, join.Kind, join.Kind, residualSel, options);
            return CardinalityConstants.ApplyRowFloor(filteringRows, options.DisableOneRowFloor);
        }

        if (join.Kind is JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter
            && AddsNoUnmatchedRows(join, leftStats, rightStats, options))
        {
            leftAnti = join.Kind == JoinKind.RightOuter ? 0.0 : UnmatchedRows(leftRows, innerRows, leftResidualSel, options);
            rightAnti = join.Kind == JoinKind.LeftOuter ? 0.0 : UnmatchedRows(rightRows, innerRows, rightResidualSel, options);
            return CardinalityConstants.ApplyRowFloor(innerRows + leftAnti + rightAnti, options.DisableOneRowFloor);
        }

        if (join.Kind is JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter)
        {
            if (options.Estimator == CardinalityEstimator.Legacy && join.Kind == JoinKind.FullOuter)
            {
                leftResidualSel = residualSel;
                rightResidualSel = residualSel;
            }

            leftAnti = join.Kind is JoinKind.LeftOuter or JoinKind.FullOuter
                ? EstimateOuterUnmatchedRows(leftStats, rightStats, join.Predicates, isLeftExposed: true, leftResidualSel, innerRows, options)
                : 0.0;
            rightAnti = join.Kind is JoinKind.RightOuter or JoinKind.FullOuter
                ? EstimateOuterUnmatchedRows(leftStats, rightStats, join.Predicates, isLeftExposed: false, rightResidualSel, innerRows, options)
                : 0.0;
            if (LegacyContextUnmatchedRows(leftStats, rightStats, join, options) is { } contextual)
            {
                (leftAnti, rightAnti) = contextual;
            }

            var preservedRows = 0.0;
            if (options.Estimator == CardinalityEstimator.Legacy)
            {
                leftAnti = CapUnmatchedRows(leftAnti, leftRows, innerRows, rightKeyed || HasUniqueDensity(rightStats, matchPredicates.Select(p => p.RightCol)));
                rightAnti = CapUnmatchedRows(rightAnti, rightRows, innerRows, leftKeyed || HasUniqueDensity(leftStats, matchPredicates.Select(p => p.LeftCol)));
                preservedRows = join.Kind switch
                {
                    JoinKind.LeftOuter => leftRows,
                    JoinKind.RightOuter => rightRows,
                    _ => Math.Max(leftRows, rightRows),
                };
            }
            else if (options.EffectiveCompatibilityLevel >= 170 || options.QueryOptimizerHotfixesEnabled)
            {
                leftAnti = CapUnmatchedRows(leftAnti, leftRows, innerRows, rightKeyed);
                rightAnti = CapUnmatchedRows(rightAnti, rightRows, innerRows, leftKeyed);
            }

            var outerRows = Math.Max(preservedRows, innerRows + leftAnti + rightAnti);
            return CardinalityConstants.ApplyRowFloor(outerRows, options.DisableOneRowFloor);
        }

        return CardinalityConstants.ApplyRowFloor(innerRows, options.DisableOneRowFloor);
    }

    private static double? LegacyGroupedSelectivity(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        EquatableList<JoinColPredicate> predicates,
        List<double> selectivities)
    {
        var equal = Enumerable.Range(0, predicates.Count).Where(i => predicates[i].Operator == ComparisonOperator.Equal).ToList();
        if (LegacyMultiColumnDensity.JoinSelectivity(
                leftStats,
                rightStats,
                equal.Select(i => predicates[i]).ToList(),
                equal.Select(i => selectivities[i]).ToList(),
                JoinKind.Inner) is not { } grouped)
        {
            return null;
        }

        for (var i = 0; i < predicates.Count; i++)
        {
            if (predicates[i].Operator != ComparisonOperator.Equal)
            {
                grouped *= selectivities[i];
            }
        }

        return Math.Min(grouped, selectivities.Min());
    }

    internal static double RowsBeyondTheJoin(double sideRows, double joinRows, CardinalityModelOptions options)
    {
        if (joinRows > 0.0)
        {
            return sideRows > joinRows ? sideRows - joinRows : 0.0;
        }

        return joinRows == 0.0 && options.EffectiveCompatibilityLevel >= 160 ? sideRows : 0.0;
    }

    internal static double UnmatchedRows(double sideRows, double joinRows, double oneSidedSelectivity, CardinalityModelOptions options)
    {
        if (sideRows <= 0.0)
        {
            return 0.0;
        }

        var failsOwnCondition = 1.0 - oneSidedSelectivity;
        var beyondTheJoin = RowsBeyondTheJoin(sideRows, joinRows, options) / sideRows;
        return sideRows * (failsOwnCondition + beyondTheJoin - (failsOwnCondition * beyondTheJoin));
    }

    private static bool AddsNoUnmatchedRows(RelJoin join, EngineStatsState leftStats, EngineStatsState rightStats, CardinalityModelOptions options) =>
        options.Estimator == CardinalityEstimator.New
        && (join.ResidualPredicate is null
            || ScalarOp.FlattenConjuncts(join.ResidualPredicate).All(c => c.UsedColRefs().ToList() is { Count: > 0 } used
                && used.All(leftStats.ColumnStats.ContainsKey) != used.All(rightStats.ColumnStats.ContainsKey)))
        && join.Predicates.Any(static p => p.Operator == ComparisonOperator.Equal)
        && join.Predicates.Any(static p => p.Operator != ComparisonOperator.Equal);

    private static bool ModelsFilteredMultiColumnJoin(RelJoin join, CardinalityModelOptions options) =>
        options.Estimator == CardinalityEstimator.New
        && MultiColumnJoinCalculators.SelectsMultiColumnEquality(join.Predicates)
        && (join.Kind == JoinKind.Inner
            || (join.Kind is JoinKind.LeftSemi or JoinKind.RightSemi && join.ResidualPredicate is null));

    private static double JoinSideDistinct(EngineStatsState stats, IEnumerable<ColRefId> columns, CardinalityModelOptions options)
    {
        var joinColumns = columns.Distinct().ToList();
        if (joinColumns.Count > 1
            && JoinCollectionDistinct.TryEstimate(stats, joinColumns, options.AssumeJoinPredicateDependsOnFilters, options) is { } joined)
        {
            return joined;
        }

        if (UsesCollectionDistinct(stats, joinColumns, options))
        {
            var requested = ColRefSet.From(joinColumns.Where(c => !stats.Constraints.IsConstant(c)));
            if (!requested.IsEmpty)
            {
                return LeafColumnsDistinct(stats, requested, options.AssumeJoinPredicateDependsOnFilters, options);
            }
        }

        return GroupByAndSetOpCeCalculator.EstimateGroupBy(stats, joinColumns, false, options).EstimatedRows;
    }

    private static bool SideIsDistinct(EngineStatsState stats, LogicalProperties? props, IEnumerable<ColRefId> joinCols) =>
        stats.RowCount == 1.0 || (props?.HasUniqueKey(ColRefSet.From(joinCols)) ?? false);

    private static bool HasUniqueDensity(EngineStatsState stats, IEnumerable<ColRefId> columns) =>
        columns.Any(column => stats.ColumnStats.TryGetValue(column, out var info)
            && (info.IsUnique || info.LeadingStats is not null)
            && info.DistinctCount > 0.0
            && stats.BaseRowCount / info.DistinctCount < CardinalityAssumedUniqueDensity);

    private static double CapUnmatchedRows(double unmatchedRows, double sideRows, double innerRows, bool otherSideDistinct)
    {
        if (!otherSideDistinct || sideRows <= 0.0 || unmatchedRows <= 0.0)
        {
            return unmatchedRows;
        }

        return Math.Min(unmatchedRows, Math.Max(0.0, sideRows - innerRows));
    }

    private static double EstimateOuterUnmatchedRows(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        EquatableList<JoinColPredicate> predicates,
        bool isLeftExposed,
        double residualSel,
        double innerRows,
        CardinalityModelOptions options)
    {
        var rawExposedRows = isLeftExposed ? leftStats.RowCount : rightStats.RowCount;
        if (rawExposedRows <= 0.0)
        {
            return 0.0;
        }

        var exposedRows = Math.Max(1.0, rawExposedRows);
        var semiKind = isLeftExposed ? JoinKind.LeftSemi : JoinKind.RightSemi;
        var semiRows = EstimateFilteringJoinRows(leftStats, rightStats, predicates, semiKind, semiKind, 1.0, options);
        var matchedShare = semiRows / exposedRows;
        if (options.Estimator == CardinalityEstimator.New)
        {
            matchedShare = ContextMatchedShare(leftStats, rightStats, predicates, isLeftExposed, exposedRows, matchedShare, innerRows, options);
        }

        var matchProb = Math.Clamp(matchedShare * residualSel, 0.0, 1.0);
        return exposedRows * (1.0 - matchProb);
    }

    internal static bool CollectSideShares(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        EquatableList<JoinColPredicate> predicates,
        bool isLeftExposed,
        double joinRows,
        EngineDistinctContext collected,
        CardinalityModelOptions options,
        EngineDistinctContext? incoming = null)
    {
        var exposedRows = Math.Max(1.0, isLeftExposed ? leftStats.RowCount : rightStats.RowCount);
        var semiKind = isLeftExposed ? JoinKind.LeftSemi : JoinKind.RightSemi;
        try
        {
            var semiRows = EstimateFilteringJoinRows(leftStats, rightStats, predicates, semiKind, semiKind, 1.0, options);
            ContextMatchedShare(leftStats, rightStats, predicates, isLeftExposed, exposedRows, semiRows / exposedRows, joinRows, options, collected, incoming);
            return true;
        }
        catch (UnmodeledEstimateException)
        {
            return false;
        }
    }

    private static double ContextMatchedShare(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        EquatableList<JoinColPredicate> predicates,
        bool isLeftExposed,
        double exposedRows,
        double wholeShare,
        double joinRows,
        CardinalityModelOptions options,
        EngineDistinctContext? collected = null,
        EngineDistinctContext? incoming = null)
    {
        var exposedStats = isLeftExposed ? leftStats : rightStats;
        var otherStats = isLeftExposed ? rightStats : leftStats;
        EngineStatsState[] sides = [exposedStats, otherStats];
        double[] sideRows = [exposedRows, Math.Max(1.0, otherStats.RowCount)];
        IReadOnlyList<IReadOnlySet<ColRefId>>[] leaves = [JoinShape.LeavesOf(exposedStats), JoinShape.LeavesOf(otherStats)];
        var edges = predicates.Select(p =>
        {
            var first = isLeftExposed ? p.LeftCol : p.RightCol;
            var second = isLeftExposed ? p.RightCol : p.LeftCol;
            var isEquality = p.Operator == ComparisonOperator.Equal;
            return new ContextEdge(
                first,
                second,
                isEquality ? JoinShape.EquivalentColumns(exposedStats, first) : new HashSet<ColRefId> { first },
                isEquality ? JoinShape.EquivalentColumns(otherStats, second) : new HashSet<ColRefId> { second },
                isEquality);
        }).ToList();

        double SemiShare(int index, int side, EngineDistinctContext context)
        {
            var sideIsLeft = side == 0 ? isLeftExposed : !isLeftExposed;
            var reducedColumns = sides[1 - side].ColumnStats.Keys
                .Select(column => (Column: column, Selectivity: context.Selectivity(column)))
                .Where(static c => c.Selectivity < 1.0)
                .ToDictionary(static c => c.Column, static c => c.Selectivity);
            if (side == 0 && predicates.Count == 1 && reducedColumns.Count == 0)
            {
                return Math.Clamp(wholeShare, 0.0, 1.0);
            }

            var left = reducedColumns.Count > 0 && !sideIsLeft ? leftStats.WithContextSelectivities(reducedColumns) : leftStats;
            var right = reducedColumns.Count > 0 && sideIsLeft ? rightStats.WithContextSelectivities(reducedColumns) : rightStats;
            var semiKind = sideIsLeft ? JoinKind.LeftSemi : JoinKind.RightSemi;
            var rows = EstimateFilteringJoinRows(left, right, new EquatableList<JoinColPredicate>([predicates[index]]), semiKind, semiKind, 1.0, options);
            return Math.Clamp(rows / sideRows[side], 0.0, 1.0);
        }

        double? EqualityShare(int index, int side, EngineDistinctContext context)
        {
            var fixes = options.EffectiveCompatibilityLevel >= FixesEnabledCompatibilityLevel;
            var selectivity = EngineJoinContext.ProbSemiSelectivity(new SemiSelectivityInput(
                SemiShare(index, side, context),
                IsEquality: true,
                sideRows[side],
                sides[1 - side].RowCount,
                context.IntersectingSelectivity(sides[1 - side].ColumnStats.Keys),
                SideHistogramDistinct: null,
                fixes,
                HasPatchCollection: true,
                joinRows));
            return !fixes && selectivity <= 0.0 && joinRows > 0.0 ? EngineJoinContext.PatchSemiSelectivity(sideRows[side]) : selectivity;
        }

        double? MultipleShare(IReadOnlyList<int> indexes, int side, EngineDistinctContext context)
        {
            var sideColumns = indexes.Select(i => edges[i].Column(side)).ToList();
            var otherColumns = indexes.Select(i => edges[i].Column(1 - side)).ToList();
            if (!leaves[1 - side].Any(leaf => otherColumns.TrueForAll(leaf.Contains)) && JoinCollectionDistinct.Of(sides[1 - side]) is null)
            {
                return null;
            }

            var sideDistinct = JoinSideDistinct(sides[side], sideColumns, options);
            var otherDistinct = JoinSideDistinct(sides[1 - side], otherColumns, options);
            var reduced = context.Selectivity(otherColumns[0]);
            var otherRows = sides[1 - side].RowCount;
            var inContext = reduced < 1.0 && otherDistinct > 0.0
                ? CardUtilSql12.CardDistinctMunged(otherRows, otherDistinct, EngineHistogramJoinWalk.Clamp(otherRows / otherDistinct), otherRows * reduced)
                : otherDistinct;
            return EngineJoinContext.MultipleEdgesSelectivity(sideDistinct, otherDistinct, inContext);
        }

        double? NonEqualityShare(int index, int side, bool isTop, EngineDistinctContext context) =>
            isTop
                ? SemiShare(index, side, context)
                : EstimateSingleJoinPredicateSelectivity(leftStats, rightStats, predicates[index], JoinKind.Inner, options);

        var recursion = new EngineJoinContext(leaves, edges, new ContextCalculators(EqualityShare, MultipleShare, NonEqualityShare));
        var output = collected ?? new EngineDistinctContext();
        try
        {
            return recursion.TryAdjust(output, incoming) && recursion.Touched
                ? output.Product()
                : wholeShare;
        }
        catch (UnmodeledEstimateException)
        {
            return wholeShare;
        }
    }

    private static (double Left, double Right)? LegacyContextUnmatchedRows(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        RelJoin join,
        CardinalityModelOptions options)
    {
        var predicates = join.Predicates.ToList();
        if (options.Estimator != CardinalityEstimator.Legacy
            || join.Kind is not (JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter)
            || join.ResidualPredicate is not null
            || predicates.Count is < 2 or > MaxLegacyContextEdges
            || predicates.Any(static p => p.Operator != ComparisonOperator.Equal || p.IsNullSafeEqual)
            || predicates.Select(p => p.LeftCol).Distinct().Count() != predicates.Count
            || predicates.Select(p => p.RightCol).Distinct().Count() != predicates.Count
            || leftStats.RowCount <= 0.0
            || rightStats.RowCount <= 0.0)
        {
            return null;
        }

        var leftMatch = join.Kind == JoinKind.RightOuter ? 1.0 : LegacyContextMatch(leftStats, rightStats, predicates, isLeftExposed: true, options);
        var rightMatch = join.Kind == JoinKind.LeftOuter ? 1.0 : LegacyContextMatch(leftStats, rightStats, predicates, isLeftExposed: false, options);
        return leftMatch is { } left && rightMatch is { } right
            ? (leftStats.RowCount * (1.0 - left), rightStats.RowCount * (1.0 - right))
            : null;
    }

    private static double? LegacyContextMatch(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        List<JoinColPredicate> edges,
        bool isLeftExposed,
        CardinalityModelOptions options)
    {
        var product = 1.0;
        for (var i = 0; i < edges.Count; i++)
        {
            var rest = edges.Where((_, index) => index != i).ToList();
            var otherSide = rest.Count == 0 ? 1.0 : LegacyContextMatch(leftStats, rightStats, rest, !isLeftExposed, options);
            if (otherSide is not { } reduction
                || LegacySemiSelectivity(
                    isLeftExposed ? leftStats : rightStats,
                    isLeftExposed ? rightStats : leftStats,
                    edges[i],
                    isLeftExposed,
                    options,
                    reduction) is not { } match)
            {
                return null;
            }

            product *= Math.Clamp(match, 0.0, 1.0);
        }

        return product;
    }

    private static double? LegacyGroupedSemiSelectivity(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        List<JoinColPredicate> predicates,
        bool isLeftExposed,
        JoinKind actualKind,
        CardinalityModelOptions options)
    {
        var semiKind = actualKind switch
        {
            JoinKind.LeftAntiSemi => JoinKind.LeftSemi,
            JoinKind.RightAntiSemi => JoinKind.RightSemi,
            _ => actualKind,
        };
        var selectivities = new List<double>(predicates.Count);
        foreach (var predicate in predicates)
        {
            double? child = null;
            if (semiKind is JoinKind.LeftSemi or JoinKind.RightSemi
                && !ComparesConvertedKeysByDistinct(leftStats, predicate.LeftCol, rightStats, predicate.RightCol, options.Estimator))
            {
                try
                {
                    if (TryEstimateRangeJoinSelectivity(leftStats, rightStats, predicate, HistogramJoinKind.Semi, isLeftExposed, semiKind, options, out var walked))
                    {
                        child = walked;
                    }
                }
                catch (UnmodeledEstimateException)
                {
                    child = null;
                }
            }

            child ??= LegacySemiSelectivity(
                isLeftExposed ? leftStats : rightStats,
                isLeftExposed ? rightStats : leftStats,
                predicate,
                isLeftExposed,
                options);
            if (child is not { } selectivity)
            {
                return null;
            }

            selectivities.Add(CardinalityConstants.ClampSelectivity(selectivity));
        }

        return LegacyMultiColumnDensity.JoinSelectivity(
                leftStats,
                rightStats,
                predicates,
                selectivities,
                isLeftExposed ? JoinKind.LeftSemi : JoinKind.RightSemi) is { } grouped
            ? Math.Min(grouped, selectivities.Min())
            : null;
    }

    private static double EstimateFilteringJoinRows(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        EquatableList<JoinColPredicate> predicates,
        JoinKind joinKind,
        JoinKind actualKind,
        double residualSel,
        CardinalityModelOptions options)
    {
        var isLeftExposed = joinKind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
        var isAnti = joinKind is JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi;
        var exposedStats = isLeftExposed ? leftStats : rightStats;
        var otherStats = isLeftExposed ? rightStats : leftStats;
        var exposedRows = Math.Max(0.0, exposedStats.RowCount);
        var otherRows = Math.Max(0.0, otherStats.RowCount);
        if (otherRows <= 0.0)
        {
            return isAnti ? exposedRows : 0.0;
        }

        if (predicates.Count == 1)
        {
            otherRows *= otherStats.ContextSelectivity(isLeftExposed ? predicates[0].RightCol : predicates[0].LeftCol);
        }

        if (LegacyColumnComparison.SemiSelectivity(leftStats, rightStats, predicates, isLeftExposed, options) is { } comparisonSemi)
        {
            var matched = CardinalityConstants.ClampSelectivity(comparisonSemi * residualSel);
            return exposedRows * (isAnti ? 1.0 - matched : matched);
        }

        var eqPreds = predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var nonEqPreds = predicates.Where(p => p.Operator != ComparisonOperator.Equal).ToList();
        if (predicates.Count == 1
            && residualSel >= 1.0
            && !ComparesConvertedKeysByDistinct(leftStats, predicates[0].LeftCol, rightStats, predicates[0].RightCol, options.Estimator)
            && TryEstimateRangeJoinSelectivity(
                leftStats,
                rightStats,
                predicates[0],
                isAnti ? HistogramJoinKind.Anti : HistogramJoinKind.Semi,
                isLeftExposed,
                actualKind,
                options,
                out var rangeFilteringSel))
        {
            return exposedRows * CardinalityConstants.ClampSelectivity(rangeFilteringSel);
        }

        if (predicates.Count == 1
            && residualSel >= 1.0
            && !ComparesConvertedKeysByDistinct(leftStats, predicates[0].LeftCol, rightStats, predicates[0].RightCol, options.Estimator)
            && LegacySemiSelectivity(exposedStats, otherStats, predicates[0], isLeftExposed, options) is { } legacySemi)
        {
            return exposedRows * CardinalityConstants.ClampSelectivity(isAnti ? 1.0 - legacySemi : legacySemi);
        }

        double semiSel;
        if (eqPreds.Count == 0 && nonEqPreds.Count == 0)
        {
            semiSel = 1.0;
        }
        else if (eqPreds.Count == 0)
        {
            var nonEqSels = new List<double>(nonEqPreds.Count);
            foreach (var nep in nonEqPreds)
            {
                nonEqSels.Add(EstimateSingleJoinPredicateSelectivity(leftStats, rightStats, nep, actualKind, options));
            }

            semiSel = FilterCardinalityEstimator.CombineAnd(nonEqSels, options);
        }
        else if (eqPreds.Count == 1)
        {
            var first = eqPreds[0];
            var exposedCol = isLeftExposed ? first.LeftCol : first.RightCol;
            var otherCol = isLeftExposed ? first.RightCol : first.LeftCol;
            exposedStats.ColumnStats.TryGetValue(exposedCol, out var eInfo);
            otherStats.ColumnStats.TryGetValue(otherCol, out var oInfo);
            var exposedNullFactor = first.IsNullSafeEqual ? 1.0 : Math.Max(0.0, 1.0 - (eInfo?.NullFraction ?? 0.0));
            if (eInfo?.LeadingStats is { HistogramSteps.Count: > 0 }
                && oInfo?.LeadingStats is { HistogramSteps.Count: > 0 }
                && !ComparesConvertedKeysByDistinct(exposedStats, exposedCol, otherStats, otherCol, options.Estimator))
            {
                using var semiOrder = HistogramEvaluator.UseStringOrder(ColumnType(eInfo));
                semiSel = CardinalityConstants.ClampSelectivity(
                    EngineJoinHistogramAligner.EstimateSemiJoinSelectivity(
                        new SemiJoinExposedStats(eInfo, exposedStats.BaseRowCount, Math.Max(1.0, exposedRows)),
                        new SemiJoinOtherStats(oInfo, otherStats.BaseRowCount, Math.Max(1.0, otherRows)),
                        options,
                        first.IsNullSafeEqual,
                        isAnti));
            }
            else
            {
                var dExposed = eInfo is not null
                    ? Math.Max(1.0, eInfo.DistinctCount)
                    : Math.Max(1.0, Math.Sqrt(Math.Max(1.0, exposedRows)));
                var dOtherBase = oInfo is not null
                    ? Math.Max(1.0, oInfo.DistinctCount)
                    : Math.Max(1.0, Math.Sqrt(Math.Max(1.0, otherStats.BaseRowCount)));
                var dOther = otherRows < otherStats.BaseRowCount
                    ? GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(otherStats.BaseRowCount, dOtherBase, otherRows, options.Estimator)
                    : dOtherBase;
                semiSel = CardinalityConstants.ClampSelectivity((Math.Min(dExposed, dOther) / dExposed) * exposedNullFactor);
            }
        }
        else if (options.Estimator == CardinalityEstimator.Legacy
            && LegacyGroupedSemiSelectivity(leftStats, rightStats, eqPreds, isLeftExposed, actualKind, options) is { } groupedSemi)
        {
            semiSel = CardinalityConstants.ClampSelectivity(groupedSemi);
        }
        else
        {
            var exposedCols = eqPreds.Select(p => isLeftExposed ? p.LeftCol : p.RightCol).ToList();
            var otherCols = eqPreds.Select(p => isLeftExposed ? p.RightCol : p.LeftCol).ToList();
            var dExposed = MultiColDistinct(exposedStats, exposedCols, exposedRows, options);
            var dOtherBase = MultiColDistinct(otherStats, otherCols, otherStats.BaseRowCount, options);

            var dOther = otherRows < otherStats.BaseRowCount
                ? GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(otherStats.BaseRowCount, dOtherBase, otherRows, options.Estimator)
                : dOtherBase;
            semiSel = CardinalityConstants.ClampSelectivity(Math.Min(dExposed, dOther) / dExposed);
        }

        if (eqPreds.Count > 0 && nonEqPreds.Count > 0)
        {
            var extraSels = new List<double>(nonEqPreds.Count + 1) { semiSel };
            foreach (var nep in nonEqPreds)
            {
                extraSels.Add(EstimateSingleJoinPredicateSelectivity(leftStats, rightStats, nep, actualKind, options));
            }

            semiSel = FilterCardinalityEstimator.CombineAnd(extraSels, options);
        }

        semiSel = CardinalityConstants.ClampSelectivity(semiSel * residualSel);
        if (!isAnti)
        {
            return exposedRows * semiSel;
        }

        if (eqPreds.Count == 1 && exposedRows > 0.0)
        {
            var exposedCol = isLeftExposed ? eqPreds[0].LeftCol : eqPreds[0].RightCol;
            if (exposedStats.ColumnStats.TryGetValue(exposedCol, out var eInfo) && eInfo.DistinctCount > 0.0)
            {
                var dExp = Math.Max(1.0, eInfo.DistinctCount);
                var unmatchedDistinct = Math.Max(Math.Min(dExp, 1.0), dExp - dExp * semiSel);
                return Math.Max(unmatchedDistinct, exposedRows * (1.0 - semiSel));
            }
        }

        if (eqPreds.Count > 1 && exposedRows > 0.0)
        {
            var exposedCols = eqPreds.Select(p => isLeftExposed ? p.LeftCol : p.RightCol).ToList();
            var dExp = MultiColDistinct(exposedStats, exposedCols, exposedRows, options);
            if (dExp > 0.0)
            {
                return Math.Max(exposedRows / dExp, exposedRows * (1.0 - semiSel));
            }
        }

        return Math.Max(0.0, exposedRows * (1.0 - semiSel));
    }

    internal static bool UsesCollectionDistinct(EngineStatsState stats, IReadOnlyList<ColRefId> cols, CardinalityModelOptions options) =>
        stats.IsFilteredLeaf
        && options.Estimator == CardinalityEstimator.New
        && cols.Count > 1
        && cols.All(column => HasUsableDistinctInput(stats, column, options));

    private static bool ReadsUnfilteredDistinct(EngineStatsState stats, IReadOnlyList<ColRefId> cols, CardinalityModelOptions options) =>
        stats.IsFilteredLeaf
        && options.Estimator == CardinalityEstimator.New
        && IsFilteredByMoreThanHalfARow(stats)
        && cols.All(column => HasUsableDistinctInput(stats, column, options));

    private static bool HasUsableDistinctInput(EngineStatsState stats, ColRefId column, CardinalityModelOptions options)
    {
        if (!stats.ColumnStats.TryGetValue(column, out var info))
        {
            return false;
        }

        var hasHistogram = info.LeadingStats is { HistogramSteps.Count: > 0 };
        if (!hasHistogram && !info.IsUnique)
        {
            return false;
        }

        var domain = stats.Constraints.GetDomain(column);
        return !HasDistinctFilter(stats)
            || HasNoValueConstraint(domain)
            || AllowsOnlyNull(domain)
            || (hasHistogram && BuildRangeJoinHistogram(info, stats, false, options.IntervalTranslationLevel) is not null);
    }

    internal static double LeafColumnsDistinct(EngineStatsState stats, ColRefSet columns, bool useContext, CardinalityModelOptions options)
    {
        var child = LeafSide(stats);
        if (!HasDistinctFilter(stats))
        {
            var plan = CardUtilSql12.PlanCollectionDistinct(child, columns, 0)
                ?? throw new UnmodeledEstimateException("A distinct count without a calculation plan is not modelled.");
            return CardUtilSql12.CardDistinct(
                DistinctPlanKind.Collection,
                useContext,
                child.Cardinality,
                () => child.Cardinality,
                () => CardUtilSql12.CollectionDistinct(child, plan, 1.0, new Dictionary<ColRefId, double>(), options));
        }

        var side = FilteredSide(stats, child, options);
        var filteredPlan = CardUtilSql12.PlanFilteredDistinct(side, columns, 0)
            ?? throw new UnmodeledEstimateException("A distinct count without a calculation plan is not modelled.");
        return CardUtilSql12.CardDistinct(
            DistinctPlanKind.Collection,
            useContext,
            side.Cardinality,
            () => CardUtilSql12.FilterCardForColumns(side, columns, useContext),
            () => CardUtilSql12.FilteredDistinct(side, filteredPlan, columns, useContext, options));
    }

    internal static double LeafCardForColumns(EngineStatsState stats, ColRefSet columns, bool useContext, CardinalityModelOptions options) =>
        stats.IsFilteredLeaf && options.Estimator == CardinalityEstimator.New && IsFilteredByMoreThanHalfARow(stats)
            ? CardUtilSql12.FilterCardForColumns(FilteredSide(stats, LeafSide(stats), options), columns, useContext)
            : stats.RowCount;

    private static bool IsFilteredByMoreThanHalfARow(EngineStatsState stats) => stats.RowCount < stats.BaseRowCount - 0.5;

    internal static bool HasDistinctFilter(EngineStatsState stats) =>
        IsFilteredByMoreThanHalfARow(stats)
        || (stats.HasFilterPredicate && stats.ColumnStats.Keys.Any(column => !HasNoValueConstraint(stats.Constraints.GetDomain(column))));

    internal static LeafDistinctSide LeafSide(EngineStatsState stats)
    {
        var card = stats.BaseRowCount;
        return new LeafDistinctSide(
            card,
            ColRefSet.From(stats.ColumnStats.Keys),
            stats.MultiColDensities
                .Where(d => d.AllDensity > 0.0)
                .GroupBy(d => ColRefSet.From(d.Columns))
                .Select(g => new MultiColumnStatistics(g.Key, g.Max(d => 1.0 / (float)d.AllDensity)))
                .ToList(),
            column => stats.ColumnStats.TryGetValue(column, out var info) && (info.IsUnique || info.LeadingStats is not null),
            (column, selectivity) =>
            {
                if (!stats.ColumnStats.TryGetValue(column, out var info))
                {
                    return null;
                }

                if (info.IsUnique)
                {
                    return CardUtilSql12.CardDistinctMunged(card, card, 1.0, selectivity * card);
                }

                if (info.LeadingStats is not { } stat)
                {
                    return null;
                }

                var histogram = stat.HistogramSteps.Count > 0 ? WalkHistogram.Build(stat, ColumnType(info)) : null;
                return histogram?.CardDistinctMunged(Math.Min(selectivity, 1.0)) ?? info.DistinctCount;
            });
    }

    internal static FilteredDistinctSide FilteredSide(EngineStatsState stats, LeafDistinctSide child, CardinalityModelOptions options) => new(
        child,
        stats.RowCount,
        ColRefSet.From(stats.ColumnStats
            .Where(c => c.Value.LeadingStats is { HistogramSteps.Count: > 0 }
                && !HasNoValueConstraint(stats.Constraints.GetDomain(c.Key)))
            .Select(c => c.Key)),
        column => LocalSelectivity(stats, column, options),
        (column, useContext) => FilteredColumnDistinct(stats, column, useContext, options));

    private static bool AllowsOnlyNull(ConstraintDomain domain) => domain.Intervals.Count == 0 && domain.AllowsNull;

    private static double? LocalSelectivity(EngineStatsState stats, ColRefId column, CardinalityModelOptions options)
    {
        var info = stats.ColumnStats[column];
        if (AllowsOnlyNull(stats.Constraints.GetDomain(column)))
        {
            return info.NullFraction;
        }

        var full = info.LeadingStats is { } stat ? WalkHistogram.Build(stat, ColumnType(info)) : null;
        var truncated = BuildRangeJoinHistogram(info, stats, false, options.IntervalTranslationLevel);
        return full is { TotalRows: > 0.0 } && truncated is not null
            ? EngineHistogramJoinWalk.Clamp(truncated.TotalRows / full.TotalRows)
            : null;
    }

    private static double? FilteredColumnDistinct(EngineStatsState stats, ColRefId column, bool useContext, CardinalityModelOptions options)
    {
        var info = stats.ColumnStats[column];
        if (info.LeadingStats is not { HistogramSteps.Count: > 0 })
        {
            return null;
        }

        if (AllowsOnlyNull(stats.Constraints.GetDomain(column)))
        {
            return 1.0;
        }

        return BuildRangeJoinHistogram(info, stats, useContext, options.IntervalTranslationLevel)?.TotalDistinct ?? info.DistinctCount;
    }

    private static double MultiColDistinct(EngineStatsState stats, IReadOnlyList<ColRefId> cols, double targetRows, CardinalityModelOptions options)
    {
        if (cols.Count > 1 && JoinCollectionDistinct.TryEstimate(stats, cols, false, options) is { } joined)
        {
            return joined;
        }

        if (UsesCollectionDistinct(stats, cols, options))
        {
            return LeafColumnsDistinct(stats, ColRefSet.From(cols), targetRows < stats.BaseRowCount, options);
        }

        var (matched, remaining) = stats.PartitionMultiColDensities(cols);
        if (matched.Count == 1 && remaining.Count == 0)
        {
            return Math.Max(1.0, 1.0 / Math.Max(1e-12, matched[0].AllDensity));
        }

        var distincts = new List<double>(matched.Count + remaining.Count);
        foreach (var dv in matched)
        {
            distincts.Add(Math.Max(1.0, 1.0 / Math.Max(1e-12, dv.AllDensity)));
        }

        foreach (var c in remaining)
        {
            distincts.Add(stats.ColumnStats.TryGetValue(c, out var info) ? Math.Max(1.0, info.DistinctCount) : Math.Sqrt(Math.Max(1.0, targetRows)));
        }

        return distincts.Count == 1
            ? distincts[0]
            : GroupByAndTopCardinalityEstimator.CombineDistinctCounts(targetRows, distincts, options);
    }

    internal static TypeInference.SqlType? ColumnType(ColRefStatInfo info) =>
        info.SourceTable?.Columns.FirstOrDefault(c => string.Equals(c.Name, info.ColumnName, StringComparison.OrdinalIgnoreCase))?.Type;

    internal static bool TryColumnOverlapRatio(
        ColRefId outerColumn,
        EngineStatsState outerStats,
        ColRefId innerColumn,
        EngineStatsState innerStats,
        int compatibilityLevel,
        out double ratio)
    {
        ratio = 1.0;
        outerStats.ColumnStats.TryGetValue(outerColumn, out var outerInfo);
        innerStats.ColumnStats.TryGetValue(innerColumn, out var innerInfo);
        if (outerInfo?.LeadingStats is not { HistogramSteps.Count: > 0 }
            || innerInfo?.LeadingStats is not { HistogramSteps.Count: > 0 })
        {
            return true;
        }

        if (!Equals(ColumnType(outerInfo), ColumnType(innerInfo)))
        {
            return false;
        }

        var outerHistogram = BuildRangeJoinHistogram(outerInfo, outerStats, false, compatibilityLevel);
        var innerHistogram = BuildRangeJoinHistogram(innerInfo, innerStats, false, compatibilityLevel);
        if (outerHistogram is null
            || innerHistogram is null
            || !EngineHistogramIntervalFilter.TryOverlapSelectivity(innerHistogram, outerHistogram, compatibilityLevel, out var selectivity))
        {
            return false;
        }

        ratio = selectivity;
        return true;
    }

    internal static WalkHistogram? BuildRangeJoinHistogram(ColRefStatInfo? info, EngineStatsState stats, bool munge, int compatibilityLevel)
    {
        if (info?.SourceTable is null
            || (info.Context?.Statistic ?? info.LeadingStats) is not { HistogramSteps.Count: > 0 } stat)
        {
            return null;
        }

        var histogram = WalkHistogram.Build(stat, ColumnType(info));
        if (histogram is null)
        {
            return null;
        }

        var domain = stats.Constraints.GetDomain(info.ColRef);
        if (histogram.Kind == WalkKeyKind.SortOrderString
            && info.OrderedRange is { } range
            && RestrictJoinHistogram(histogram, range, info, stats, munge, compatibilityLevel) is { } ranged)
        {
            return ranged;
        }

        return RestrictJoinHistogram(histogram, domain, info, stats, munge, compatibilityLevel);
    }

    private static WalkHistogram? RestrictJoinHistogram(
        WalkHistogram histogram,
        ConstraintDomain domain,
        ColRefStatInfo info,
        EngineStatsState stats,
        bool munge,
        int compatibilityLevel)
    {
        if (!domain.AllowsNull)
        {
            histogram = histogram.WithoutNulls();
        }

        var constrained = !HasNoValueConstraint(domain);
        var contextSelectivity = munge ? stats.ContextSelectivity(info.ColRef) : 1.0;
        if (!constrained && Math.Abs(stats.RowCount - stats.BaseRowCount) <= 0.5)
        {
            return contextSelectivity < 1.0 ? histogram.Munged(contextSelectivity) : histogram;
        }

        if (!stats.IsFilteredLeaf
            || stats.RowCount <= 0.0
            || stats.Constraints.Comparisons.ContainsKey(info.ColRef))
        {
            return null;
        }

        IReadOnlyList<IntervalElement>? elements = null;
        if (constrained && !TryIntervalElements(domain, histogram, ColumnType(info), out elements))
        {
            return null;
        }

        var source = histogram;
        if (munge)
        {
            var probability = stats.BaseRowCount > 0.0 ? EngineHistogramJoinWalk.Clamp(stats.RowCount / stats.BaseRowCount) : 0.0;
            probability = EngineHistogramJoinWalk.Clamp(probability * contextSelectivity);
            if (info.Context is { FilterSelectivity: > 0.0 and < 1.0 } context)
            {
                probability = Math.Min(EngineHistogramJoinWalk.Clamp(probability / context.FilterSelectivity), 1.0);
            }

            var own = 1.0;
            if (constrained)
            {
                if (!EngineHistogramIntervalFilter.TryFilter(histogram, elements!, domain.AllowsNull, compatibilityLevel, out var ownHistogram))
                {
                    return null;
                }

                if (ownHistogram is not null && histogram.TotalRows > 0.0)
                {
                    own = EngineHistogramJoinWalk.Clamp(own * EngineHistogramJoinWalk.Clamp(ownHistogram.TotalRows / histogram.TotalRows));
                }
            }

            if (own > 0.0)
            {
                probability = Math.Min(EngineHistogramJoinWalk.Clamp(probability / own), 1.0);
            }

            source = probability >= 1.0 ? histogram : histogram.Munged(probability);
            if (source is null)
            {
                return null;
            }
        }

        if (!constrained)
        {
            return source;
        }

        if (!EngineHistogramIntervalFilter.TryFilter(source, elements!, domain.AllowsNull, compatibilityLevel, out var filtered)
            || filtered is null
            || filtered.TotalRows <= 0.0)
        {
            return null;
        }

        return filtered;
    }

    private static bool TryIntervalElements(ConstraintDomain domain, WalkHistogram histogram, SqlType? type, out IReadOnlyList<IntervalElement>? elements)
    {
        elements = null;
        if (domain.Intervals.Count == 0)
        {
            return false;
        }

        var list = new List<IntervalElement>();
        foreach (var interval in domain.Intervals)
        {
            if (!interval.Low.IsNegativeInfinity
                && !interval.High.IsPositiveInfinity
                && interval.Low.IsInclusive
                && interval.High.IsInclusive
                && interval.Low.CompareTo(interval.High) == 0)
            {
                if (!TryBound(interval.Low, histogram, type, out var point))
                {
                    return false;
                }

                list.Add(new IntervalElement(point, EngineHistogramIntervalFilter.Equal));
                continue;
            }

            if (!interval.Low.IsNegativeInfinity)
            {
                if (!TryBound(interval.Low, histogram, type, out var low))
                {
                    return false;
                }

                list.Add(new IntervalElement(low, interval.Low.IsInclusive ? EngineHistogramIntervalFilter.GreaterThanOrEqual : EngineHistogramIntervalFilter.GreaterThan));
            }

            if (!interval.High.IsPositiveInfinity)
            {
                if (!TryBound(interval.High, histogram, type, out var high))
                {
                    return false;
                }

                list.Add(new IntervalElement(high, interval.High.IsInclusive ? EngineHistogramIntervalFilter.LessThanOrEqual : EngineHistogramIntervalFilter.LessThan));
            }
        }

        elements = list;
        return list.Count > 0;
    }

    private static bool TryBound(ConstraintBound bound, WalkHistogram histogram, SqlType? type, out object value)
    {
        value = 0L;
        switch (histogram.MinKey.Value)
        {
            case SqlSortString key:
                if (bound.StringValue is not { } text || !EngineSqlSortOrder.TryRawBytes(text, false, out _))
                {
                    return false;
                }

                value = new SqlSortString(text, key.SortId);
                return true;
            case byte or short or int or long:
                if (!TryIntegerBound(bound, out var integral))
                {
                    return false;
                }

                value = integral;
                return true;
            case decimal or double or float:
                if (bound.NumericValue is not { } numeric)
                {
                    return false;
                }

                value = numeric;
                return true;
            case DateTime or TimeSpan:
                if (type is null || !TemporalConstant.IsTemporal(type))
                {
                    return false;
                }

                var constant = bound.TemporalTicks is { } ticks
                    ? new TemporalConstant(bound.StringValue ?? string.Empty, ticks)
                    : bound.StringValue is { } written
                        ? TemporalConstant.TryCreate(type, written)
                        : null;
                if (constant is null)
                {
                    return false;
                }

                value = constant.ToClrValue(type.Category);
                return true;
            default:
                return false;
        }
    }

    private static bool TryIntegerBound(ConstraintBound bound, out long value)
    {
        value = 0;
        if (bound.NumericValue is not { } numeric
            || numeric != decimal.Truncate(numeric)
            || numeric < long.MinValue
            || numeric > long.MaxValue)
        {
            return false;
        }

        value = (long)numeric;
        return true;
    }

    private static bool IsConstrainedNonIntegerHistogramColumn(ColRefStatInfo? info, EngineStatsState stats, ColRefId col) =>
        info?.LeadingStats is { HistogramSteps.Count: > 0 }
        && ColumnType(info)?.Category is not (SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt)
        && !HasNoValueConstraint(stats.Constraints.GetDomain(col));

    internal static bool IsSinglePoint(ConstraintDomain domain) =>
        domain.Intervals.Count == 1
        && !domain.Intervals[0].Low.IsNegativeInfinity
        && !domain.Intervals[0].High.IsPositiveInfinity
        && domain.Intervals[0].Low.IsInclusive
        && domain.Intervals[0].High.IsInclusive
        && domain.Intervals[0].Low.CompareTo(domain.Intervals[0].High) == 0;

    internal static bool HasNoValueConstraint(ConstraintDomain domain) =>
        domain.Intervals.Count == 1 && domain.Intervals[0].Low.IsNegativeInfinity && domain.Intervals[0].High.IsPositiveInfinity;

    private static bool LacksImpliedRange(EngineStatsState side, ColRefId sideCol, EngineStatsState other, ColRefId otherCol) =>
        side.IsFilteredLeaf
        && side.RowCount < side.BaseRowCount - 0.5
        && !HullImplies(side.Constraints.GetDomain(sideCol), other.Constraints.GetDomain(otherCol));

    private static bool HullImplies(ConstraintDomain side, ConstraintDomain other)
    {
        if (side.IsContradiction || other.Intervals.Count == 0)
        {
            return true;
        }

        if (side.Intervals.Count == 0)
        {
            return false;
        }

        var sideLow = side.Intervals[0].Low;
        var sideHigh = side.Intervals[^1].High;
        var otherLow = other.Intervals[0].Low;
        var otherHigh = other.Intervals[^1].High;
        var lowCmp = sideLow.CompareTo(otherLow);
        var highCmp = sideHigh.CompareTo(otherHigh);
        return (lowCmp > 0 || (lowCmp == 0 && (!sideLow.IsInclusive || otherLow.IsInclusive)))
            && (highCmp < 0 || (highCmp == 0 && (!sideHigh.IsInclusive || otherHigh.IsInclusive)));
    }

    private static bool TryEstimateRangeJoinSelectivity(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        JoinColPredicate pred,
        HistogramJoinKind kind,
        bool exposedIsLeft,
        JoinKind actualKind,
        CardinalityModelOptions options,
        out double selectivity)
    {
        selectivity = 0.0;
        if (options.Estimator != CardinalityEstimator.New
            || EngineHistogramJoinWalk.CmpCode(pred.Operator) is not { } plainCmp
            || (options.AssumeJoinPredicateDependsOnFilters && pred.Operator != ComparisonOperator.Equal))
        {
            return false;
        }

        var cmp = pred.IsNullSafeEqual ? EngineHistogramJoinWalk.NullSafeCode : plainCmp;

        leftStats.ColumnStats.TryGetValue(pred.LeftCol, out var lInfo);
        rightStats.ColumnStats.TryGetValue(pred.RightCol, out var rInfo);
        if (pred.Operator == ComparisonOperator.Equal
            && (LacksImpliedRange(leftStats, pred.LeftCol, rightStats, pred.RightCol)
                || LacksImpliedRange(rightStats, pred.RightCol, leftStats, pred.LeftCol)))
        {
            throw new UnmodeledEstimateException("A range filter on one join column is implied on the other side's filtered input, which is not modelled.");
        }

        if (pred.Operator == ComparisonOperator.Equal
            && (leftStats.ParameterBoundColumns.Contains(pred.LeftCol) || rightStats.ParameterBoundColumns.Contains(pred.RightCol)))
        {
            throw new UnmodeledEstimateException("A variable or parameter bound on an equality join column is pushed to the other side's input, which is not modelled.");
        }

        var filteringJoin = actualKind is JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi;
        var leftExposedJoin = actualKind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
        var assumeDependent = options.AssumeJoinPredicateDependsOnFilters;
        var leftHist = JoinInputHistogram(lInfo, leftStats, pred.LeftCol, assumeDependent || (filteringJoin && !leftExposedJoin), options.IntervalTranslationLevel);
        var rightHist = JoinInputHistogram(rInfo, rightStats, pred.RightCol, assumeDependent || (filteringJoin && leftExposedJoin), options.IntervalTranslationLevel);
        if (pred.Operator == ComparisonOperator.Equal
            && ((leftHist is null && IsConstrainedNonIntegerHistogramColumn(lInfo, leftStats, pred.LeftCol))
                || (rightHist is null && IsConstrainedNonIntegerHistogramColumn(rInfo, rightStats, pred.RightCol))))
        {
            throw new UnmodeledEstimateException("A filtered join column whose histogram cannot be restricted to the filter is not modelled.");
        }

        if (leftHist is null
            || rightHist is null
            || lInfo is null
            || rInfo is null
            || (!ImplicitJoinConversion.ConvertedKeysShareHistogramOrder(ColumnType(lInfo), ColumnType(rInfo))
                && !ImplicitJoinConversion.SharesByteCharacterOrder(ColumnType(lInfo), ColumnType(rInfo))
                && (ColumnType(lInfo)?.Category != ColumnType(rInfo)?.Category
                    || !string.Equals(ColumnType(lInfo)?.Collation?.Name, ColumnType(rInfo)?.Collation?.Name, StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        double? Walk(HistogramJoinKind walkKind) => exposedIsLeft
            ? EngineHistogramJoinWalk.EstimateSelectivity(leftHist, rightHist, cmp, walkKind, options.AssumeJoinPredicateDependsOnFilters, options.HistogramWalker)
            : EngineHistogramJoinWalk.EstimateSelectivity(rightHist, leftHist, EngineHistogramJoinWalk.Commute(cmp), walkKind, options.AssumeJoinPredicateDependsOnFilters, options.HistogramWalker);

        if (Walk(kind) is not { } edgeSelectivity)
        {
            return false;
        }

        if (kind != HistogramJoinKind.Anti
            && pred.Operator == ComparisonOperator.Equal
            && lInfo.LeadingStats is { } lStat
            && rInfo.LeadingStats is { } rStat
            && edgeSelectivity <= 0.0
            && JoinCardinalityEstimator.AscendingKeyApplies(lStat, leftStats.BaseRowCount, rStat, rightStats.BaseRowCount, options))
        {
            var leftInput = new JoinInput(lInfo.SourceTable!, Math.Max(1.0, leftStats.BaseRowCount), Math.Max(0.0, leftStats.RowCount));
            var rightInput = new JoinInput(rInfo.SourceTable!, Math.Max(1.0, rightStats.BaseRowCount), Math.Max(0.0, rightStats.RowCount));
            edgeSelectivity = kind switch
            {
                HistogramJoinKind.Inner => JoinCardinalityEstimator.AscendingKeyEquiSelectivity(leftInput, rightInput, lStat, rStat, options),
                _ when exposedIsLeft => JoinCardinalityEstimator.AscendingKeySemiSelectivity(leftInput, rightInput, lStat, rStat, options),
                _ => JoinCardinalityEstimator.AscendingKeySemiSelectivity(rightInput, leftInput, rStat, lStat, options),
            };
        }

        selectivity = edgeSelectivity;
        return true;
    }

    private static double AdjustForOverPopulatedDimension(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        JoinColPredicate pred,
        JoinKind actualKind,
        double selectivity,
        CardinalityModelOptions options)
    {
        if (pred.Operator != ComparisonOperator.Equal
            || options.AssumeJoinPredicateDependsOnFilters
            || actualKind is not (JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter))
        {
            return selectivity;
        }

        var inner = actualKind == JoinKind.Inner;
        return OverPopulatedSideSelectivity(leftStats, pred.LeftCol, rightStats, pred.RightCol, inner, selectivity, options)
            ?? OverPopulatedSideSelectivity(rightStats, pred.RightCol, leftStats, pred.LeftCol, inner, selectivity, options)
            ?? selectivity;
    }

    private static double? OverPopulatedSideSelectivity(
        EngineStatsState dimension,
        ColRefId dimensionColumn,
        EngineStatsState other,
        ColRefId otherColumn,
        bool inner,
        double selectivity,
        CardinalityModelOptions options)
    {
        if (!dimension.ColumnStats.TryGetValue(dimensionColumn, out var info)
            || !other.ColumnStats.TryGetValue(otherColumn, out var otherInfo)
            || info.LeadingStats is not { HistogramSteps.Count: > 0 } stat
            || otherInfo.LeadingStats is not { HistogramSteps.Count: > 0 } otherStat
            || WalkHistogram.Build(stat, ColumnType(info)) is not { } unreduced
            || !WalkHistogram.AssumeUnique(unreduced.TotalRows, unreduced.TotalDistinct, unreduced.TotalDistinct)
            || WalkHistogram.Build(otherStat, ColumnType(otherInfo)) is not { } otherUnreduced
            || BuildRangeJoinHistogram(info, dimension, false, options.IntervalTranslationLevel) is not { } own
            || BuildRangeJoinHistogram(info, dimension, true, options.IntervalTranslationLevel) is not { } inContext)
        {
            return null;
        }

        var otherDistinct = otherUnreduced.TotalDistinct;
        var columns = ColRefSet.From([dimensionColumn]);
        var ownDistinct = JoinCollectionDistinct.SimpleJoinCardForColumns(dimension, columns, options) ?? own.TotalDistinct;
        var contextDistinct = JoinCollectionDistinct.SimpleJoinCardForColumns(dimension, columns, options, useContext: true) ?? inContext.TotalDistinct;
        if (!(otherDistinct > 0.0) || !(ownDistinct > otherDistinct) || contextDistinct > otherDistinct)
        {
            return null;
        }

        var adjusted = EngineHistogramJoinWalk.Clamp(EngineHistogramJoinWalk.Clamp(ownDistinct / otherDistinct) * selectivity);
        if (inner && dimension.RowCount > 0.0)
        {
            adjusted = Math.Min(adjusted, EngineHistogramJoinWalk.Clamp(1.0 / dimension.RowCount));
        }

        return adjusted > selectivity ? Math.Min(adjusted, 1.0) : selectivity;
    }

    private static double RedundantFilterFactor(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        JoinColPredicate pred,
        JoinKind actualKind,
        CardinalityModelOptions options)
    {
        if (pred.Operator != ComparisonOperator.Equal
            || options.AssumeJoinPredicateDependsOnFilters
            || options.DisableRedundantFilterJoinAdjustment
            || actualKind is not (JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter)
            || !leftStats.ColumnStats.TryGetValue(pred.LeftCol, out var leftKey)
            || !rightStats.ColumnStats.TryGetValue(pred.RightCol, out var rightKey)
            || leftKey.SourceTable is not { } table
            || !string.Equals(table.QualifiedName, rightKey.SourceTable?.QualifiedName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(leftKey.ColumnName, rightKey.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return 1.0;
        }

        return SameTableFilterFactor(leftStats, rightStats, table, options);
    }

    private static double SelfJoinPairsFilterFactor(EngineStatsState leftStats, EngineStatsState rightStats, CardinalityModelOptions options)
    {
        if (options.DisableRedundantFilterJoinAdjustment)
        {
            return 1.0;
        }

        var factor = 1.0;
        var tables = leftStats.ColumnStats.Values
            .Select(static info => info.SourceTable)
            .OfType<CatalogTable>()
            .DistinctBy(static table => table.QualifiedName, StringComparer.OrdinalIgnoreCase);
        foreach (var table in tables)
        {
            if (rightStats.ColumnStats.Values.Any(info => string.Equals(table.QualifiedName, info.SourceTable?.QualifiedName, StringComparison.OrdinalIgnoreCase)))
            {
                factor = EngineHistogramJoinWalk.Clamp(factor * SameTableFilterFactor(leftStats, rightStats, table, options));
            }
        }

        return factor;
    }

    private static double SameTableFilterFactor(EngineStatsState leftStats, EngineStatsState rightStats, CatalogTable table, CardinalityModelOptions options)
    {
        var factor = 1.0;
        foreach (var (leftColumn, leftInfo) in leftStats.ColumnStats)
        {
            var leftDomain = leftStats.Constraints.GetDomain(leftColumn);
            if (!string.Equals(table.QualifiedName, leftInfo.SourceTable?.QualifiedName, StringComparison.OrdinalIgnoreCase)
                || (HasNoValueConstraint(leftDomain) && leftDomain.AllowsNull))
            {
                continue;
            }

            foreach (var (rightColumn, rightInfo) in rightStats.ColumnStats)
            {
                var rightDomain = rightStats.Constraints.GetDomain(rightColumn);
                if (!string.Equals(table.QualifiedName, rightInfo.SourceTable?.QualifiedName, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(leftInfo.ColumnName, rightInfo.ColumnName, StringComparison.OrdinalIgnoreCase)
                    || (HasNoValueConstraint(rightDomain) && rightDomain.AllowsNull))
                {
                    continue;
                }

                double? selectivity = null;
                if ((leftDomain.AllowsNull || !rightDomain.AllowsNull) && RangesWithin(leftDomain, rightDomain))
                {
                    selectivity = LocalSelectivity(leftStats, leftColumn, options);
                }
                else if ((rightDomain.AllowsNull || !leftDomain.AllowsNull) && RangesWithin(rightDomain, leftDomain))
                {
                    selectivity = LocalSelectivity(rightStats, rightColumn, options);
                }

                if (selectivity is > 0.0)
                {
                    factor /= selectivity.Value;
                }
            }
        }

        return factor;
    }

    private static bool RangesWithin(ConstraintDomain inner, ConstraintDomain outer) =>
        inner.Intervals.All(part => outer.Intervals.Any(whole => whole.Contains(part)));

    private static double? LegacyKeyDensitySelectivity(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        JoinColPredicate pred,
        JoinKind actualKind,
        CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.Legacy
            || pred.Operator != ComparisonOperator.Equal
            || actualKind is not (JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter)
            || !leftStats.ColumnStats.TryGetValue(pred.LeftCol, out var lInfo)
            || !rightStats.ColumnStats.TryGetValue(pred.RightCol, out var rInfo)
            || lInfo.LeadingStats is not { HistogramSteps.Count: > 0 } lStat
            || rInfo.LeadingStats is not { HistogramSteps.Count: > 0 } rStat)
        {
            return null;
        }

        var leftRows = leftStats.RowCount;
        var rightRows = rightStats.RowCount;
        if (leftRows <= 0.0
            || rightRows <= 0.0
            || (LegacyKeyDensity.IsRobust(leftRows, LegacyStepCount(leftStats, lInfo, lStat))
                && LegacyKeyDensity.IsRobust(rightRows, LegacyStepCount(rightStats, rInfo, rStat)))
            || WalkHistogram.Build(lStat, ColumnType(lInfo)) is not { } leftHistogram
            || WalkHistogram.Build(rStat, ColumnType(rInfo)) is not { } rightHistogram
            || leftHistogram.LastKey.CompareTo(rightHistogram.Boundary(0)) < 0
            || rightHistogram.LastKey.CompareTo(leftHistogram.Boundary(0)) < 0)
        {
            return null;
        }

        var selectivity = LegacyKeyDensity.InnerSelectivity(
            leftRows,
            rightRows,
            RowsPerValue(lInfo, lStat, leftStats.BaseRowCount),
            RowsPerValue(rInfo, rStat, rightStats.BaseRowCount));
        return pred.IsNullSafeEqual
            ? selectivity
            : selectivity * Math.Max(0.0, 1.0 - lInfo.NullFraction) * Math.Max(0.0, 1.0 - rInfo.NullFraction);
    }

    internal static (LegacyHistogramWalk Histogram, double ColumnRows) ReducedByOtherColumns(
        EngineStatsState stats,
        ColRefStatInfo info,
        (LegacyHistogramWalk Histogram, double ColumnRows) side)
    {
        var selectivity = stats.RowCount / side.ColumnRows;
        return info.LegacyJoined is not null || info.LegacyPassed is not null || selectivity > LegacyDensityEffectLimit
            ? side
            : (side.Histogram.ReducedBy(selectivity, side.ColumnRows), side.ColumnRows);
    }

    internal static double? LegacySemiSelectivity(
        EngineStatsState exposedStats,
        EngineStatsState otherStats,
        JoinColPredicate pred,
        bool isLeftExposed,
        CardinalityModelOptions options,
        double otherReduction = 1.0)
    {
        if (options.Estimator != CardinalityEstimator.Legacy
            || pred.Operator != ComparisonOperator.Equal
            || !exposedStats.ColumnStats.TryGetValue(isLeftExposed ? pred.LeftCol : pred.RightCol, out var exposedInfo)
            || !otherStats.ColumnStats.TryGetValue(isLeftExposed ? pred.RightCol : pred.LeftCol, out var otherInfo)
            || exposedInfo.LeadingStats is not { HistogramSteps.Count: > 0 } exposedStat
            || otherInfo.LeadingStats is not { HistogramSteps.Count: > 0 } otherStat
            || exposedStats.RowCount <= 0.0
            || otherStats.RowCount <= 0.0)
        {
            return null;
        }

        if (!LegacyKeyDensity.IsRobust(exposedStats.RowCount, LegacyStepCount(exposedStats, exposedInfo, exposedStat))
            || !LegacyKeyDensity.IsRobust(otherStats.RowCount, LegacyStepCount(otherStats, otherInfo, otherStat)))
        {
            if (otherReduction < 1.0)
            {
                return null;
            }

            return LegacyKeyDensity.SemiSelectivity(
                exposedStats.RowCount,
                otherStats.RowCount,
                FilteredRowsPerValue(exposedStats, exposedInfo, exposedStat),
                FilteredRowsPerValue(otherStats, otherInfo, otherStat))
                * (pred.IsNullSafeEqual ? 1.0 : Math.Max(0.0, 1.0 - exposedInfo.NullFraction));
        }

        if (LegacySemiInputs(exposedStats, otherStats, pred, isLeftExposed, options) is not { } inputs)
        {
            return null;
        }

        var (exposed, other) = inputs;
        if (otherReduction < 1.0)
        {
            other = (other.Histogram.ReducedBy(otherReduction, other.ColumnRows), other.ColumnRows);
        }

        var rows = LegacySemiOutput(exposedStats, otherStats, exposed, other, pred.IsNullSafeEqual) is { } output
            ? output.TotalRows
            : LegacyHistogramWalk.SemiRows(
                exposed.Histogram,
                exposed.ColumnRows / exposedStats.RowCount,
                other.Histogram,
                other.ColumnRows / otherStats.RowCount,
                pred.IsNullSafeEqual);
        return rows / exposed.ColumnRows;
    }

    private static ((LegacyHistogramWalk Histogram, double ColumnRows) Exposed, (LegacyHistogramWalk Histogram, double ColumnRows) Other)? LegacySemiInputs(
        EngineStatsState exposedStats,
        EngineStatsState otherStats,
        JoinColPredicate pred,
        bool isLeftExposed,
        CardinalityModelOptions options)
    {
        var exposedColumn = isLeftExposed ? pred.LeftCol : pred.RightCol;
        var otherColumn = isLeftExposed ? pred.RightCol : pred.LeftCol;
        if (options.Estimator != CardinalityEstimator.Legacy
            || pred.Operator != ComparisonOperator.Equal
            || !exposedStats.ColumnStats.TryGetValue(exposedColumn, out var exposedInfo)
            || !otherStats.ColumnStats.TryGetValue(otherColumn, out var otherInfo)
            || exposedInfo.LeadingStats is not { HistogramSteps.Count: > 0 } exposedStat
            || otherInfo.LeadingStats is not { HistogramSteps.Count: > 0 } otherStat
            || exposedStats.RowCount <= 0.0
            || otherStats.RowCount <= 0.0
            || !LegacyKeyDensity.IsRobust(exposedStats.RowCount, LegacyStepCount(exposedStats, exposedInfo, exposedStat))
            || !LegacyKeyDensity.IsRobust(otherStats.RowCount, LegacyStepCount(otherStats, otherInfo, otherStat))
            || (pred.IsNullSafeEqual && (RejectsNullsByFilter(exposedStats, exposedColumn) || RejectsNullsByFilter(otherStats, otherColumn)))
            || LegacySide(exposedStats, exposedInfo) is not { } exposed
            || LegacySide(otherStats, otherInfo) is not { } other
            || !exposed.Histogram.SharesOrderWith(other.Histogram))
        {
            return null;
        }

        return (ReducedByOtherColumns(exposedStats, exposedInfo, exposed), ReducedByOtherColumns(otherStats, otherInfo, other));
    }

    private static bool RejectsNullsByFilter(EngineStatsState stats, ColRefId column) =>
        stats.HasFilterPredicate && !stats.Constraints.GetDomain(column).AllowsNull;

    private static double FilteredRowsPerValue(EngineStatsState stats, ColRefStatInfo info, CatalogStatisticsInfo stat) =>
        Math.Max(1.0, RowsPerValue(info, stat, stats.BaseRowCount) * stats.RowCount / Math.Max(1.0, stats.BaseRowCount));

    private static int LegacyStepCount(EngineStatsState stats, ColRefStatInfo info, CatalogStatisticsInfo stat) =>
        LegacySide(stats, info) is { } side
            ? side.Histogram.StepCount
            : stat.HistogramSteps.Count(static step => step.RangeHighKey is not null);

    private static double? LegacyHistogramWalkSelectivity(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        JoinColPredicate pred,
        JoinKind actualKind,
        CardinalityModelOptions options)
    {
        if (LegacyWalkInputs(leftStats, rightStats, pred, actualKind, options) is not { } inputs)
        {
            return null;
        }

        var (left, right) = inputs;
        if (LegacyInnerOutput(leftStats, rightStats, left, right, pred.IsNullSafeEqual) is { } output)
        {
            return output.TotalRows / left.ColumnRows;
        }

        var rows = LegacyHistogramWalk.JoinRows(
            left.Histogram,
            left.ColumnRows / leftStats.RowCount,
            right.Histogram,
            right.ColumnRows / rightStats.RowCount,
            pred.IsNullSafeEqual);
        return rows / (left.ColumnRows * right.ColumnRows);
    }

    private static ((LegacyHistogramWalk Histogram, double ColumnRows) Left, (LegacyHistogramWalk Histogram, double ColumnRows) Right)? LegacyWalkInputs(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        JoinColPredicate pred,
        JoinKind actualKind,
        CardinalityModelOptions options)
    {
        if (options.Estimator != CardinalityEstimator.Legacy
            || pred.Operator != ComparisonOperator.Equal
            || actualKind is not (JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter)
            || !leftStats.ColumnStats.TryGetValue(pred.LeftCol, out var lInfo)
            || !rightStats.ColumnStats.TryGetValue(pred.RightCol, out var rInfo)
            || leftStats.RowCount <= 0.0
            || rightStats.RowCount <= 0.0
            || (pred.IsNullSafeEqual && (RejectsNullsByFilter(leftStats, pred.LeftCol) || RejectsNullsByFilter(rightStats, pred.RightCol)))
            || LegacySide(leftStats, lInfo) is not { } left
            || LegacySide(rightStats, rInfo) is not { } right
            || !left.Histogram.SharesOrderWith(right.Histogram))
        {
            return null;
        }

        return (ReducedByOtherColumns(leftStats, lInfo, left), ReducedByOtherColumns(rightStats, rInfo, right));
    }

    internal static (LegacyHistogramWalk Histogram, double ColumnRows)? LegacySide(EngineStatsState stats, ColRefStatInfo info)
    {
        try
        {
            return LoadLegacySide(stats, info);
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    private static (LegacyHistogramWalk Histogram, double ColumnRows)? LoadLegacySide(EngineStatsState stats, ColRefStatInfo info)
    {
        if ((info.LegacyJoined ?? info.LegacyPassed) is { } joined)
        {
            return (joined.Histogram, joined.ColumnRows);
        }

        return stats.IsFilteredLeaf && info.LeadingStats is { HistogramSteps.Count: > 0 } statistic
            ? LoadLegacyStatistic(info, statistic, stats.BaseRowCount, stats.HasFilterPredicate ? stats.Constraints.GetDomain(info.ColRef) : null)
            : null;
    }

    internal static (LegacyHistogramWalk Histogram, double ColumnRows)? LoadLegacyStatistic(
        ColRefStatInfo info,
        CatalogStatisticsInfo statistic,
        double tableRows,
        ConstraintDomain? restriction)
    {
        if (ColumnType(info) is not { } type)
        {
            return null;
        }

        using var stringOrder = HistogramEvaluator.UseStringOrder(type);
        var sortId = type.Category is TypeInference.SqlTypeCategory.Char or TypeInference.SqlTypeCategory.VarChar
            ? EngineSqlSortOrder.SortKeyIdOf(type.Collation)
            : EngineSqlSortOrder.WideBinarySortIdOf(type);
        var binary = type.Category is TypeInference.SqlTypeCategory.Binary
            or TypeInference.SqlTypeCategory.VarBinary
            or TypeInference.SqlTypeCategory.Timestamp
            or TypeInference.SqlTypeCategory.UniqueIdentifier;
        var numeric = type.Category is TypeInference.SqlTypeCategory.DateTime
            or TypeInference.SqlTypeCategory.DateTime2
            or TypeInference.SqlTypeCategory.SmallDateTime
            or TypeInference.SqlTypeCategory.DateTimeOffset
            or TypeInference.SqlTypeCategory.Money
            or TypeInference.SqlTypeCategory.SmallMoney
            or TypeInference.SqlTypeCategory.Float
            or TypeInference.SqlTypeCategory.Real
            or TypeInference.SqlTypeCategory.TinyInt
            or TypeInference.SqlTypeCategory.SmallInt
            or TypeInference.SqlTypeCategory.Int
            or TypeInference.SqlTypeCategory.BigInt
            or TypeInference.SqlTypeCategory.Decimal
            or TypeInference.SqlTypeCategory.Date;
        var plain = sortId is null && type.Category is TypeInference.SqlTypeCategory.Char
            or TypeInference.SqlTypeCategory.VarChar
            or TypeInference.SqlTypeCategory.NChar
            or TypeInference.SqlTypeCategory.NVarChar;
        if (sortId is null && !numeric && !plain && !binary)
        {
            return null;
        }

        var load = sortId is { } textOrder
            ? LegacyHistogramWalk.LoadText(statistic, tableRows, textOrder)
            : plain
                ? LegacyHistogramWalk.LoadPlainText(statistic, tableRows)
                : binary
                    ? LegacyHistogramWalk.LoadBinary(statistic, tableRows)
                    : LegacyHistogramWalk.Load(statistic, tableRows);
        if (load is not { } loaded)
        {
            return null;
        }

        if (restriction is null)
        {
            return loaded;
        }

        var intervals = restriction.Intervals;
        if (intervals.Count == 0)
        {
            return null;
        }

        if (binary)
        {
            return intervals.Count == 1 && intervals[0].Low.IsNegativeInfinity && intervals[0].High.IsPositiveInfinity ? loaded : null;
        }

        if (!plain && intervals.All(static interval => IsPoint(interval.Low, interval.High)))
        {
            return LegacyPoints(loaded.Histogram, intervals.Select(static interval => interval.Low), type, sortId);
        }

        if (intervals.Count != 1)
        {
            return null;
        }

        var (low, high) = intervals[0];
        if (low.IsNegativeInfinity && high.IsPositiveInfinity)
        {
            return loaded;
        }

        if (plain)
        {
            return null;
        }

        LegacyHistogramWalk histogram;
        if (sortId is { } order)
        {
            if ((!low.IsNegativeInfinity && low.StringValue is null) || (!high.IsPositiveInfinity && high.StringValue is null))
            {
                return null;
            }

            histogram = loaded.Histogram.RestrictText(low.StringValue, low.IsInclusive, high.StringValue, high.IsInclusive, order);
        }
        else
        {
            var lowValue = NumericBound(low, type);
            var highValue = NumericBound(high, type);
            if ((!low.IsNegativeInfinity && lowValue is null) || (!high.IsPositiveInfinity && highValue is null))
            {
                return null;
            }

            histogram = loaded.Histogram.Restrict(lowValue, low.IsInclusive, highValue, high.IsInclusive);
        }

        return histogram.KeyedRows > 0.0 ? (histogram, histogram.KeyedRows) : null;
    }

    private static bool IsPoint(ConstraintBound low, ConstraintBound high) =>
        !low.IsNegativeInfinity && !high.IsPositiveInfinity && low.CompareTo(high) == 0;

    private static (LegacyHistogramWalk Histogram, double ColumnRows)? LegacyPoints(
        LegacyHistogramWalk loaded,
        IEnumerable<ConstraintBound> points,
        TypeInference.SqlType type,
        int? sortId)
    {
        LegacyHistogramWalk? union = null;
        foreach (var point in points)
        {
            LegacyHistogramWalk filtered;
            if (sortId is { } order)
            {
                if (point.StringValue is not { } text)
                {
                    return null;
                }

                filtered = loaded.EqualText(text, order);
            }
            else
            {
                if (NumericBound(point, type) is not { } number)
                {
                    return null;
                }

                filtered = loaded.Equal(number);
            }

            union = union is null ? filtered : union.Or(filtered);
        }

        return union is { KeyedRows: > 0.0 } ? (union, union.KeyedRows) : null;
    }

    private static double? NumericBound(ConstraintBound bound, TypeInference.SqlType type)
    {
        if (bound.NumericValue is { } number)
        {
            return (double)number;
        }

        return bound.TemporalTicks ?? (bound.StringValue is { } text ? TemporalConstant.TryCreate(type, text)?.Ticks : null);
    }

    internal static double RowsPerValue(ColRefStatInfo info, CatalogStatisticsInfo stat, double baseRows) =>
        info.IsUnique ? 1.0 : Math.Max(1.0, baseRows / Math.Max(1.0, HistogramEvaluator.DistinctCount(stat, Math.Max(1.0, baseRows))));

    private static double ComparedDistinct(EngineStatsState stats, ColRefStatInfo info, CardinalityEstimator estimator) =>
        estimator == CardinalityEstimator.Legacy && stats.RowCount < stats.BaseRowCount
            ? GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(stats.BaseRowCount, info.DistinctCount, stats.RowCount, estimator)
            : info.DistinctCount;

    private static bool ComparesConvertedKeysByDistinct(
        EngineStatsState left,
        ColRefId leftCol,
        EngineStatsState right,
        ColRefId rightCol,
        CardinalityEstimator estimator) =>
        left.ColumnStats.TryGetValue(leftCol, out var leftInfo)
        && right.ColumnStats.TryGetValue(rightCol, out var rightInfo)
        && (ImplicitJoinConversion.ConvertedKeyHasNoHistogram(ColumnType(leftInfo), ColumnType(rightInfo))
            || (estimator == CardinalityEstimator.Legacy
                && ImplicitJoinConversion.LegacyHistogramsNotComparable(ColumnType(leftInfo), ColumnType(rightInfo))))
        && HasNoValueConstraint(left.Constraints.GetDomain(leftCol))
        && HasNoValueConstraint(right.Constraints.GetDomain(rightCol));

    private static double EstimateSingleJoinPredicateSelectivity(
        EngineStatsState leftStats,
        EngineStatsState rightStats,
        JoinColPredicate pred,
        JoinKind actualKind,
        CardinalityModelOptions options)
    {
        leftStats.ColumnStats.TryGetValue(pred.LeftCol, out var lInfo);
        rightStats.ColumnStats.TryGetValue(pred.RightCol, out var rInfo);

        if (pred.Operator == ComparisonOperator.Equal
            && lInfo is not null
            && rInfo is not null
            && ComparesConvertedKeysByDistinct(leftStats, pred.LeftCol, rightStats, pred.RightCol, options.Estimator))
        {
            var comparedDistinct = Math.Max(1.0, Math.Max(
                ComparedDistinct(leftStats, lInfo, options.Estimator),
                ComparedDistinct(rightStats, rInfo, options.Estimator)));
            var comparedRows = pred.IsNullSafeEqual
                ? 1.0
                : Math.Max(0.0, 1.0 - lInfo.NullFraction) * Math.Max(0.0, 1.0 - rInfo.NullFraction);
            return CardinalityConstants.ClampSelectivity(comparedRows / comparedDistinct);
        }

        if (LegacyKeyDensitySelectivity(leftStats, rightStats, pred, actualKind, options) is { } densitySelectivity)
        {
            return CardinalityConstants.ClampSelectivity(densitySelectivity);
        }

        if (LegacyHistogramWalkSelectivity(leftStats, rightStats, pred, actualKind, options) is { } walkSelectivity)
        {
            return CardinalityConstants.ClampSelectivity(walkSelectivity);
        }

        if (TryEstimateRangeJoinSelectivity(leftStats, rightStats, pred, HistogramJoinKind.Inner, true, actualKind, options, out var rangeSel))
        {
            var dimensionSelectivity = AdjustForOverPopulatedDimension(leftStats, rightStats, pred, actualKind, rangeSel, options);
            var redundantSelectivity = rangeSel * RedundantFilterFactor(leftStats, rightStats, pred, actualKind, options);
            return CardinalityConstants.ClampSelectivity(Math.Max(dimensionSelectivity, redundantSelectivity));
        }

        var leftNullFactor = pred.IsNullSafeEqual ? 1.0 : Math.Max(0.0, 1.0 - (lInfo?.NullFraction ?? 0.0));
        var rightNullFactor = pred.IsNullSafeEqual ? 1.0 : Math.Max(0.0, 1.0 - (rInfo?.NullFraction ?? 0.0));
        var nonNullFactor = leftNullFactor * rightNullFactor;

        if (pred.Operator != ComparisonOperator.Equal)
        {
            if (pred.Operator == ComparisonOperator.NotEqual)
            {
                var eqSel = EstimateSingleJoinPredicateSelectivity(
                    leftStats,
                    rightStats,
                    pred with { Operator = ComparisonOperator.Equal },
                    actualKind,
                    options);
                return CardinalityConstants.ClampSelectivity(nonNullFactor - eqSel);
            }

            return CardinalityConstants.ClampSelectivity(CardinalityConstants.SelectivityGreaterThan * nonNullFactor);
        }

        if (lInfo?.LeadingStats is { HistogramSteps.Count: > 0 }
            && rInfo?.LeadingStats is { HistogramSteps.Count: > 0 })
        {
            if (options.Estimator == CardinalityEstimator.Legacy
                && actualKind is JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.LeftAntiSemi or JoinKind.RightAntiSemi)
            {
                return CardinalityConstants.SelectivityEqual;
            }

            using var alignedOrder = HistogramEvaluator.UseStringOrder(ColumnType(lInfo));
            var alignedSel = EngineJoinHistogramAligner.EstimateEquiJoinSelectivity(
                new JoinSideStats(lInfo, leftStats.BaseRowCount, Math.Max(1.0, leftStats.RowCount)),
                new JoinOtherSideStats(rInfo, rightStats.BaseRowCount, Math.Max(1.0, rightStats.RowCount)),
                options,
                pred.IsNullSafeEqual);
            return CardinalityConstants.ClampSelectivity(alignedSel);
        }

        if (lInfo is null || rInfo is null)
        {
            var minCard = Math.Max(1.0, Math.Min(Math.Max(1.0, leftStats.RowCount), Math.Max(1.0, rightStats.RowCount)));
            return CardinalityConstants.ClampSelectivity((1.0 / minCard) * nonNullFactor);
        }

        var maxDistinct = Math.Max(1.0, Math.Max(lInfo.DistinctCount, rInfo.DistinctCount));
        return CardinalityConstants.ClampSelectivity((1.0 / maxDistinct) * nonNullFactor);
    }
}
