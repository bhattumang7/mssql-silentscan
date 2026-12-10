using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

public sealed record EngineGroupExpr(RelOp Op, EquatableList<int> ChildGroupIds);

public sealed record EngineWinner(PhysicalPlanNode? Plan, double CostBound, bool IsComplete);

public sealed class EngineGroup
{
    private readonly HashSet<EngineGroupExpr> _exprSet = [];

    public EngineGroup(
        int groupId,
        LogicalProperties properties,
        int tableCount,
        double baseRows,
        double estimatedRows,
        int averageRowBytes,
        CatalogTable? singleTable)
    {
        GroupId = groupId;
        Properties = properties;
        TableCount = tableCount;
        BaseRows = baseRows;
        EstimatedRows = estimatedRows;
        AverageRowBytes = averageRowBytes;
        SingleTable = singleTable;
    }

    public int GroupId { get; }

    public LogicalProperties Properties { get; }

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

    public EngineMemo(ColRefTable colRefs)
    {
        ColRefs = colRefs;
    }

    public ColRefTable ColRefs { get; }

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

        var estRows = EstimateJoinRows(left, right, join, ceOptions);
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
            props);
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
        var selectivity = child.SingleTable is { } tbl
            ? EngineCardinalityBridge.EstimateSelectivity(tbl, sel.Predicate, ColRefs, ceOptions)
            : CardinalityConstants.SelectivityEqual;
        var estRows = CardinalityConstants.ApplyRowFloor(child.EstimatedRows * selectivity, ceOptions.DisableOneRowFloor);

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, child.SingleTable, props);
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
        var rows = GroupByAndTopCardinalityEstimator.EstimateTableSource(get.Table, get.TvfKind, ceOptions);
        var avgBytes = EngineCardinalityBridge.EstimateRowBytes(get.Table, get.OutputCols, ColRefs);
        var group = CreateGroup(1, rows, rows, avgBytes, get.Table, props);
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
        var group = CreateGroup(0, Math.Max(1.0, rows), rows, Math.Max(11, c.OutputCols.Count * 8), null, props);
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
        var group = CreateGroup(child.TableCount, child.BaseRows, child.EstimatedRows, avgBytes, child.SingleTable, props);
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

        double estRows;
        if (gb.GroupByCols.Count == 0 && !gb.HasGroupingSets)
        {
            estRows = 1.0;
        }
        else if (child.SingleTable is { } table)
        {
            var colNames = gb.GroupByCols.Select(c => ColRefs.Get(c).BaseColumnName ?? ColRefs.Get(c).DebugName).ToList();
            estRows = GroupByAndTopCardinalityEstimator.EstimateGroupBy(table, colNames, child.BaseRows, child.EstimatedRows, ceOptions);
        }
        else
        {
            estRows = CardinalityConstants.ApplyRowFloor(
                GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(child.EstimatedRows, gb.GroupByCols.Count),
                ceOptions.DisableOneRowFloor);
        }

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, null, props);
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
        var group = CreateGroup(child.TableCount, child.BaseRows, child.EstimatedRows, child.AverageRowBytes, child.SingleTable, child.Properties);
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
        var props = LogicalPropertyDeriver.DeriveSequenceProject(child.Properties, ColRefSet.From(seq.OutputCols));
        var group = CreateGroup(child.TableCount, child.BaseRows, child.EstimatedRows, child.AverageRowBytes + 8, child.SingleTable, props);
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
        var props = LogicalPropertyDeriver.DeriveTop(child.Properties, top.ConstantCount, top.WithTies);
        var estRows = GroupByAndTopCardinalityEstimator.EstimateTop(
            child.EstimatedRows, top.ConstantCount, top.Percent, top.Offset, top.IsVariable, ceOptions);
        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, child.SingleTable, props);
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
        var estRows = CardinalityConstants.ApplyRowFloor(left.EstimatedRows + right.EstimatedRows, ceOptions.DisableOneRowFloor);
        var group = CreateGroup(left.TableCount + right.TableCount, estRows, estRows, Math.Max(left.AverageRowBytes, right.AverageRowBytes), null, props);
        group.TryAddExpression(expr);
        _exprToGroup[expr] = group.GroupId;
        return group.GroupId;
    }

    private double EstimateJoinRows(EngineGroup left, EngineGroup right, RelJoin join, CardinalityModelOptions ceOptions)
    {
        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, ColRefs);
        var leftTable = left.SingleTable ?? (left.Properties.Tables.Count > 0 ? left.Properties.Tables[0] : null);
        var rightTable = right.SingleTable ?? (right.Properties.Tables.Count > 0 ? right.Properties.Tables[0] : null);

        if (leftTable is not null && rightTable is not null && joinPreds.Count > 0)
        {
            return JoinCardinalityEstimator.EstimateRows(
                new JoinInput(leftTable, left.BaseRows, left.EstimatedRows),
                new JoinInput(rightTable, right.BaseRows, right.EstimatedRows),
                joinPreds,
                join.Kind,
                ceOptions);
        }

        if (joinPreds.Count == 0)
        {
            var raw = join.Kind switch
            {
                JoinKind.LeftOuter => Math.Max(left.EstimatedRows, left.EstimatedRows * right.EstimatedRows),
                JoinKind.RightOuter => Math.Max(right.EstimatedRows, left.EstimatedRows * right.EstimatedRows),
                JoinKind.FullOuter => Math.Max(Math.Max(left.EstimatedRows, right.EstimatedRows), left.EstimatedRows * right.EstimatedRows),
                JoinKind.LeftSemi or JoinKind.LeftAntiSemi => left.EstimatedRows * 0.5,
                _ => left.EstimatedRows * right.EstimatedRows,
            };
            return CardinalityConstants.ApplyRowFloor(raw, ceOptions.DisableOneRowFloor);
        }

        var minCard = Math.Max(1.0, Math.Min(left.EstimatedRows, right.EstimatedRows));
        var fallback = join.Kind switch
        {
            JoinKind.LeftSemi => left.EstimatedRows * CardinalityConstants.SelectivityEqual,
            JoinKind.LeftAntiSemi => left.EstimatedRows * (1.0 - CardinalityConstants.SelectivityEqual),
            JoinKind.LeftOuter => Math.Max(left.EstimatedRows, (left.EstimatedRows * right.EstimatedRows) / minCard),
            JoinKind.RightOuter => Math.Max(right.EstimatedRows, (left.EstimatedRows * right.EstimatedRows) / minCard),
            JoinKind.FullOuter => Math.Max(Math.Max(left.EstimatedRows, right.EstimatedRows), (left.EstimatedRows * right.EstimatedRows) / minCard),
            _ => (left.EstimatedRows * right.EstimatedRows) / minCard,
        };
        return CardinalityConstants.ApplyRowFloor(fallback, ceOptions.DisableOneRowFloor);
    }

    private EngineGroup CreateGroup(
        int tableCount,
        double baseRows,
        double estimatedRows,
        int averageRowBytes,
        CatalogTable? singleTable,
        LogicalProperties properties)
    {
        var group = new EngineGroup(
            _groups.Count,
            properties,
            tableCount,
            baseRows,
            estimatedRows,
            averageRowBytes,
            singleTable);
        _groups.Add(group);
        return group;
    }
}
