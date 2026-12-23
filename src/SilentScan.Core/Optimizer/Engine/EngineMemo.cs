using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine;

public readonly record struct GroupSize(int TableCount, double BaseRows, double EstimatedRows, int AverageRowBytes);

public sealed record EngineGroupExpr(RelOp Op, EquatableList<int> ChildGroupIds);

public sealed record EngineWinner(
    PhysicalPlanNode? Plan,
    double CostBound,
    bool IsComplete,
    EquatableList<ColRefSortKey>? DeliveredOrder = null,
    ColRefSet? EqualityBound = null);

public sealed class EngineGroup
{
    private readonly HashSet<EngineGroupExpr> _exprSet = [];

    public EngineGroup(
        int groupId,
        LogicalProperties properties,
        EngineStatsState stats,
        GroupSize size,
        CatalogTable? singleTable)
    {
        var (tableCount, baseRows, estimatedRows, averageRowBytes) = size;

        GroupId = groupId;
        Properties = properties;
        Stats = stats;
        TableCount = tableCount;
        BaseRows = baseRows;
        EstimatedRows = estimatedRows;
        AverageRowBytes = averageRowBytes;
        SingleTable = singleTable;
    }

    public int GroupId { get; }

    public LogicalProperties Properties { get; }

    public EngineStatsState Stats { get; }

    public int TableCount { get; }

    public double BaseRows { get; }

    public double EstimatedRows { get; }

    public int AverageRowBytes { get; }

    public CatalogTable? SingleTable { get; }

    public List<EngineGroupExpr> Expressions { get; } = [];

    public Dictionary<(RequiredProperties Required, EngineStages Stage), EngineWinner> Winners { get; } = [];

    public bool TryAddExpression(EngineGroupExpr expr)
    {
        if (!_exprSet.Add(expr))
        {
            return false;
        }

        Expressions.Add(expr);
        return true;
    }
}

public sealed class EngineMemo
{
    private readonly List<EngineGroup> _groups = [];
    private readonly Dictionary<EngineGroupExpr, int> _exprToGroup = [];
    private readonly HashSet<(int GroupId, EngineGroupExpr Expr, int RuleId, EngineStages Stage)> _firedRules = [];
    private readonly HashSet<EngineGroupExpr> _fromAggregateJoin = [];

    public EngineMemo(ColRefTable colRefs, DatabaseCatalog? catalog = null)
    {
        ColRefs = colRefs;
        Catalog = catalog;
    }

    public bool ExpandNAryJoins { get; init; } = true;

    internal WorktableRowLimit RowLimit { get; set; } = new(robustPlan: false);

    internal Rules.UnionHintForms UnionForms { get; set; } = Rules.UnionHintForms.All;

    internal bool UnionFormForced { get; set; }

    internal JoinRuleGroups JoinRulesOff { get; set; }

    public ColRefTable ColRefs { get; }

    public DatabaseCatalog? Catalog { get; }

    public IReadOnlyList<EngineGroup> Groups => _groups;

    public EngineGroup GetGroup(int groupId) => _groups[groupId];

    public bool MarkRuleFired(int groupId, EngineGroupExpr expr, int ruleId, EngineStages stage) =>
        _firedRules.Add((groupId, expr, ruleId, stage));

    public void MarkFromAggregateJoin(EngineGroupExpr expr) => _fromAggregateJoin.Add(expr);

    public bool IsFromAggregateJoin(EngineGroupExpr expr) => _fromAggregateJoin.Contains(expr);

    public int InsertRelOp(RelOp op, CardinalityModelOptions ceOptions)
    {
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(ceOptions);

        LoadStatistics(op);
        return op switch
        {
            RelGet get => InsertGet(get, ceOptions),
            RelConstTableGet c => InsertConstTableGet(c, ceOptions),
            RelSelect sel => InsertSelect(sel, ceOptions),
            RelProject proj => InsertProject(proj, ceOptions),
            RelJoin join => InsertJoin(join, ceOptions),
            RelGroupBy gb => InsertGroupBy(gb, ceOptions),
            RelSort sort => InsertSort(sort, ceOptions),
            RelSequenceProject seq => InsertSequenceProject(seq, ceOptions),
            RelTop top => InsertTop(top, ceOptions),
            RelUnionAll unionAll => InsertUnionAll(unionAll, ceOptions),
            RelSpool spool => InsertSpool(spool, ceOptions),
            RelRecRef recRef => InsertRecRef(recRef),
            _ => throw new ArgumentException($"Unsupported RelOp '{op.GetType().Name}'.", nameof(op)),
        };
    }

    internal void LoadStatistics(RelOp op)
    {
        switch (op)
        {
            case RelSelect select:
                ColRefs.LoadStatistics(ComparedColumns(select.Predicate));
                break;
            case RelJoin join:
                ColRefs.LoadStatistics(join.Predicates.SelectMany(predicate => new[] { predicate.LeftCol, predicate.RightCol }));
                if (join.ResidualPredicate is { } residual)
                {
                    ColRefs.LoadStatistics(ComparedColumns(residual));
                }

                break;
            case RelGroupBy groupBy:
                ColRefs.LoadStatistics(groupBy.GroupByCols);
                break;
        }
    }

    private static IEnumerable<ColRefId> ComparedColumns(ScalarOp predicate)
    {
        IEnumerable<ScalarOp> operands = predicate switch
        {
            ScaComp comparison => [comparison.Left, comparison.Right],
            ScaInList { IsNot: false } inList => [inList.Column],
            ScaBetween { IsNot: false } between => [between.Column],
            _ => [],
        };
        var nested = predicate is ScaLogical logical ? logical.Children.SelectMany(ComparedColumns) : [];
        return operands.OfType<ScaColRef>().Select(column => column.ColRef).Concat(nested);
    }

    public int CreateOrGetJoinGroup(int leftId, int rightId, RelJoin join, CardinalityModelOptions ceOptions)
    {
        var expr = new EngineGroupExpr(join, EquatableList.Of(leftId, rightId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var estimate = EstimateJoinGroup(_groups[leftId], _groups[rightId], join, ceOptions);
        return Register(expr, estimate, estimate.EstimatedRows);
    }

    internal EngineGroup EstimateJoinGroup(EngineGroup left, EngineGroup right, RelJoin join, CardinalityModelOptions ceOptions)
    {
        var props = LogicalPropertyDeriver.DeriveJoin(
            left.Properties, right.Properties, join.Kind, join.Predicates, join.ResidualPredicate, join.IsApply);

        var (leftStats, rightStats, estimated) = ApplyImpliedRanges(left, right, join, ceOptions);
        var (estRows, outStats) = JoinCeCalculator.EstimateJoin(leftStats, rightStats, estimated, ColRefs, ceOptions, left.Properties, right.Properties);
        var avgBytes = join.Kind switch
        {
            JoinKind.LeftSemi or JoinKind.LeftAntiSemi => left.AverageRowBytes,
            JoinKind.RightSemi or JoinKind.RightAntiSemi => right.AverageRowBytes,
            _ => left.AverageRowBytes + right.AverageRowBytes,
        };

        return new EngineGroup(
            -1,
            props,
            outStats,
            new GroupSize(left.TableCount + right.TableCount, Math.Max(1.0, estRows), estRows, avgBytes),
            singleTable: null);
    }

    internal int InsertStarJoin(RelOp op, int leftId, int rightId, EngineGroup estimate, double rows)
    {
        var expr = new EngineGroupExpr(op, EquatableList.Of(leftId, rightId));
        return _exprToGroup.TryGetValue(expr, out var existingId) ? existingId : Register(expr, estimate, rows);
    }

    internal int InsertProbeFilter(RelProbeFilter filter, int childId, double rows)
    {
        var expr = new EngineGroupExpr(filter, EquatableList.Of(childId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var child = _groups[childId];
        var group = CreateGroup(child.TableCount, child.BaseRows, rows, child.AverageRowBytes, child.SingleTable, child.Properties, child.Stats.ScaleRows(rows));
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private int Register(EngineGroupExpr expr, EngineGroup estimate, double rows)
    {
        var group = CreateGroup(
            estimate.TableCount,
            Math.Max(1.0, rows),
            rows,
            estimate.AverageRowBytes,
            singleTable: null,
            estimate.Properties,
            rows == estimate.EstimatedRows ? estimate.Stats : estimate.Stats.ScaleRows(rows));
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    public double SemiJoinRows(int probeId, int buildId, RelJoin semiJoin, CardinalityModelOptions ceOptions)
    {
        ArgumentNullException.ThrowIfNull(semiJoin);
        ArgumentNullException.ThrowIfNull(ceOptions);

        var probe = _groups[probeId];
        var build = _groups[buildId];
        var (probeStats, buildStats, estimated) = ApplyImpliedRanges(probe, build, semiJoin, ceOptions);
        return JoinCeCalculator.EstimateJoin(probeStats, buildStats, estimated, ColRefs, ceOptions, probe.Properties, build.Properties).EstimatedRows;
    }

    private (EngineStatsState Left, EngineStatsState Right, RelJoin Join) ApplyImpliedRanges(
        EngineGroup left,
        EngineGroup right,
        RelJoin join,
        CardinalityModelOptions ceOptions)
    {
        if (join.IsApply || join.Kind == JoinKind.FullOuter)
        {
            return (left.Stats, right.Stats, join);
        }

        var pushRight = join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.LeftAntiSemi;
        var pushLeft = join.Kind is JoinKind.Inner or JoinKind.RightOuter or JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.RightAntiSemi;

        var leftStats = left.Stats;
        var rightStats = right.Stats;
        var intoLeft = new List<ScalarOp>();
        var intoRight = new List<ScalarOp>();
        var decided = new List<JoinColPredicate>();
        foreach (var pred in join.Predicates)
        {
            if (pred.Operator != ComparisonOperator.Equal || pred.IsNullSafeEqual)
            {
                continue;
            }

            using var stringOrder = HistogramEvaluator.UseStringOrder(ColRefs.Get(pred.LeftCol).Type);
            var leftImplied = pushRight ? ImpliedRangeConjuncts(leftStats, pred.LeftCol, rightStats, pred.RightCol, ceOptions.Estimator) : [];
            if (leftImplied.Count != 0)
            {
                intoRight.AddRange(leftImplied);
                rightStats = TryFilterSelectGroup(right, right.Stats, intoRight, ceOptions) ?? rightStats;
                if (leftImplied is [ScaComp { Operator: ComparisonOperator.Equal }])
                {
                    decided.Add(pred);
                }
            }

            var rightImplied = pushLeft ? ImpliedRangeConjuncts(rightStats, pred.RightCol, leftStats, pred.LeftCol, ceOptions.Estimator) : [];
            if (rightImplied.Count != 0)
            {
                intoLeft.AddRange(rightImplied);
                leftStats = TryFilterSelectGroup(left, left.Stats, intoLeft, ceOptions) ?? leftStats;
                if (rightImplied is [ScaComp { Operator: ComparisonOperator.Equal }])
                {
                    decided.Add(pred);
                }
            }
        }

        return decided.Count == 0
            ? (leftStats, rightStats, join)
            : (leftStats, rightStats, join with { Predicates = EquatableList.From(join.Predicates.Where(p => !decided.Contains(p))) });
    }

    private List<ScalarOp> ImpliedRangeConjuncts(
        EngineStatsState source,
        ColRefId sourceCol,
        EngineStatsState target,
        ColRefId targetCol,
        CardinalityEstimator estimator)
    {
        var result = new List<ScalarOp>();
        var domain = source.Constraints.GetDomain(sourceCol);
        var targetDomain = target.Constraints.GetDomain(targetCol);
        if (domain.Intervals.Count == 0
            || targetDomain.Intervals.Count != 1
            || !target.IsFilteredLeaf)
        {
            return result;
        }

        var sourceLow = domain.Intervals[0].Low;
        var sourceHigh = domain.Intervals[^1].High;
        var targetBounds = targetDomain.Intervals[0];
        var pushLow = !sourceLow.IsNegativeInfinity && IsTighterLow(sourceLow, targetBounds.Low);
        var pushHigh = !sourceHigh.IsPositiveInfinity && IsTighterHigh(sourceHigh, targetBounds.High);
        if (!pushLow && !pushHigh)
        {
            return result;
        }

        var targetType = ColRefs.Get(targetCol).Type;
        var sourceType = ColRefs.Get(sourceCol).Type;
        if (targetType is { IsStringFamily: true } && ConstraintValueOrder.IsModelled(targetType))
        {
            return result;
        }

        if (ImpliedPointComparison(domain, sourceType, targetType, targetCol) is { } point)
        {
            result.Add(point);
            return result;
        }

        if (!TryImpliedConstantFactory(sourceType, targetType, estimator, out var makeConstant))
        {
            if (estimator == CardinalityEstimator.Legacy)
            {
                return result;
            }

            throw new UnmodeledEstimateException("A constant or range filter on one join column is implied on the other side's input, which is not modelled for these column types.");
        }

        if (pushLow && makeConstant(sourceLow) is { } low)
        {
            result.Add(new ScaComp(sourceLow.IsInclusive ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan, new ScaColRef(targetCol), low));
        }
        else if (pushLow && estimator != CardinalityEstimator.Legacy)
        {
            throw new UnmodeledEstimateException("A constant or range filter on one join column is implied on the other side's input, which is not modelled for this bound.");
        }

        if (pushHigh && makeConstant(sourceHigh) is { } high)
        {
            result.Add(new ScaComp(sourceHigh.IsInclusive ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan, new ScaColRef(targetCol), high));
        }
        else if (pushHigh && estimator != CardinalityEstimator.Legacy)
        {
            throw new UnmodeledEstimateException("A constant or range filter on one join column is implied on the other side's input, which is not modelled for this bound.");
        }

        return result;
    }

    private static ScaComp? ImpliedPointComparison(ConstraintDomain domain, SqlType? sourceType, SqlType? targetType, ColRefId targetCol)
    {
        if (domain.Intervals.Count != 1 || sourceType is null || targetType is null)
        {
            return null;
        }

        var low = domain.Intervals[0].Low;
        var high = domain.Intervals[0].High;
        if (low.IsNegativeInfinity || high.IsPositiveInfinity || !low.IsInclusive || !high.IsInclusive || low.CompareTo(high) != 0)
        {
            return null;
        }

        var column = new ScaColRef(targetCol);
        if (ImplicitJoinConversion.IsCharacter(targetType.Category))
        {
            if (ImplicitJoinConversion.IsCharacter(sourceType.Category))
            {
                if (sourceType.Category == targetType.Category || low.StringValue is not { } text)
                {
                    return null;
                }

                if (sourceType.IsUnicodeString && !targetType.IsUnicodeString)
                {
                    return ConvertedColumnEquals(column, new ScaConst(text, sourceType, false), sourceType);
                }

                return !sourceType.IsUnicodeString
                    && !targetType.IsUnicodeString
                    && Equals(sourceType.Collation, targetType.Collation)
                    && EngineSqlSortOrder.SortKeyIdOf(targetType.Collation) is not null
                        ? new ScaComp(ComparisonOperator.Equal, column, new ScaConst(text, targetType, false))
                        : null;
            }

            return ImpliedValue(low, sourceType, sourceType) is { } value
                ? ConvertedColumnEquals(column, value, sourceType)
                : null;
        }

        if (!ImplicitJoinConversion.ConvertedKeysShareHistogramOrder(sourceType, targetType)
            || sourceType == targetType
            || (IsIntegerCategory(sourceType.Category) && IsIntegerCategory(targetType.Category)))
        {
            return null;
        }

        return ImpliedValue(low, sourceType, targetType) is { } constant
            ? new ScaComp(ComparisonOperator.Equal, column, constant)
            : null;
    }

    private static ScaComp ConvertedColumnEquals(ScaColRef column, ScaConst constant, SqlType type) =>
        new(ComparisonOperator.Equal, new ScaConvert(column, type, IsImplicit: true) { MeasuredDensity = true }, constant);

    private static ScaConst? ImpliedValue(ConstraintBound bound, SqlType sourceType, SqlType targetType)
    {
        if (ImplicitJoinConversion.IsDateValued(targetType.Category))
        {
            var sourceTicks = bound.TemporalTicks ?? (bound.StringValue is { } sourceText ? TemporalConstant.TryCreate(sourceType, sourceText)?.Ticks : null);
            return bound.StringValue is { } text
                && TemporalConstant.TryCreate(targetType, text) is { } moment
                && moment.Ticks == sourceTicks
                    ? new ScaConst(moment.ToClrValue(targetType.Category), targetType, false)
                    : null;
        }

        if (bound.NumericValue is not { } number)
        {
            return null;
        }

        if (IsIntegerCategory(targetType.Category))
        {
            return TryIntegerConstant(bound, out var integer) ? integer : null;
        }

        return targetType.Category switch
        {
            SqlTypeCategory.Float or SqlTypeCategory.Real => new ScaConst((double)number, targetType, false),
            SqlTypeCategory.Decimal when decimal.Round(number, targetType.Scale ?? 0) == number => new ScaConst(number, targetType, false),
            SqlTypeCategory.Money or SqlTypeCategory.SmallMoney when decimal.Round(number, 4) == number => new ScaConst(number, targetType, false),
            _ => null,
        };
    }

    private static bool TryImpliedConstantFactory(
        SqlType? sourceType,
        SqlType? targetType,
        CardinalityEstimator estimator,
        out Func<ConstraintBound, ScaConst?> factory)
    {
        factory = static _ => null;
        if (sourceType is null || targetType is null)
        {
            return false;
        }

        if (IsIntegerCategory(sourceType.Category) && IsIntegerCategory(targetType.Category))
        {
            factory = static bound => TryIntegerConstant(bound, out var constant) ? constant : null;
            return true;
        }

        if (sourceType.Category == SqlTypeCategory.Decimal
            && targetType.Category == SqlTypeCategory.Decimal
            && sourceType.Precision == targetType.Precision
            && sourceType.Scale == targetType.Scale)
        {
            factory = bound => bound.NumericValue is { } numeric ? new ScaConst(numeric, targetType, false) : null;
            return true;
        }

        if (estimator == CardinalityEstimator.Legacy
            && sourceType.Category == targetType.Category
            && sourceType.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.Date
            && Equals(sourceType.Collation, targetType.Collation)
            && (sourceType.Category == SqlTypeCategory.Date || EngineSqlSortOrder.SortKeyIdOf(sourceType.Collation) is not null))
        {
            factory = bound => bound.StringValue is { } text
                && (targetType.Category == SqlTypeCategory.Date ? TemporalConstant.TryCreate(targetType, text)?.ToClrValue(targetType.Category) : text) is { } value
                    ? new ScaConst(value, targetType, false)
                    : null;
            return true;
        }

        return false;
    }

    private static bool IsIntegerCategory(SqlTypeCategory category) =>
        category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt;

    private static bool IsTighterLow(ConstraintBound source, ConstraintBound target)
    {
        var cmp = source.CompareTo(target);
        return cmp > 0 || (cmp == 0 && !source.IsInclusive && target.IsInclusive);
    }

    private static bool IsTighterHigh(ConstraintBound source, ConstraintBound target)
    {
        var cmp = source.CompareTo(target);
        return cmp < 0 || (cmp == 0 && !source.IsInclusive && target.IsInclusive);
    }

    private static bool TryIntegerConstant(ConstraintBound bound, out ScaConst constant)
    {
        constant = null!;
        if (bound.NumericValue is not { } numeric || numeric != decimal.Truncate(numeric) || numeric < int.MinValue || numeric > int.MaxValue)
        {
            return false;
        }

        constant = new ScaConst((int)numeric, new SqlType(SqlTypeCategory.Int), false);
        return true;
    }

    private EngineStatsState? TryFilterSelectGroup(EngineGroup group, EngineStatsState current, List<ScalarOp> implied, CardinalityModelOptions ceOptions)
    {
        if (group.Expressions.Count == 1
            && group.Expressions[0].Op is RelProject
            && group.Expressions[0].ChildGroupIds.Count == 1)
        {
            return TryFilterSelectGroup(_groups[group.Expressions[0].ChildGroupIds[0]], current, implied, ceOptions);
        }

        if (group.Expressions.Count == 1 && group.Expressions[0].Op is RelGet)
        {
            var implicitPredicate = implied.Count == 1 ? implied[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(implied));
            var (_, pushed) = SingleTableCeCalculator.EstimateSelect(
                current, implicitPredicate, ColRefs, ceOptions, group.Properties.EquivalenceClasses);
            return pushed;
        }

        if (group.Expressions.Count != 1 || group.Expressions[0].Op is not RelSelect select || group.Expressions[0].ChildGroupIds.Count != 1)
        {
            return null;
        }

        var child = _groups[group.Expressions[0].ChildGroupIds[0]];
        var conjuncts = new List<ScalarOp> { select.Predicate };
        conjuncts.AddRange(implied);
        var predicate = new ScaLogical(LogicalBoolOp.And, EquatableList.From(conjuncts));
        var (_, stats) = SingleTableCeCalculator.EstimateSelect(
            child.Stats, predicate, ColRefs, ceOptions, child.Properties.EquivalenceClasses);
        return stats;
    }

    public int CreateOrGetSelectGroup(int childId, RelSelect sel, CardinalityModelOptions ceOptions)
    {
        var expr = new EngineGroupExpr(sel, EquatableList.Of(childId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var child = _groups[childId];
        var props = LogicalPropertyDeriver.DeriveSelect(child.Properties, sel.Predicate);
        double estRows;
        EngineStatsState outStats;
        if (TryEstimateNullTestOverOuterJoin(child, sel.Predicate, ceOptions, out var antiRows, out var antiStats))
        {
            (estRows, outStats) = (antiRows, antiStats);
        }
        else
        {
            (estRows, outStats) = SingleTableCeCalculator.EstimateSelect(
                child.Stats, sel.Predicate, ColRefs, ceOptions, child.Properties.EquivalenceClasses);
        }

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, child.SingleTable, props, outStats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private bool TryEstimateNullTestOverOuterJoin(
        EngineGroup child,
        ScalarOp predicate,
        CardinalityModelOptions ceOptions,
        out double rows,
        out EngineStatsState stats)
    {
        rows = 0.0;
        stats = child.Stats;
        if (ceOptions.Estimator != CardinalityEstimator.New)
        {
            return false;
        }

        var joinExpr = child.Expressions.FirstOrDefault(e =>
            e.Op is RelJoin { Kind: JoinKind.LeftOuter or JoinKind.RightOuter, IsApply: false } && e.ChildGroupIds.Count == 2);
        if (joinExpr is null)
        {
            return false;
        }

        var join = (RelJoin)joinExpr.Op;
        var leftOuter = join.Kind == JoinKind.LeftOuter;
        var extended = _groups[leftOuter ? joinExpr.ChildGroupIds[1] : joinExpr.ChildGroupIds[0]];
        var extendedCols = extended.Properties.OutputCols;
        var nullTested = new List<ColRefId>();
        var remaining = new List<ScalarOp>();
        foreach (var conjunct in ScalarOp.FlattenConjuncts(predicate))
        {
            if (conjunct is ScaIsNull { IsNotNull: false, Child: ScaColRef colRef } && extendedCols.Contains(colRef.ColRef))
            {
                nullTested.Add(colRef.ColRef);
            }
            else
            {
                remaining.Add(conjunct);
            }
        }

        if (nullTested.Count == 0 || join.Predicates.Count == 0)
        {
            return false;
        }

        var anchored = nullTested.Any(c =>
            join.Predicates.Any(p => !p.IsNullSafeEqual && (leftOuter ? p.RightCol : p.LeftCol) == c)
            || (join.ResidualPredicate?.IsNullRejecting(c) ?? false));
        if (!anchored)
        {
            return false;
        }

        if (remaining.Any(r => r.UsedColRefs().Overlaps(extendedCols)))
        {
            throw new UnmodeledEstimateException("A filter beside a null test on an outer join's null-extended column also reads that side's columns, which is not modelled.");
        }

        var antiJoin = join with { Kind = leftOuter ? JoinKind.LeftAntiSemi : JoinKind.RightAntiSemi };
        var anti = _groups[CreateOrGetJoinGroup(joinExpr.ChildGroupIds[0], joinExpr.ChildGroupIds[1], antiJoin, ceOptions)];
        if (remaining.Count == 0)
        {
            rows = anti.EstimatedRows;
            stats = anti.Stats.WithFilteredOuterJoin(FilteredOuterJoinStats(child.Stats, rows, nullTested, ceOptions));
            return true;
        }

        var rest = remaining.Count == 1 ? remaining[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(remaining));
        (rows, stats) = SingleTableCeCalculator.EstimateSelect(anti.Stats, rest, ColRefs, ceOptions, anti.Properties.EquivalenceClasses);
        return true;
    }

    internal static EngineStatsState FilteredOuterJoinStats(
        EngineStatsState joined,
        double rows,
        List<ColRefId> nullTested,
        CardinalityModelOptions ceOptions)
    {
        var tested = ColRefSet.From(nullTested);
        var filtered = joined.ScaleRowsForFilter(rows, null, tested, ceOptions);
        var stats = filtered
            .WithColumns(filtered.ColumnStats.Values
                .Where(info => tested.Contains(info.ColRef))
                .Select(info => info with { DistinctCount = 1.0, NullFraction = 1.0, LeadingStats = null, AlignedHistogram = null })
                .ToList())
            .WithConstantColumns(tested);
        return stats.JoinShape is { } shape
            ? stats.WithJoinShape(shape with { Filtered = new FilteredJoin(joined, stats.RowCount, tested) })
            : stats;
    }

    public int InsertRelOpWithChild(RelOp op, int childGroupId, CardinalityModelOptions ceOptions)
    {
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(ceOptions);

        var expr = new EngineGroupExpr(op, EquatableList.Of(childGroupId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var child = _groups[childGroupId];
        LogicalProperties props;
        double estRows;
        EngineStatsState outStats;
        int avgBytes = child.AverageRowBytes;
        CatalogTable? singleTable = child.SingleTable;

        switch (op)
        {
            case RelGroupBy gb:
                props = LogicalPropertyDeriver.DeriveGroupBy(
                    child.Properties,
                    ColRefSet.From(gb.GroupByCols),
                    ColRefSet.From(gb.OutputCols),
                    gb.HasGroupingSets,
                    gb.AggInputCols is not null ? ColRefSet.From(gb.AggInputCols) : ColRefSet.Empty);
                (estRows, outStats) = GroupByAndSetOpCeCalculator.EstimateGroupBy(
                    child.Stats, gb.GroupByCols, gb.HasGroupingSets, ceOptions, gb.GroupingSets, IsGroupingKeyed(child, gb), gb.IsUnionDistinct);
                singleTable = null;
                avgBytes = GroupByRowBytes(gb) ?? avgBytes;
                break;

            case RelTop top:
                props = LogicalPropertyDeriver.DeriveTop(
                    child.Properties,
                    top.ConstantCount,
                    top.WithTies,
                    top.Percent,
                    top.IsNullTop,
                    top.IsNullOffset);
                (estRows, outStats) = GroupByAndSetOpCeCalculator.EstimateTop(child.Stats, top, ceOptions);
                break;

            case RelProject proj:
                props = LogicalPropertyDeriver.DeriveProject(
                    child.Properties,
                    ColRefSet.From(proj.OutputCols),
                    proj.Assignments.Select(a => (a.OutputCol, a.Expression)).ToList());
                estRows = child.EstimatedRows;
                outStats = ProjectedStats(child.Stats, proj, ceOptions);
                avgBytes = Math.Max(11, proj.OutputCols.Count * 8);
                break;

            default:
                props = child.Properties;
                estRows = child.EstimatedRows;
                outStats = child.Stats;
                break;
        }

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, avgBytes, singleTable, props, outStats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    public int InsertUnionAllGroup(RelUnionAll unionAll, int leftId, int rightId, CardinalityModelOptions ceOptions)
    {
        ArgumentNullException.ThrowIfNull(unionAll);
        ArgumentNullException.ThrowIfNull(ceOptions);

        var expr = new EngineGroupExpr(unionAll, EquatableList.Of(leftId, rightId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var left = _groups[leftId];
        var right = _groups[rightId];
        var props = LogicalPropertyDeriver.DeriveUnionAll(
            left.Properties,
            right.Properties,
            unionAll.ColumnMappings.Select(m => (m.OutputCol, m.LeftCol, m.RightCol)).ToList());
        var (estRows, outStats) = GroupByAndSetOpCeCalculator.EstimateUnionAll(left.Stats, right.Stats, unionAll.ColumnMappings, ceOptions);
        var group = CreateGroup(left.TableCount + right.TableCount, estRows, estRows, Math.Max(left.AverageRowBytes, right.AverageRowBytes), null, props, outStats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private int InsertGet(RelGet get, CardinalityModelOptions ceOptions)
    {
        var expr = new EngineGroupExpr(get, EquatableList<int>.Empty);
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var props = LogicalPropertyDeriver.Derive(get, ColRefs);
        var stats = EngineStatsState.FromTable(get.Table, get.ColumnBindings, ColRefs, Catalog, ceOptions);
        var rows = GroupByAndTopCardinalityEstimator.EstimateTableSource(get.Table, get.TvfKind, ceOptions);
        if (Math.Abs(rows - stats.RowCount) > 1e-6)
        {
            stats = stats.ScaleRows(rows);
        }

        var avgBytes = EngineCardinalityBridge.EstimateRowBytes(get.Table, get.OutputCols, ColRefs);
        var group = CreateGroup(1, rows, rows, avgBytes, get.Table, props, stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private int InsertConstTableGet(RelConstTableGet c, CardinalityModelOptions ceOptions)
    {
        var expr = new EngineGroupExpr(c, EquatableList<int>.Empty);
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var props = LogicalPropertyDeriver.DeriveConstTableGet(c.RowCount, ColRefSet.From(c.OutputCols));
        var rows = Math.Max(0.0, c.RowCount);
        var stats = EngineStatsState.Empty(rows);
        var group = CreateGroup(0, Math.Max(1.0, rows), CardinalityConstants.ApplyRowFloor(rows, ceOptions.DisableOneRowFloor), Math.Max(11, c.OutputCols.Count * 8), null, props, stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private int InsertSelect(RelSelect sel, CardinalityModelOptions ceOptions)
    {
        var childId = InsertRelOp(sel.Child, ceOptions);
        return CreateOrGetSelectGroup(childId, sel, ceOptions);
    }

    private int InsertProject(RelProject proj, CardinalityModelOptions ceOptions)
    {
        var childId = InsertRelOp(proj.Child, ceOptions);
        var expr = new EngineGroupExpr(proj, EquatableList.Of(childId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var child = _groups[childId];
        var props = LogicalPropertyDeriver.DeriveProject(
            child.Properties,
            ColRefSet.From(proj.OutputCols),
            proj.Assignments.Select(a => (a.OutputCol, a.Expression)).ToList());
        var avgBytes = Math.Max(11, proj.OutputCols.Count * 8);
        var group = CreateGroup(child.TableCount, child.BaseRows, child.EstimatedRows, avgBytes, child.SingleTable, props, ProjectedStats(child.Stats, proj, ceOptions));
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private static EngineStatsState ProjectedStats(EngineStatsState input, RelProject project, CardinalityModelOptions options)
    {
        var stats = input.WithConstantColumns(ColRefSet.From(project.Assignments
            .Where(static a => a.Expression is ScaConst { IsNull: true })
            .Select(static a => a.OutputCol)));
        if (options.Estimator != CardinalityEstimator.New)
        {
            return stats;
        }

        var values = new List<(ColRefId Column, ConstraintDomain Domain)>();
        foreach (var assignment in project.Assignments)
        {
            if (assignment.Expression is ScaConst { IsNull: false, Value: { } value })
            {
                values.Add((assignment.OutputCol, ConstraintDomain.FromEquals(value)));
            }
        }

        return stats.WithColumnDomains(values);
    }

    public int InsertPlannedAccess(Rules.RelPlannedAccess access, int sourceGroupId)
    {
        ArgumentNullException.ThrowIfNull(access);

        var expr = new EngineGroupExpr(access, EquatableList<int>.Empty);
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var source = _groups[sourceGroupId];
        var node = access.Plan.Node;
        var group = CreateGroup(source.TableCount, source.BaseRows, node.EstimatedRows, node.AverageRowBytes, source.SingleTable, source.Properties, source.Stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    public int InsertJoinIdx(Rules.RelJoinIdx join, int leftId, int rightId)
    {
        ArgumentNullException.ThrowIfNull(join);

        var expr = new EngineGroupExpr(join, EquatableList.Of(leftId, rightId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var left = _groups[leftId];
        var group = CreateGroup(left.TableCount, left.BaseRows, join.Rows, left.AverageRowBytes, left.SingleTable, left.Properties, left.Stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    public int InsertUnionArms(Rules.RelUnionArms union, IReadOnlyList<int> childIds, int sourceGroupId)
    {
        ArgumentNullException.ThrowIfNull(union);
        ArgumentNullException.ThrowIfNull(childIds);

        var expr = new EngineGroupExpr(union, EquatableList.From(childIds.ToList()));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var source = _groups[sourceGroupId];
        var rows = childIds.Sum(id => _groups[id].EstimatedRows);
        var properties = source.Properties with { OutputCols = ColRefSet.From(union.OutputCols), UniqueKeys = [] };
        var group = CreateGroup(source.TableCount, source.BaseRows, rows, source.AverageRowBytes, source.SingleTable, properties, source.Stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    public int InsertDistinct(RelGroupBy distinct, int childId, double rows, int sourceGroupId)
    {
        ArgumentNullException.ThrowIfNull(distinct);

        var expr = new EngineGroupExpr(distinct, EquatableList.Of(childId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var source = _groups[sourceGroupId];
        var properties = source.Properties with { OutputCols = ColRefSet.From(distinct.OutputCols) };
        var group = CreateGroup(source.TableCount, source.BaseRows, rows, source.AverageRowBytes, source.SingleTable, properties, source.Stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    public ColRefSet? ColumnsRequiredFrom(int groupId)
    {
        ColRefSet? required = null;
        foreach (var expression in _groups.SelectMany(static group => group.Expressions).Where(e => e.ChildGroupIds.Contains(groupId)))
        {
            if (expression.Op is not RelProject project)
            {
                return null;
            }

            var used = project.Assignments.Aggregate(
                ColRefSet.From(project.OutputCols),
                static (columns, assignment) => columns.Union(assignment.Expression.UsedColRefs()));
            required = (required ?? ColRefSet.Empty).Union(used.Intersect(_groups[groupId].Properties.OutputCols));
        }

        return required ?? _groups[groupId].Properties.OutputCols;
    }

    public ColRefSet NeededColumns(int groupId)
    {
        var parents = _groups
            .SelectMany(static group => group.Expressions.Select(expression => (Owner: group.GroupId, Expression: expression)))
            .SelectMany(static parent => parent.Expression.ChildGroupIds.Select(child => (Child: child, parent.Owner, parent.Expression)))
            .ToLookup(static edge => edge.Child, static edge => (edge.Owner, edge.Expression));
        return NeededColumns(groupId, parents, []);
    }

    private ColRefSet NeededColumns(int groupId, ILookup<int, (int Owner, EngineGroupExpr Expression)> parents, Dictionary<int, ColRefSet> known)
    {
        if (known.TryGetValue(groupId, out var found))
        {
            return found;
        }

        var output = _groups[groupId].Properties.OutputCols;
        known[groupId] = output;
        if (!parents[groupId].Any(parent => parent.Owner != groupId))
        {
            return output;
        }

        var needed = ColRefSet.Empty;
        foreach (var (owner, expression) in parents[groupId].Where(parent => parent.Owner != groupId))
        {
            var used = expression.Op switch
            {
                RelProject project => project.Assignments.Aggregate(
                    ColRefSet.From(project.OutputCols),
                    static (columns, assignment) => columns.Union(assignment.Expression.UsedColRefs())),
                RelJoin join => expression.ChildGroupIds.Aggregate(
                    WithJoinColumns(NeededColumns(owner, parents, known), join),
                    (columns, child) => columns.Union(_groups[child].Properties.OuterRefs)),
                RelGroupBy { Aggregates: { } aggregates } groupBy => aggregates.Aggregate(
                    ColRefSet.From(groupBy.GroupByCols),
                    static (columns, aggregate) => aggregate.Argument is { } argument ? columns.Union(argument.UsedColRefs()) : columns),
                RelSelect select => NeededColumns(owner, parents, known).Union(select.Predicate.UsedColRefs()),
                RelBitmapJoin bitmap => expression.ChildGroupIds.Aggregate(
                    WithJoinColumns(NeededColumns(owner, parents, known), bitmap.Join),
                    (columns, child) => columns.Union(_groups[child].Properties.OuterRefs)),
                RelProbeFilter probe => NeededColumns(owner, parents, known).Union(probe.Condition().UsedColRefs()),
                _ => output,
            };
            needed = needed.Union(used.Intersect(output));
        }

        known[groupId] = needed;
        return needed;
    }

    public static ColRefSet WithJoinColumns(ColRefSet columns, RelJoin join)
    {
        foreach (var predicate in join.Predicates)
        {
            columns = columns.Add(predicate.LeftCol).Add(predicate.RightCol);
        }

        return join.ResidualPredicate is null ? columns : columns.Union(join.ResidualPredicate.UsedColRefs());
    }

    public void AddJoinAlternative(int groupId, EngineGroupExpr expr)
    {
        if (_groups[groupId].TryAddExpression(expr))
        {
            _exprToGroup.TryAdd(expr, groupId);
        }
    }

    private int InsertJoin(RelJoin join, CardinalityModelOptions ceOptions)
    {
        if (JoinClusterSort.TrySort(this, join, ceOptions, out var sortedGroupId))
        {
            return sortedGroupId;
        }

        var leftId = InsertRelOp(join.Left, ceOptions);
        var rightId = InsertRelOp(join.Right, ceOptions);
        return CreateOrGetJoinGroup(leftId, rightId, join, ceOptions);
    }

    private int InsertGroupBy(RelGroupBy gb, CardinalityModelOptions ceOptions)
    {
        var childId = InsertRelOp(gb.Child, ceOptions);
        var expr = new EngineGroupExpr(gb, EquatableList.Of(childId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var child = _groups[childId];
        var props = LogicalPropertyDeriver.DeriveGroupBy(
            child.Properties,
            ColRefSet.From(gb.GroupByCols),
            ColRefSet.From(gb.OutputCols),
            gb.HasGroupingSets,
            gb.AggInputCols is not null ? ColRefSet.From(gb.AggInputCols) : ColRefSet.Empty);

        var (estRows, outStats) = GroupByAndSetOpCeCalculator.EstimateGroupBy(
            child.Stats, gb.GroupByCols, gb.HasGroupingSets, ceOptions, gb.GroupingSets, IsGroupingKeyed(child, gb), gb.IsUnionDistinct);

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, GroupByRowBytes(gb) ?? child.AverageRowBytes, null, props, outStats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private static bool IsGroupingKeyed(EngineGroup child, RelGroupBy gb) =>
        gb.GroupByCols.Count > 0 && child.Properties.HasUniqueKey(ColRefSet.From(gb.GroupByCols));

    private int InsertSort(RelSort sort, CardinalityModelOptions ceOptions)
    {
        var childId = InsertRelOp(sort.Child, ceOptions);
        var expr = new EngineGroupExpr(sort, EquatableList.Of(childId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var child = _groups[childId];
        var group = CreateGroup(child.TableCount, child.BaseRows, child.EstimatedRows, child.AverageRowBytes, child.SingleTable, child.Properties, child.Stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private int InsertSequenceProject(RelSequenceProject seq, CardinalityModelOptions ceOptions)
    {
        var childId = InsertRelOp(seq.Child, ceOptions);
        var expr = new EngineGroupExpr(seq, EquatableList.Of(childId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var child = _groups[childId];
        var props = LogicalPropertyDeriver.DeriveSequenceProject(
            child.Properties,
            ColRefSet.From(seq.OutputCols),
            seq.IsRowNumber);
        var group = CreateGroup(child.TableCount, child.BaseRows, child.EstimatedRows, child.AverageRowBytes + 8, child.SingleTable, props, child.Stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private int InsertTop(RelTop top, CardinalityModelOptions ceOptions)
    {
        var childId = InsertRelOp(top.Child, ceOptions);
        var expr = new EngineGroupExpr(top, EquatableList.Of(childId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var child = _groups[childId];
        var props = LogicalPropertyDeriver.DeriveTop(
            child.Properties,
            top.ConstantCount,
            top.WithTies,
            top.Percent,
            top.IsNullTop,
            top.IsNullOffset);
        var (estRows, outStats) = GroupByAndSetOpCeCalculator.EstimateTop(child.Stats, top, ceOptions);
        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, child.SingleTable, props, outStats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private int InsertUnionAll(RelUnionAll unionAll, CardinalityModelOptions ceOptions)
    {
        var leftId = InsertRelOp(unionAll.Left, ceOptions);
        var rightId = InsertRelOp(unionAll.Right, ceOptions);
        return InsertUnionAllGroup(unionAll, leftId, rightId, ceOptions);
    }

    private int InsertSpool(RelSpool spool, CardinalityModelOptions ceOptions)
    {
        var childId = InsertRelOp(spool.Child, ceOptions);
        var expr = new EngineGroupExpr(spool, EquatableList.Of(childId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var child = _groups[childId];
        var props = LogicalPropertyDeriver.DeriveSpool(child.Properties, ColRefSet.From(spool.OutputCols), spool.IsRecursive);
        var estRows = spool.IsRecursive
            ? Math.Max(1.0, child.EstimatedRows * 2.0)
            : child.EstimatedRows;
        var avgBytes = Math.Max(child.AverageRowBytes, Math.Max(11, spool.OutputCols.Count * 8));
        var group = CreateGroup(child.TableCount, Math.Max(1.0, estRows), estRows, avgBytes, null, props, child.Stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private int InsertRecRef(RelRecRef recRef)
    {
        var expr = new EngineGroupExpr(recRef, EquatableList<int>.Empty);
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var props = LogicalPropertyDeriver.Derive(recRef, ColRefs);
        var stats = EngineStatsState.Empty(10.0);
        var group = CreateGroup(0, 10.0, 10.0, Math.Max(11, recRef.OutputCols.Count * 8), null, props, stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private int? GroupByRowBytes(RelGroupBy groupBy)
    {
        if (groupBy.HasAggregateExpressions && groupBy.Aggregates is not { Count: > 0 })
        {
            return null;
        }

        IReadOnlyList<GroupByAggregate> aggregates = (IReadOnlyList<GroupByAggregate>?)groupBy.Aggregates ?? [];
        var columns = groupBy.GroupByCols
            .Select(ColRefs.RowColumn)
            .Concat(aggregates.Select(aggregate => (Type: aggregate.ResultType, AverageLength: (int?)null)))
            .ToList();
        return columns.Count == 0 || columns.Exists(column => column.Type is null) ? null : Optimizer.Costing.OperatorCostModel.RowBytes(columns);
    }

    private EngineGroup CreateGroup(
        int tableCount,
        double baseRows,
        double estimatedRows,
        int averageRowBytes,
        CatalogTable? singleTable,
        LogicalProperties properties,
        EngineStatsState stats)
    {
        var group = new EngineGroup(
            _groups.Count,
            properties,
            stats,
            new GroupSize(tableCount, baseRows, estimatedRows, averageRowBytes),
            singleTable);
        _groups.Add(group);
        return group;
    }
}
