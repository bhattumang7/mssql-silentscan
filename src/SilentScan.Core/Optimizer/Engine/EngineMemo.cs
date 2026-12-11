using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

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
        int tableCount,
        double baseRows,
        double estimatedRows,
        int averageRowBytes,
        CatalogTable? singleTable)
    {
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

    public Dictionary<(RequiredProperties Required, EngineStage Stage), EngineWinner> Winners { get; } = [];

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
    private readonly HashSet<(int GroupId, EngineGroupExpr Expr, int RuleId, EngineStage Stage)> _firedRules = [];

    public EngineMemo(ColRefTable colRefs, DatabaseCatalog? catalog = null)
    {
        ColRefs = colRefs;
        Catalog = catalog;
    }

    public ColRefTable ColRefs { get; }

    public DatabaseCatalog? Catalog { get; }

    public IReadOnlyList<EngineGroup> Groups => _groups;

    public EngineGroup GetGroup(int groupId) => _groups[groupId];

    public bool MarkRuleFired(int groupId, EngineGroupExpr expr, int ruleId, EngineStage stage) =>
        _firedRules.Add((groupId, expr, ruleId, stage));

    public int InsertRelOp(RelOp op, CardinalityModelOptions ceOptions)
    {
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(ceOptions);

        return op switch
        {
            RelGet get => InsertGet(get, ceOptions),
            RelConstTableGet c => InsertConstTableGet(c),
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

        var (estRows, outStats) = JoinCeCalculator.EstimateJoin(left.Stats, right.Stats, join, ColRefs, ceOptions);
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

    public int CreateOrGetSelectGroup(int childId, RelSelect sel, CardinalityModelOptions ceOptions)
    {
        var expr = new EngineGroupExpr(sel, EquatableList.Of(childId));
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var child = _groups[childId];
        var props = LogicalPropertyDeriver.DeriveSelect(child.Properties, sel.Predicate);
        var (estRows, outStats) = SingleTableCeCalculator.EstimateSelect(
            child.Stats, sel.Predicate, ColRefs, ceOptions, child.Properties.EquivalenceClasses);

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, child.SingleTable, props, outStats);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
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
                    child.Stats, gb.GroupByCols, gb.HasGroupingSets, ceOptions);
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

    private int InsertConstTableGet(RelConstTableGet c)
    {
        var expr = new EngineGroupExpr(c, EquatableList<int>.Empty);
        if (_exprToGroup.TryGetValue(expr, out var existingId))
        {
            return existingId;
        }

        var props = LogicalPropertyDeriver.DeriveConstTableGet(c.RowCount, ColRefSet.From(c.OutputCols));
        var rows = Math.Max(0.0, c.RowCount);
        var stats = EngineStatsState.Empty(rows);
        var group = CreateGroup(0, Math.Max(1.0, rows), rows, Math.Max(11, c.OutputCols.Count * 8), null, props, stats);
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

    private int InsertJoin(RelJoin join, CardinalityModelOptions ceOptions)
    {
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
            child.Properties, ColRefSet.From(gb.GroupByCols), ColRefSet.From(gb.OutputCols), gb.HasGroupingSets);

        var (estRows, outStats) = GroupByAndSetOpCeCalculator.EstimateGroupBy(
            child.Stats, gb.GroupByCols, gb.HasGroupingSets, ceOptions);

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
            tableCount,
            baseRows,
            estimatedRows,
            averageRowBytes,
            singleTable);
        _groups.Add(group);
        return group;
    }
}
