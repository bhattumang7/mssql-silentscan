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
    SequenceProject,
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
        IReadOnlySet<string> tableAliases,
        IReadOnlyList<CatalogTable>? tables = null,
        IReadOnlyDictionary<string, CatalogTable>? tablesByAlias = null,
        IReadOnlyDictionary<CatalogTable, double>? perTableSurvivingRows = null)
    {
        GroupId = groupId;
        TableCount = tableCount;
        BaseRows = baseRows;
        EstimatedRows = estimatedRows;
        AverageRowBytes = averageRowBytes;
        SingleTable = singleTable;
        TableAliases = tableAliases;
        Tables = tables ?? (singleTable is not null ? [singleTable] : []);
        TablesByAlias = tablesByAlias ?? new Dictionary<string, CatalogTable>(StringComparer.OrdinalIgnoreCase);
        PerTableSurvivingRows = perTableSurvivingRows ?? (singleTable is not null
            ? new Dictionary<CatalogTable, double> { [singleTable] = estimatedRows }
            : new Dictionary<CatalogTable, double>());
    }

    public int GroupId { get; }

    public int TableCount { get; }

    public double BaseRows { get; }

    public double EstimatedRows { get; }

    public int AverageRowBytes { get; }

    public CatalogTable? SingleTable { get; }

    public IReadOnlySet<string> TableAliases { get; }

    public IReadOnlyList<CatalogTable> Tables { get; }

    public IReadOnlyDictionary<string, CatalogTable> TablesByAlias { get; }

    public IReadOnlyDictionary<CatalogTable, double> PerTableSurvivingRows { get; }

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
            LogSequenceProject seqProj => InsertSequenceProject(seqProj, ceOptions),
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
        var canonicalKey = BuildCanonicalJoinGroupKey(leftGroupId, rightGroupId, joinOp);
        var exprKey = $"Join({joinOp.Kind}:{leftGroupId},{rightGroupId}:{BuildJoinPredicatesKey(joinOp.Predicates)})";
        if (_groupByKey.TryGetValue(canonicalKey, out var existingId))
        {
            _groups[existingId].TryAddExpression(new MemoGroupExpr(MemoExprKind.Join, [leftGroupId, rightGroupId], exprKey, joinOp));
            return existingId;
        }

        var left = _groups[leftGroupId];
        var right = _groups[rightGroupId];
        var estRows = EstimateJoinGroupRows(left, right, joinOp, ceOptions);
        var aliases = new HashSet<string>(left.TableAliases, StringComparer.OrdinalIgnoreCase);
        aliases.UnionWith(right.TableAliases);
        var combinedTables = new List<CatalogTable>(left.Tables.Count + right.Tables.Count);
        combinedTables.AddRange(left.Tables);
        combinedTables.AddRange(right.Tables);
        var combinedByAlias = MergeTablesByAlias(left.TablesByAlias, right.TablesByAlias);

        var joinRowBytes = joinOp.Kind switch
        {
            JoinKind.LeftSemi or JoinKind.LeftAntiSemi => left.AverageRowBytes,
            JoinKind.RightSemi or JoinKind.RightAntiSemi => right.AverageRowBytes,
            _ => left.AverageRowBytes + right.AverageRowBytes,
        };

        var combinedSurviving = MergePerTableSurvivingRows(left.PerTableSurvivingRows, right.PerTableSurvivingRows);

        var group = CreateGroup(
            left.TableCount + right.TableCount,
            estRows,
            estRows,
            joinRowBytes,
            singleTable: null,
            aliases,
            combinedTables,
            combinedByAlias,
            combinedSurviving);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.Join, [leftGroupId, rightGroupId], exprKey, joinOp));
        _groupByKey[canonicalKey] = group.GroupId;
        return group.GroupId;
    }

    private static string BuildCanonicalJoinGroupKey(int leftGroupId, int rightGroupId, LogJoin joinOp)
    {
        var flags = $"{(joinOp.IsApply ? ":A" : "")}{(joinOp.IsNullAware ? ":N" : "")}";
        var residualKey = joinOp.ResidualPredicates is { Count: > 0 }
            ? $":R({string.Join("&", joinOp.ResidualPredicates.Select(BuildPredicateKey))})"
            : string.Empty;
        if (!joinOp.IsApply && !joinOp.IsNullAware && joinOp.Kind is JoinKind.Inner or JoinKind.FullOuter && leftGroupId > rightGroupId)
        {
            var flippedPreds = joinOp.Predicates
                .Select(p => new JoinPredicate(p.RightColumnName, p.LeftColumnName, FlipComparison(p.Operator), p.RightTableAlias, p.LeftTableAlias))
                .ToList();
            return $"Join({joinOp.Kind}:{rightGroupId},{leftGroupId}:{BuildJoinPredicatesKey(flippedPreds)}{flags}{residualKey})";
        }

        return $"Join({joinOp.Kind}:{leftGroupId},{rightGroupId}:{BuildJoinPredicatesKey(joinOp.Predicates)}{flags}{residualKey})";
    }

    private static ComparisonOperator FlipComparison(ComparisonOperator op) => op switch
    {
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
        _ => op,
    };

    private double EstimateJoinGroupRows(
        MemoGroup left,
        MemoGroup right,
        LogJoin join,
        CardinalityModelOptions ceOptions)
    {
        var leftTable = left.SingleTable ?? ResolveJoinTable(left, join.Predicates, isLeft: true);
        var rightTable = right.SingleTable ?? ResolveJoinTable(right, join.Predicates, isLeft: false);
        var residualSel = 1.0;
        if (join.ResidualPredicates is { Count: > 0 })
        {
            var allTables = new List<CatalogTable>(left.Tables.Count + right.Tables.Count);
            allTables.AddRange(left.Tables);
            allTables.AddRange(right.Tables);
            var residualPred = join.ResidualPredicates.Count == 1
                ? join.ResidualPredicates[0]
                : new AndFilterPredicate(join.ResidualPredicates);
            residualSel = EstimateMultiTablePredicateSelectivity(allTables, residualPred, ceOptions);
        }

        double baseJoinRows;
        if (leftTable is not null && rightTable is not null)
        {
            var leftBase = left.SingleTable is not null
                ? left.BaseRows
                : Math.Max(left.EstimatedRows, leftTable.RowCount ?? left.EstimatedRows);
            var rightBase = right.SingleTable is not null
                ? right.BaseRows
                : Math.Max(right.EstimatedRows, rightTable.RowCount ?? right.EstimatedRows);
            var leftFilter = left.LogicalExpressions.Select(e => e.LogicalOp).OfType<LogSelect>().Select(s => s.Predicate).FirstOrDefault();
            var rightFilter = right.LogicalExpressions.Select(e => e.LogicalOp).OfType<LogSelect>().Select(s => s.Predicate).FirstOrDefault();

            var applyTopExpr = join.IsApply
                ? right.LogicalExpressions.FirstOrDefault(e => e.LogicalOp is LogTop { ConstantCount: > 0 })
                : null;
            if (applyTopExpr is { LogicalOp: LogTop { ConstantCount: { } topK }, ChildGroupIds.Count: > 0 } && join.Predicates.Count > 0)
            {
                var rightChildGroup = _groups[applyTopExpr.ChildGroupIds[0]];
                var rightUncappedRows = rightChildGroup.EstimatedRows;
                var rightUncappedFilter = rightChildGroup.LogicalExpressions.Select(e => e.LogicalOp).OfType<LogSelect>().Select(s => s.Predicate).FirstOrDefault() ?? rightFilter;
                var uncappedInner = JoinCardinalityEstimator.EstimateRows(
                    new JoinInput(leftTable, leftBase, left.EstimatedRows, leftFilter),
                    new JoinInput(rightTable, rightBase, rightUncappedRows, rightUncappedFilter),
                    join.Predicates,
                    JoinKind.Inner,
                    ceOptions,
                    residualSel);
                var perOuter = Math.Min(topK, uncappedInner / Math.Max(1.0, left.EstimatedRows));
                var applyInnerRows = left.EstimatedRows * perOuter;
                baseJoinRows = join.Kind == JoinKind.LeftOuter
                    ? Math.Max(left.EstimatedRows, applyInnerRows)
                    : CardinalityConstants.ApplyRowFloor(applyInnerRows, ceOptions.DisableOneRowFloor);
            }
            else
            {
                baseJoinRows = JoinCardinalityEstimator.EstimateRows(
                    new JoinInput(leftTable, leftBase, left.EstimatedRows, leftFilter),
                    new JoinInput(rightTable, rightBase, right.EstimatedRows, rightFilter),
                    join.Predicates,
                    join.Kind,
                    ceOptions,
                    residualSel);
            }
        }
        else if (join.Predicates.Count == 0)
        {
            var crossRaw = join.Kind switch
            {
                JoinKind.LeftOuter => Math.Max(left.EstimatedRows, left.EstimatedRows * right.EstimatedRows * residualSel),
                JoinKind.RightOuter => Math.Max(right.EstimatedRows, left.EstimatedRows * right.EstimatedRows * residualSel),
                JoinKind.FullOuter => Math.Max(Math.Max(left.EstimatedRows, right.EstimatedRows), left.EstimatedRows * right.EstimatedRows * residualSel),
                JoinKind.LeftSemi => left.EstimatedRows * residualSel,
                JoinKind.RightSemi => right.EstimatedRows * residualSel,
                JoinKind.LeftAntiSemi => right.EstimatedRows > 0.0 ? left.EstimatedRows * (1.0 - residualSel) : left.EstimatedRows,
                JoinKind.RightAntiSemi => left.EstimatedRows > 0.0 ? right.EstimatedRows * (1.0 - residualSel) : right.EstimatedRows,
                _ => left.EstimatedRows * right.EstimatedRows * residualSel,
            };
            baseJoinRows = CardinalityConstants.ApplyRowFloor(crossRaw, ceOptions.DisableOneRowFloor);
        }
        else
        {
            var minCard = Math.Max(1.0, Math.Min(left.EstimatedRows, right.EstimatedRows));
            var fallbackRaw = join.Kind switch
            {
                JoinKind.LeftSemi => left.EstimatedRows * CardinalityConstants.SelectivityEqual * residualSel,
                JoinKind.RightSemi => right.EstimatedRows * CardinalityConstants.SelectivityEqual * residualSel,
                JoinKind.LeftAntiSemi => left.EstimatedRows * (1.0 - (CardinalityConstants.SelectivityEqual * residualSel)),
                JoinKind.RightAntiSemi => right.EstimatedRows * (1.0 - (CardinalityConstants.SelectivityEqual * residualSel)),
                JoinKind.LeftOuter => Math.Max(left.EstimatedRows, (left.EstimatedRows * right.EstimatedRows * residualSel) / minCard),
                JoinKind.RightOuter => Math.Max(right.EstimatedRows, (left.EstimatedRows * right.EstimatedRows * residualSel) / minCard),
                JoinKind.FullOuter => Math.Max(Math.Max(left.EstimatedRows, right.EstimatedRows), (left.EstimatedRows * right.EstimatedRows * residualSel) / minCard),
                _ => (left.EstimatedRows * right.EstimatedRows * residualSel) / minCard,
            };
            baseJoinRows = CardinalityConstants.ApplyRowFloor(fallbackRaw, ceOptions.DisableOneRowFloor);
        }

        return baseJoinRows;
    }

    private static CatalogTable? ResolveJoinTable(MemoGroup group, IReadOnlyList<JoinPredicate> predicates, bool isLeft)
    {
        if (group.Tables.Count == 0)
        {
            return null;
        }

        foreach (var pred in predicates)
        {
            var alias = isLeft ? pred.LeftTableAlias : pred.RightTableAlias;
            if (alias is not null && group.TablesByAlias.TryGetValue(alias, out var aliasMatch))
            {
                return aliasMatch;
            }
        }

        foreach (var pred in predicates)
        {
            var colName = isLeft ? pred.LeftColumnName : pred.RightColumnName;
            var match = group.Tables.FirstOrDefault(t => t.FindColumn(colName) is not null);
            if (match is not null)
            {
                return match;
            }
        }

        return group.Tables[0];
    }

    public int AddJoinToExistingOrNewGroup(
        int leftGroupId,
        int rightGroupId,
        LogJoin joinOp,
        int targetGroupId)
    {
        var key = $"Join({joinOp.Kind}:{leftGroupId},{rightGroupId}:{BuildJoinPredicatesKey(joinOp.Predicates)})";
        var expr = new MemoGroupExpr(MemoExprKind.Join, [leftGroupId, rightGroupId], key, joinOp);
        _groups[targetGroupId].TryAddExpression(expr);
        _groupByKey.TryAdd(key, targetGroupId);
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
        var byAlias = new Dictionary<string, CatalogTable>(StringComparer.OrdinalIgnoreCase) { [get.Alias] = get.Table };

        var group = CreateGroup(1, rows, rows, avgBytes, get.Table, aliases, tablesByAlias: byAlias);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.Get, [], key, get));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private int InsertSelect(LogSelect sel, CardinalityModelOptions ceOptions)
    {
        var childId = InsertLogicalTree(sel.Child, ceOptions);
        var child = _groups[childId];
        var key = $"Select({childId}:{BuildPredicateKey(sel.Predicate)})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        double selFactor;
        if (child.SingleTable is { } singleTbl)
        {
            selFactor = FilterCardinalityEstimator.EstimateSelectivity(singleTbl, sel.Predicate, ceOptions);
        }
        else
        {
            selFactor = EstimateMultiTablePredicateSelectivity(child.Tables, sel.Predicate, ceOptions);
        }

        var estRows = CardinalityConstants.ApplyRowFloor(child.EstimatedRows * selFactor, ceOptions.DisableOneRowFloor);

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, child.SingleTable, child.TableAliases, child.Tables, child.TablesByAlias);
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

    public int CreateOrGetGroupByGroup(
        int childId,
        LogGroupBy gb,
        CardinalityModelOptions ceOptions)
    {
        var child = _groups[childId];
        var colKey = string.Join(",", gb.GroupByColumns);
        var key = $"GroupBy({childId}:{colKey}:{gb.HasAggregateExpressions}:{gb.HasGroupingSets})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        double estRows;
        if (gb.GroupByColumns.Count == 0)
        {
            estRows = 1.0;
        }
        else if (TryEstimateUnionGroupBy(child, gb.GroupByColumns, ceOptions, out var unionDistinctRows))
        {
            estRows = unionDistinctRows;
        }
        else if (child.SingleTable is { } table)
        {
            var childPred = child.LogicalExpressions.Select(e => e.LogicalOp).OfType<LogSelect>().Select(s => s.Predicate).FirstOrDefault();
            estRows = GroupByAndTopCardinalityEstimator.EstimateGroupBy(
                table, gb.GroupByColumns, child.BaseRows, child.EstimatedRows, ceOptions, childPred);
        }
        else
        {
            estRows = EstimateGroupByOverMultiTable(child, gb.GroupByColumns, ceOptions);
        }

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, null, child.TableAliases, child.Tables, child.TablesByAlias, child.PerTableSurvivingRows);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.GroupBy, [childId], key, gb));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private int InsertGroupBy(LogGroupBy gb, CardinalityModelOptions ceOptions)
    {
        var childId = InsertLogicalTree(gb.Child, ceOptions);
        return CreateOrGetGroupByGroup(childId, gb, ceOptions);
    }

    private static double EstimateGroupByOverMultiTable(
        MemoGroup child,
        IReadOnlyList<string> groupByColumns,
        CardinalityModelOptions ceOptions)
    {
        var colsByTable = new Dictionary<CatalogTable, List<string>>();
        var unresolvedCount = 0;
        foreach (var col in groupByColumns)
        {
            var owningTables = child.Tables.Where(t => t.FindColumn(col) is not null).ToList();
            if (owningTables.Count == 1)
            {
                var owner = owningTables[0];
                if (!colsByTable.TryGetValue(owner, out var list))
                {
                    list = [];
                    colsByTable[owner] = list;
                }

                list.Add(col);
            }
            else if (owningTables.Count > 1)
            {
                var ownerWithStats = owningTables.FirstOrDefault(t => HistogramEvaluator.FindLeadingColumnStatistics(t, col) is not null)
                    ?? owningTables[0];
                if (!colsByTable.TryGetValue(ownerWithStats, out var list))
                {
                    list = [];
                    colsByTable[ownerWithStats] = list;
                }

                list.Add(col);
            }
            else
            {
                unresolvedCount++;
            }
        }

        if (colsByTable.Count == 0)
        {
            var guessed = GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(child.EstimatedRows, groupByColumns.Count);
            return CardinalityConstants.ApplyRowFloor(guessed, ceOptions.DisableOneRowFloor);
        }

        if (colsByTable.Count == 1 && unresolvedCount == 0)
        {
            var (owner, cols) = colsByTable.First();
            var ownerBase = owner.RowCount is > 0 ? (double)owner.RowCount.Value : Math.Max(1.0, child.EstimatedRows);
            return GroupByAndTopCardinalityEstimator.EstimateGroupBy(owner, cols, ownerBase, child.EstimatedRows, ceOptions);
        }

        var distinctParts = new List<double>(colsByTable.Count + (unresolvedCount > 0 ? 1 : 0));
        foreach (var (owner, cols) in colsByTable)
        {
            var ownerBase = owner.RowCount is > 0 ? (double)owner.RowCount.Value : Math.Max(1.0, child.EstimatedRows);
            var ownerSurviving = child.PerTableSurvivingRows.TryGetValue(owner, out var sRows)
                ? Math.Min(sRows, child.EstimatedRows)
                : child.EstimatedRows;
            distinctParts.Add(GroupByAndTopCardinalityEstimator.EstimateGroupBy(owner, cols, ownerBase, ownerSurviving, ceOptions));
        }

        if (unresolvedCount > 0)
        {
            distinctParts.Add(GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(child.EstimatedRows, unresolvedCount));
        }

        var combined = GroupByAndTopCardinalityEstimator.CombineDistinctCounts(Math.Max(1.0, child.EstimatedRows), distinctParts, ceOptions);
        return CardinalityConstants.ApplyRowFloor(combined, ceOptions.DisableOneRowFloor);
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

        var group = CreateGroup(child.TableCount, child.BaseRows, child.EstimatedRows, child.AverageRowBytes, child.SingleTable, child.TableAliases, child.Tables, child.TablesByAlias);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.Sort, [childId], key, sort));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private int InsertSequenceProject(LogSequenceProject seqProj, CardinalityModelOptions ceOptions)
    {
        var childId = InsertLogicalTree(seqProj.Child, ceOptions);
        var child = _groups[childId];
        var orderKey = string.Join(",", seqProj.OrderBy.Select(k => $"{k.ColumnName}:{(k.Descending ? "D" : "A")}"));
        var partKey = string.Join(",", seqProj.PartitionByColumns);
        var key = $"SeqProj({childId}:{partKey}:{orderKey})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        var group = CreateGroup(child.TableCount, child.BaseRows, child.EstimatedRows, child.AverageRowBytes, child.SingleTable, child.TableAliases, child.Tables, child.TablesByAlias);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.SequenceProject, [childId], key, seqProj));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private int InsertTop(LogTop top, CardinalityModelOptions ceOptions)
    {
        var childId = InsertLogicalTree(top.Child, ceOptions);
        var child = _groups[childId];
        var key = $"Top({childId}:{top.ConstantCount}:{top.Percent}:{top.Offset}:{top.IsVariable}:{top.WithTies})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        double? orderByDistinctCount = null;
        if (top.WithTies)
        {
            var sortOp = child.LogicalExpressions.Select(e => e.LogicalOp).OfType<LogSort>().FirstOrDefault();
            if (sortOp is { OrderBy.Count: > 0 })
            {
                var orderCols = sortOp.OrderBy.Select(k => k.ColumnName).ToList();
                orderByDistinctCount = child.SingleTable is { } tbl
                    ? GroupByAndTopCardinalityEstimator.EstimateGroupBy(tbl, orderCols, child.BaseRows, child.EstimatedRows, ceOptions)
                    : EstimateGroupByOverMultiTable(child, orderCols, ceOptions);
            }
        }

        var estRows = GroupByAndTopCardinalityEstimator.EstimateTop(
            child.EstimatedRows,
            top.ConstantCount,
            top.Percent,
            top.Offset,
            top.IsVariable,
            ceOptions,
            withTies: top.WithTies,
            orderByDistinctCount: orderByDistinctCount);

        var group = CreateGroup(child.TableCount, child.BaseRows, estRows, child.AverageRowBytes, child.SingleTable, child.TableAliases, child.Tables, child.TablesByAlias, child.PerTableSurvivingRows);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.Top, [childId], key, top));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private bool TryEstimateUnionGroupBy(
        MemoGroup child,
        IReadOnlyList<string> groupByColumns,
        CardinalityModelOptions ceOptions,
        out double estimatedRows)
    {
        estimatedRows = 0.0;
        var unionExpr = child.LogicalExpressions.FirstOrDefault(e => e.Kind == MemoExprKind.UnionAll);
        if (unionExpr is null)
        {
            return false;
        }

        var branches = new List<MemoGroup>();
        CollectUnionBranchGroups(child, branches);
        if (branches.Count < 2)
        {
            return false;
        }

        var branchDistincts = new List<double>(branches.Count);
        foreach (var branch in branches)
        {
            var d = branch.SingleTable is { } tbl
                ? GroupByAndTopCardinalityEstimator.EstimateGroupBy(tbl, groupByColumns, branch.BaseRows, branch.EstimatedRows, ceOptions)
                : EstimateGroupByOverMultiTable(branch, groupByColumns, ceOptions);
            branchDistincts.Add(d);
        }

        estimatedRows = GroupByAndTopCardinalityEstimator.EstimateUnionDistinct(branchDistincts, child.EstimatedRows, ceOptions);
        return true;
    }

    private void CollectUnionBranchGroups(MemoGroup group, List<MemoGroup> branches)
    {
        var unionExpr = group.LogicalExpressions.FirstOrDefault(e => e.Kind == MemoExprKind.UnionAll);
        if (unionExpr is not null && unionExpr.ChildGroupIds.Count == 2)
        {
            CollectUnionBranchGroups(_groups[unionExpr.ChildGroupIds[0]], branches);
            CollectUnionBranchGroups(_groups[unionExpr.ChildGroupIds[1]], branches);
            return;
        }

        branches.Add(group);
    }

    private static Dictionary<CatalogTable, double> MergePerTableSurvivingRows(
        IReadOnlyDictionary<CatalogTable, double> left,
        IReadOnlyDictionary<CatalogTable, double> right)
    {
        var merged = new Dictionary<CatalogTable, double>(left);
        foreach (var (tbl, rows) in right)
        {
            merged[tbl] = rows;
        }

        return merged;
    }

    public int CreateOrGetUnionAllGroup(
        int leftId,
        int rightId,
        LogUnionAll unionAll)
    {
        var left = _groups[leftId];
        var right = _groups[rightId];

        var key = $"UnionAll({leftId},{rightId})";
        if (_groupByKey.TryGetValue(key, out var existingId))
        {
            return existingId;
        }

        var aliases = new HashSet<string>(left.TableAliases, StringComparer.OrdinalIgnoreCase);
        aliases.UnionWith(right.TableAliases);

        var combinedTables = new List<CatalogTable>(left.Tables.Count + right.Tables.Count);
        combinedTables.AddRange(left.Tables);
        combinedTables.AddRange(right.Tables);
        var combinedByAlias = MergeTablesByAlias(left.TablesByAlias, right.TablesByAlias);

        var group = CreateGroup(
            left.TableCount + right.TableCount,
            left.BaseRows + right.BaseRows,
            left.EstimatedRows + right.EstimatedRows,
            Math.Max(left.AverageRowBytes, right.AverageRowBytes),
            singleTable: null,
            aliases,
            combinedTables,
            combinedByAlias);
        group.TryAddExpression(new MemoGroupExpr(MemoExprKind.UnionAll, [leftId, rightId], key, unionAll));
        _groupByKey[key] = group.GroupId;
        return group.GroupId;
    }

    private int InsertUnionAll(LogUnionAll unionAll, CardinalityModelOptions ceOptions)
    {
        var leftId = InsertLogicalTree(unionAll.Left, ceOptions);
        var rightId = InsertLogicalTree(unionAll.Right, ceOptions);
        return CreateOrGetUnionAllGroup(leftId, rightId, unionAll);
    }

    private static Dictionary<string, CatalogTable> MergeTablesByAlias(
        IReadOnlyDictionary<string, CatalogTable> left,
        IReadOnlyDictionary<string, CatalogTable> right)
    {
        var merged = new Dictionary<string, CatalogTable>(left, StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, table) in right)
        {
            merged[alias] = table;
        }

        return merged;
    }

    private MemoGroup CreateGroup(
        int tableCount,
        double baseRows,
        double estimatedRows,
        int averageRowBytes,
        CatalogTable? singleTable,
        IReadOnlySet<string> tableAliases,
        IReadOnlyList<CatalogTable>? tables = null,
        IReadOnlyDictionary<string, CatalogTable>? tablesByAlias = null,
        IReadOnlyDictionary<CatalogTable, double>? perTableSurvivingRows = null)
    {
        var group = new MemoGroup(_groups.Count, tableCount, baseRows, estimatedRows, averageRowBytes, singleTable, tableAliases, tables, tablesByAlias, perTableSurvivingRows);
        _groups.Add(group);
        return group;
    }

    private static double EstimateMultiTablePredicateSelectivity(
        IReadOnlyList<CatalogTable> tables,
        IFilterPredicate predicate,
        CardinalityModelOptions ceOptions)
    {
        if (predicate is AndFilterPredicate andPred && andPred.Children.Count > 0)
        {
            var sels = andPred.Children.Select(c => EstimateMultiTablePredicateSelectivity(tables, c, ceOptions)).ToList();
            return FilterCardinalityEstimator.CombineAnd(sels, ceOptions);
        }

        if (predicate is OrFilterPredicate orPred && orPred.Children.Count > 0)
        {
            var sels = orPred.Children.Select(c => EstimateMultiTablePredicateSelectivity(tables, c, ceOptions)).ToList();
            return FilterCardinalityEstimator.CombineOr(sels, ceOptions);
        }

        var leafTable = ResolveFilterTable(tables, predicate);
        if (leafTable is not null)
        {
            return FilterCardinalityEstimator.EstimateSelectivity(leafTable, predicate, ceOptions);
        }

        return predicate is OpaqueFilterPredicate { FixedSelectivity: { } fixedSel }
            ? fixedSel
            : CardinalityConstants.SelectivityUnknown;
    }

    private static CatalogTable? ResolveFilterTable(IReadOnlyList<CatalogTable> tables, IFilterPredicate predicate)
    {
        var colName = predicate switch
        {
            ColumnComparisonPredicate cmp => cmp.ColumnName,
            ColumnBetweenPredicate btw => btw.ColumnName,
            ColumnInListPredicate inList => inList.ColumnName,
            ColumnNullPredicate n => n.ColumnName,
            ColumnLikePredicate lk => lk.ColumnName,
            _ => null,
        };
        return colName is null ? null : tables.FirstOrDefault(t => t.FindColumn(colName) is not null);
    }

    private static string BuildJoinPredicatesKey(IReadOnlyList<JoinPredicate> predicates) =>
        predicates.Count == 0
            ? string.Empty
            : string.Join("&", predicates.Select(p =>
                $"{(p.LeftTableAlias is not null ? p.LeftTableAlias + "." : string.Empty)}{p.LeftColumnName}{p.Operator}{(p.RightTableAlias is not null ? p.RightTableAlias + "." : string.Empty)}{p.RightColumnName}"));

    private static string BuildPredicateKey(IFilterPredicate predicate) => predicate switch
    {
        ColumnComparisonPredicate cmp => $"Cmp({cmp.ColumnName},{cmp.Operator},{cmp.ConstantValue},{cmp.IsUnknownVariable})",
        ColumnBetweenPredicate btw => $"Btw({btw.ColumnName},{btw.LowValue},{btw.LowInclusive},{btw.HighValue},{btw.HighInclusive},{btw.IsUnknownVariable})",
        ColumnInListPredicate inList => $"In({inList.ColumnName},{inList.IsNot},{inList.HasUnknownVariables}:{string.Join(",", inList.Values)})",
        ColumnNullPredicate n => $"Null({n.ColumnName},{n.IsNotNull})",
        ColumnLikePredicate lk => $"Like({lk.ColumnName},{lk.IsNot},{lk.Pattern},{lk.IsUnknownPattern})",
        AndFilterPredicate and => $"And({string.Join("&", and.Children.Select(BuildPredicateKey))})",
        OrFilterPredicate or => $"Or({string.Join("|", or.Children.Select(BuildPredicateKey))})",
        OpaqueFilterPredicate op => $"Opaque({op.FixedSelectivity})",
        _ => predicate.GetType().Name,
    };
}
