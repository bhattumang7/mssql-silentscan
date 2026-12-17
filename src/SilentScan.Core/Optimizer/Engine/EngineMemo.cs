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

    public EngineMemo(ColRefTable colRefs, DatabaseCatalog? catalog = null)
    {
        ColRefs = colRefs;
        Catalog = catalog;
    }

    public bool ExpandNAryJoins { get; init; } = true;

    public ColRefTable ColRefs { get; }

    public DatabaseCatalog? Catalog { get; }

    public IReadOnlyList<EngineGroup> Groups => _groups;

    public EngineGroup GetGroup(int groupId) => _groups[groupId];

    public bool MarkRuleFired(int groupId, EngineGroupExpr expr, int ruleId, EngineStages stage) =>
        _firedRules.Add((groupId, expr, ruleId, stage));

    public int InsertRelOp(RelOp op, CardinalityModelOptions ceOptions)
    {
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(ceOptions);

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

    public int CreateOrGetJoinGroup(int leftId, int rightId, RelJoin join, CardinalityModelOptions ceOptions)
    {
        var expr = new EngineGroupExpr(join, EquatableList.Of(leftId, rightId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var left = _groups[leftId];
        var right = _groups[rightId];
        var props = LogicalPropertyDeriver.DeriveJoin(
            left.Properties, right.Properties, join.Kind, join.Predicates, join.ResidualPredicate, join.IsApply);

        var (leftStats, rightStats) = ApplyImpliedRanges(left, right, join, ceOptions);
        var (estRows, outStats) = JoinCeCalculator.EstimateJoin(leftStats, rightStats, join, ColRefs, ceOptions, left.Properties, right.Properties);
        var avgBytes = join.Kind switch
        {
            JoinKind.LeftSemi or JoinKind.LeftAntiSemi => left.AverageRowBytes,
            JoinKind.RightSemi or JoinKind.RightAntiSemi => right.AverageRowBytes,
            _ => left.AverageRowBytes + right.AverageRowBytes,
        };

        var group = CreateGroup(
            left.TableCount + right.TableCount,
            Math.Max(1.0, estRows),
            estRows,
            avgBytes,
            singleTable: null,
            props,
            outStats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private (EngineStatsState Left, EngineStatsState Right) ApplyImpliedRanges(
        EngineGroup left,
        EngineGroup right,
        RelJoin join,
        CardinalityModelOptions ceOptions)
    {
        if (join.IsApply || ceOptions.Estimator != CardinalityEstimator.New || join.Kind == JoinKind.FullOuter)
        {
            return (left.Stats, right.Stats);
        }

        var pushRight = join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.LeftAntiSemi;
        var pushLeft = join.Kind is JoinKind.Inner or JoinKind.RightOuter or JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.RightAntiSemi;

        var leftStats = left.Stats;
        var rightStats = right.Stats;
        foreach (var pred in join.Predicates)
        {
            if (pred.Operator != ComparisonOperator.Equal || pred.IsNullSafeEqual)
            {
                continue;
            }

            var leftImplied = pushRight ? ImpliedRangeConjuncts(leftStats, pred.LeftCol, rightStats, pred.RightCol) : [];
            if (leftImplied.Count != 0)
            {
                rightStats = TryFilterSelectGroup(right, rightStats, leftImplied, ceOptions) ?? rightStats;
            }

            var rightImplied = pushLeft ? ImpliedRangeConjuncts(rightStats, pred.RightCol, leftStats, pred.LeftCol) : [];
            if (rightImplied.Count != 0)
            {
                leftStats = TryFilterSelectGroup(left, leftStats, rightImplied, ceOptions) ?? leftStats;
            }
        }

        return (leftStats, rightStats);
    }

    private List<ScalarOp> ImpliedRangeConjuncts(EngineStatsState source, ColRefId sourceCol, EngineStatsState target, ColRefId targetCol)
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
        if (!TryImpliedConstantFactory(sourceType, targetType, out var makeConstant))
        {
            throw new UnmodeledEstimateException("A constant or range filter on one join column is implied on the other side's input, which is not modelled for these column types.");
        }

        if (pushLow && makeConstant(sourceLow) is { } low)
        {
            result.Add(new ScaComp(sourceLow.IsInclusive ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan, new ScaColRef(targetCol), low));
        }
        else if (pushLow)
        {
            throw new UnmodeledEstimateException("A constant or range filter on one join column is implied on the other side's input, which is not modelled for this bound.");
        }

        if (pushHigh && makeConstant(sourceHigh) is { } high)
        {
            result.Add(new ScaComp(sourceHigh.IsInclusive ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan, new ScaColRef(targetCol), high));
        }
        else if (pushHigh)
        {
            throw new UnmodeledEstimateException("A constant or range filter on one join column is implied on the other side's input, which is not modelled for this bound.");
        }

        return result;
    }

    private static bool TryImpliedConstantFactory(SqlType? sourceType, SqlType? targetType, out Func<ConstraintBound, ScaConst?> factory)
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
            stats = anti.Stats;
            return true;
        }

        var rest = remaining.Count == 1 ? remaining[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(remaining));
        (rows, stats) = SingleTableCeCalculator.EstimateSelect(anti.Stats, rest, ColRefs, ceOptions, anti.Properties.EquivalenceClasses);
        return true;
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
                    child.Stats, gb.GroupByCols, gb.HasGroupingSets, ceOptions, gb.GroupingSets);
                singleTable = null;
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
                outStats = child.Stats;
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
        var group = CreateGroup(child.TableCount, child.BaseRows, child.EstimatedRows, avgBytes, child.SingleTable, props, child.Stats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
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
        if (ExpandNAryJoins && NAryJoinExpansion.TryExpand(this, join, ceOptions, out var expandedGroupId))
        {
            return expandedGroupId;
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
            child.Stats, gb.GroupByCols, gb.HasGroupingSets, ceOptions, gb.GroupingSets);

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, null, props, outStats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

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
