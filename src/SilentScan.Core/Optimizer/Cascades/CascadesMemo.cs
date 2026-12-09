using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Core.Optimizer.Cascades;

public enum MemoExprKind
{
    Get,
    Select,
    Join,
    GroupBy,
    Sort,
    Top,
    UnionAll,
}

public sealed record MemoGroupExpr(
    MemoExprKind Kind,
    IReadOnlyList<int> ChildGroupIds,
    string StructuralKey,
    ILogicalOp LogicalOp);

public sealed class MemoGroup
{
    private readonly Dictionary<string, int> _exprKeys = new(StringComparer.Ordinal);

    public MemoGroup(
        int groupId,
        int tableCount,
        double baseRows,
        double estimatedRows,
        int averageRowBytes,
        CatalogTable? singleTable,
        IReadOnlySet<string> tableAliases)
    {
        GroupId = groupId;
        TableCount = tableCount;
        BaseRows = baseRows;
        EstimatedRows = estimatedRows;
        AverageRowBytes = averageRowBytes;
        SingleTable = singleTable;
        TableAliases = tableAliases;
    }

    public int GroupId { get; }

    public int TableCount { get; }

    public double BaseRows { get; }

    public double EstimatedRows { get; }

    public int AverageRowBytes { get; }

    public CatalogTable? SingleTable { get; }

    public IReadOnlySet<string> TableAliases { get; }

    public List<MemoGroupExpr> LogicalExpressions { get; } = [];

    public Dictionary<PhysicalProperties, PhysicalPlanNode> Winners { get; } = [];

    public bool ExploredFull { get; set; }

    public bool TryAddExpression(MemoGroupExpr expr)
    {
        if (_exprKeys.ContainsKey(expr.StructuralKey))
        {
            return false;
        }

        _exprKeys[expr.StructuralKey] = LogicalExpressions.Count;
        LogicalExpressions.Add(expr);
        return true;
    }
}

public sealed class CascadesMemo
{
    private readonly List<MemoGroup> _groups = [];

    private readonly Dictionary<string, int> _groupByKey = new(StringComparer.Ordinal);

    public IReadOnlyList<MemoGroup> Groups => _groups;

    public MemoGroup GetGroup(int groupId) => _groups[groupId];

    public int InsertLogicalTree(ILogicalOp op, CardinalityModelOptions ceOptions)
    {
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(ceOptions);

        return op switch
        {
            LogGet get => InsertGet(get, ceOptions),
            LogSelect sel => InsertSelect(sel, ceOptions),
            LogJoin join => InsertJoin(join, ceOptions),
            LogGroupBy gb => InsertGroupBy(gb, ceOptions),
            LogSort sort => InsertSort(sort, ceOptions),
            LogTop top => InsertTop(top, ceOptions),
            LogUnionAll unionAll => InsertUnionAll(unionAll, ceOptions),
            _ => throw new ArgumentException($"Unsupported logical operator '{op.GetType().Name}'.", nameof(op)),
        };
    }

    public int CreateOrGetJoinGroup(
        int leftGroupId,
        int rightGroupId,
        LogJoin joinOp,
        CardinalityModelOptions ceOptions)
    {
        var key = $"Join({joinOp.Kind}:{leftGroupId},{rightGroupId})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        var left = _groups[leftGroupId];
        var right = _groups[rightGroupId];
        var estRows = EstimateJoinGroupRows(left, right, joinOp, ceOptions);
        var aliases = new HashSet<string>(left.TableAliases, StringComparer.OrdinalIgnoreCase);
        aliases.UnionWith(right.TableAliases);

        var group = CreateGroup(
            left.TableCount + right.TableCount,
            estRows,
            estRows,
            left.AverageRowBytes + right.AverageRowBytes,
            singleTable: null,
            aliases);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.Join, [leftGroupId, rightGroupId], key, joinOp));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private static double EstimateJoinGroupRows(
        MemoGroup left,
        MemoGroup right,
        LogJoin join,
        CardinalityModelOptions ceOptions)
    {
        if (left.SingleTable is { } lt && right.SingleTable is { } rt)
        {
            return JoinCardinalityEstimator.EstimateRows(
                new JoinInput(lt, left.BaseRows, left.EstimatedRows),
                new JoinInput(rt, right.BaseRows, right.EstimatedRows),
                join.Predicates,
                join.Kind,
                ceOptions);
        }

        var minCard = Math.Max(1.0, Math.Min(left.EstimatedRows, right.EstimatedRows));
        var raw = join.Predicates.Count == 0
            ? left.EstimatedRows * right.EstimatedRows
            : (left.EstimatedRows * right.EstimatedRows) / minCard;
        return CardinalityConstants.ApplyRowFloor(raw, ceOptions.DisableOneRowFloor);
    }

    public int AddJoinToExistingOrNewGroup(
        int leftGroupId,
        int rightGroupId,
        LogJoin joinOp,
        int targetGroupId)
    {
        var key = $"Join({joinOp.Kind}:{leftGroupId},{rightGroupId})";
        var expr = new MemoGroupExpr(MemoExprKind.Join, [leftGroupId, rightGroupId], key, joinOp);
        _groups[targetGroupId].TryAddExpression(expr);
        return targetGroupId;
    }

    private int InsertGet(LogGet get, CardinalityModelOptions ceOptions)
    {
        var key = $"Get({get.Table.QualifiedName}:{get.Alias})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        var rows = GroupByAndTopCardinalityEstimator.EstimateTableSource(get.Table, get.TvfKind, ceOptions);
        var avgBytes = OperatorCostModel.EstimateAverageRowBytes(get.Table, get.RequiredColumns);
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { get.Alias };

        var group = CreateGroup(1, rows, rows, avgBytes, get.Table, aliases);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.Get, [], key, get));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private int InsertSelect(LogSelect sel, CardinalityModelOptions ceOptions)
    {
        var childId = InsertLogicalTree(sel.Child, ceOptions);
        var child = _groups[childId];
        var key = $"Select({childId}:{sel.Predicate.GetHashCode()})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        double estRows;
        if (child.SingleTable is { } table)
        {
            var selFactor = FilterCardinalityEstimator.EstimateSelectivity(table, sel.Predicate, ceOptions);
            estRows = CardinalityConstants.ApplyRowFloor(child.EstimatedRows * selFactor, ceOptions.DisableOneRowFloor);
        }
        else
        {
            estRows = CardinalityConstants.ApplyRowFloor(child.EstimatedRows * CardinalityConstants.SelectivityUnknown, ceOptions.DisableOneRowFloor);
        }

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, child.SingleTable, child.TableAliases);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.Select, [childId], key, sel));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private int InsertJoin(LogJoin join, CardinalityModelOptions ceOptions)
    {
        var leftId = InsertLogicalTree(join.Left, ceOptions);
        var rightId = InsertLogicalTree(join.Right, ceOptions);
        return CreateOrGetJoinGroup(leftId, rightId, join, ceOptions);
    }

    private int InsertGroupBy(LogGroupBy gb, CardinalityModelOptions ceOptions)
    {
        var childId = InsertLogicalTree(gb.Child, ceOptions);
        var child = _groups[childId];
        var colKey = string.Join(",", gb.GroupByColumns);
        var key = $"GroupBy({childId}:{colKey}:{gb.HasAggregateExpressions})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        double estRows;
        if (gb.GroupByColumns.Count == 0)
        {
            estRows = 1.0;
        }
        else if (child.SingleTable is { } table)
        {
            estRows = GroupByAndTopCardinalityEstimator.EstimateGroupBy(
                table, gb.GroupByColumns, child.BaseRows, child.EstimatedRows, ceOptions);
        }
        else
        {
            var guessed = GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(child.EstimatedRows, gb.GroupByColumns.Count);
            estRows = CardinalityConstants.ApplyRowFloor(guessed, ceOptions.DisableOneRowFloor);
        }

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, null, child.TableAliases);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.GroupBy, [childId], key, gb));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private int InsertSort(LogSort sort, CardinalityModelOptions ceOptions)
    {
        var childId = InsertLogicalTree(sort.Child, ceOptions);
        var child = _groups[childId];
        var orderKey = string.Join(",", sort.OrderBy.Select(o => $"{o.ColumnName}:{(o.Descending ? "D" : "A")}"));
        var key = $"Sort({childId}:{orderKey})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        var group = CreateGroup(child.TableCount, child.BaseRows, child.EstimatedRows, child.AverageRowBytes, child.SingleTable, child.TableAliases);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.Sort, [childId], key, sort));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private int InsertTop(LogTop top, CardinalityModelOptions ceOptions)
    {
        var childId = InsertLogicalTree(top.Child, ceOptions);
        var child = _groups[childId];
        var key = $"Top({childId}:{top.ConstantCount}:{top.Percent}:{top.Offset}:{top.IsVariable})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        var estRows = GroupByAndTopCardinalityEstimator.EstimateTop(
            child.EstimatedRows, top.ConstantCount, top.Percent, top.Offset, top.IsVariable, ceOptions);

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, child.SingleTable, child.TableAliases);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.Top, [childId], key, top));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private int InsertUnionAll(LogUnionAll unionAll, CardinalityModelOptions ceOptions)
    {
        var leftId = InsertLogicalTree(unionAll.Left, ceOptions);
        var rightId = InsertLogicalTree(unionAll.Right, ceOptions);
        var left = _groups[leftId];
        var right = _groups[rightId];

        var key = $"UnionAll({leftId},{rightId})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        var aliases = new HashSet<string>(left.TableAliases, StringComparer.OrdinalIgnoreCase);
        aliases.UnionWith(right.TableAliases);

        var group = CreateGroup(
            left.TableCount + right.TableCount,
            left.BaseRows + right.BaseRows,
            left.EstimatedRows + right.EstimatedRows,
            Math.Max(left.AverageRowBytes, right.AverageRowBytes),
            singleTable: null,
            aliases);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.UnionAll, [leftId, rightId], key, unionAll));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private MemoGroup CreateGroup(
        int tableCount,
        double baseRows,
        double estimatedRows,
        int averageRowBytes,
        CatalogTable? singleTable,
        IReadOnlySet<string> tableAliases)
    {
        var group = new MemoGroup(_groups.Count, tableCount, baseRows, estimatedRows, averageRowBytes, singleTable, tableAliases);
        _groups.Add(group);
        return group;
    }
}
