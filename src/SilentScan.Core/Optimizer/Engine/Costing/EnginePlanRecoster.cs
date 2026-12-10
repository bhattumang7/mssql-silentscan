using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Migration;

namespace SilentScan.Core.Optimizer.Engine.Costing;

public static class EnginePlanRecoster
{
    public static PhysicalPlanNode Recost(
        PhysicalPlanNode plan,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(empirical);
        ArgumentNullException.ThrowIfNull(ctx);

        var pass1 = RecostWithGoal(plan, empirical, ctx, 0.0, null);
        var rowMap = new Dictionary<PhysicalPlanNode, double>(ReferenceEqualityComparer.Instance);
        PopulateRowMap(plan, pass1, rowMap);
        return RecostWithGoal(plan, empirical, ctx, plan.ActiveRowGoal, rowMap);
    }

    private static void PopulateRowMap(
        PhysicalPlanNode original,
        PhysicalPlanNode recosted,
        Dictionary<PhysicalPlanNode, double> map)
    {
        map[original] = recosted.EstimatedRows;
        var count = Math.Min(original.Children.Count, recosted.Children.Count);
        for (var i = 0; i < count; i++)
        {
            PopulateRowMap(original.Children[i], recosted.Children[i], map);
        }
    }

    private static PhysicalPlanNode RecostWithGoal(
        PhysicalPlanNode node,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx,
        double activeRowGoal,
        Dictionary<PhysicalPlanNode, double>? rowMap)
    {
        var effGoal = activeRowGoal > 0.0 ? activeRowGoal : node.ActiveRowGoal;
        var recostedChildren = new List<PhysicalPlanNode>(node.Children.Count);

        for (var i = 0; i < node.Children.Count; i++)
        {
            var child = node.Children[i];
            var childGoal = ComputeChildGoal(node, i, effGoal, rowMap);
            recostedChildren.Add(RecostWithGoal(child, empirical, ctx, childGoal, rowMap));
        }

        var (empRows, newCost) = RecostSingleNode(node, recostedChildren, empirical, ctx, effGoal);
        return node with
        {
            EstimatedRows = empRows,
            Cost = newCost,
            Children = recostedChildren,
        };
    }

    private static double ComputeChildGoal(
        PhysicalPlanNode parent,
        int childIndex,
        double activeRowGoal,
        Dictionary<PhysicalPlanNode, double>? rowMap)
    {
        if (parent.Kind == PhysicalOperatorKind.Top)
        {
            var topCap = parent.Details.TopN.HasValue ? (double)parent.Details.TopN.Value : parent.EstimatedRows;
            return activeRowGoal > 0.0 ? Math.Min(activeRowGoal, topCap) : topCap;
        }

        if (activeRowGoal <= 0.0)
        {
            return 0.0;
        }

        if (parent.Kind == PhysicalOperatorKind.NestedLoopsJoin && childIndex == 0 && parent.Children.Count >= 1)
        {
            var parentRows = rowMap is not null && rowMap.TryGetValue(parent, out var p) ? p : parent.EstimatedRows;
            var outerRows = rowMap is not null && rowMap.TryGetValue(parent.Children[0], out var o) ? o : parent.Children[0].EstimatedRows;
            return PhysicalProperties.CalculateChildRowGoal(outerRows, parentRows, activeRowGoal);
        }

        if (parent.Kind == PhysicalOperatorKind.Filter && childIndex == 0 && parent.Children.Count >= 1)
        {
            var parentRows = rowMap is not null && rowMap.TryGetValue(parent, out var p) ? p : parent.EstimatedRows;
            var childRows = rowMap is not null && rowMap.TryGetValue(parent.Children[0], out var c) ? c : parent.Children[0].EstimatedRows;
            return PhysicalProperties.CalculateChildRowGoal(childRows, parentRows, activeRowGoal);
        }

        return 0.0;
    }

    private static (double Rows, OperatorCost Cost) RecostSingleNode(
        PhysicalPlanNode node,
        List<PhysicalPlanNode> children,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx,
        double activeRowGoal)
    {
        var effCtx = node.IsParallel ? ctx : ctx with { EffectiveDop = 1 };

        switch (node.Kind)
        {
            case PhysicalOperatorKind.TableScan:
            case PhysicalOperatorKind.ClusteredIndexScan:
            case PhysicalOperatorKind.IndexScan:
            case PhysicalOperatorKind.ClusteredIndexSeek:
            case PhysicalOperatorKind.IndexSeek:
            {
                var table = node.Details.Table;
                var empTableRows = table is not null && empirical.TableRowOverrides?.TryGetValue(table.QualifiedName, out var ov) == true
                    ? ov
                    : Math.Max(1.0, table?.RowCount ?? node.EstimatedRows);
                var empRows = ResolveEmpiricalFilterRows(node, empirical, empTableRows);
                var totalPages = table is not null && table.DataPageCount is > 0
                    ? table.DataPageCount.Value
                    : Math.Max(1.0, Math.Ceiling(empTableRows / 100.0));
                if (node.Details.Index is { PageCount: > 0 } idx)
                {
                    totalPages = idx.PageCount.Value;
                }

                if (activeRowGoal > 0.0 && activeRowGoal < empRows)
                {
                    var frac = activeRowGoal / Math.Max(1.0, empRows);
                    totalPages = Math.Max(1.0, Math.Ceiling(totalPages * frac));
                    empRows = activeRowGoal;
                }

                var cost = OperatorCostModel.CostRangeScanOrSeek(empRows, empTableRows, totalPages, node.Details.IsSeek, effCtx);
                return (empRows, cost);
            }

            case PhysicalOperatorKind.KeyLookup when node.Details.Table is { } table:
            {
                var empTableRows = empirical.TableRowOverrides?.TryGetValue(table.QualifiedName, out var ov) == true
                    ? ov
                    : Math.Max(1.0, table.RowCount ?? node.EstimatedRows);
                var pages = table.DataPageCount is > 0 ? table.DataPageCount.Value : Math.Max(1.0, Math.Ceiling(empTableRows / 100.0));
                var cost = OperatorCostModel.CostKeyOrRidLookup(node.EstimatedRows, pages, node.Details.IsOrderedLookup, effCtx);
                return (node.EstimatedRows, cost);
            }

            case PhysicalOperatorKind.Filter when children.Count == 1:
            {
                var child = children[0];
                var empRows = Math.Min(child.EstimatedRows, node.EstimatedRows);
                var cost = OperatorCostModel.CostFilter(child.Cost, child.EstimatedRows, effCtx);
                return (empRows, cost);
            }

            case PhysicalOperatorKind.NestedLoopsJoin when children.Count == 2:
            {
                var outer = children[0];
                var inner = children[1];
                var empOut = ResolveEmpiricalJoinRows(node, outer.EstimatedRows, inner.EstimatedRows, empirical);
                var innerPerExec = Math.Max(1.0, empOut / Math.Max(1.0, outer.EstimatedRows));
                var distinctOuter = Math.Max(1.0, Math.Min(outer.EstimatedRows, inner.EstimatedRows));

                var innerPages = inner.Details.Table?.DataPageCount ?? Math.Max(1.0, Math.Ceiling(inner.EstimatedRows / 100.0));
                var (rebindFactor, rewindFactor) = OperatorCostModel.ComputeCorrelatedIoFactors(
                    outer.EstimatedRows,
                    distinctOuter,
                    innerPages,
                    isOrdered: outer.DeliveredOrder.Count > 0,
                    cachedPages: effCtx.EstimatedPagesCached);

                var opts = new NestedLoopsOptions(
                    InnerRebindIoFactor: rebindFactor,
                    InnerRewindIoFactor: rewindFactor,
                    IsCorrelated: true,
                    DistinctOuterKeys: distinctOuter,
                    InnerRowsPerExecution: innerPerExec);
                var cost = OperatorCostModel.CostNestedLoopsJoin(
                    new JoinChildInput(outer.Cost, outer.EstimatedRows, outer.AverageRowBytes),
                    inner.Cost,
                    effCtx,
                    opts);
                return (empOut, cost);
            }

            case PhysicalOperatorKind.HashJoin when children.Count == 2:
            {
                var build = children[0];
                var probe = children[1];
                var empOut = ResolveEmpiricalJoinRows(node, build.EstimatedRows, probe.EstimatedRows, empirical);
                var compiledGrant = node.Details.CompiledMemoryGrantKb > 0.0
                    ? node.Details.CompiledMemoryGrantKb
                    : MemoryGrantCalculator.EstimateHashGrant(
                        build.EstimatedRows, build.AverageRowBytes, probe.EstimatedRows, probe.AverageRowBytes,
                        node.IsBatchMode, isHashJoin: true, dop: Math.Max(1, effCtx.EffectiveDop)).DesiredKb;

                var cost = OperatorCostModel.CostHashJoin(
                    new JoinChildInput(build.Cost, build.EstimatedRows, build.AverageRowBytes),
                    new JoinChildInput(probe.Cost, probe.EstimatedRows, probe.AverageRowBytes),
                    empOut,
                    effCtx,
                    new HashJoinOptions(
                        HashKeyColumns: Math.Max(1, node.Details.JoinPredicates?.Count ?? 1),
                        IsFullOuter: node.Details.JoinKind == JoinKind.FullOuter,
                        MemoryGrantOverrideKb: compiledGrant,
                        BatchMode: node.IsBatchMode));
                return (empOut, cost);
            }

            case PhysicalOperatorKind.MergeJoin when children.Count == 2:
            {
                var left = children[0];
                var right = children[1];
                var empOut = ResolveEmpiricalJoinRows(node, left.EstimatedRows, right.EstimatedRows, empirical);
                var isM2M = empOut > Math.Max(left.EstimatedRows, right.EstimatedRows);
                var cost = OperatorCostModel.CostMergeJoin(
                    new JoinChildInput(left.Cost, left.EstimatedRows, left.AverageRowBytes),
                    new JoinChildInput(right.Cost, right.EstimatedRows, right.AverageRowBytes),
                    empOut,
                    effCtx,
                    new MergeJoinOptions(IsManyToMany: isM2M, IsFullOuter: node.Details.JoinKind == JoinKind.FullOuter));
                return (empOut, cost);
            }

            case PhysicalOperatorKind.Sort when children.Count == 1:
            {
                var child = children[0];
                var compiledGrant = node.Details.CompiledMemoryGrantKb > 0.0
                    ? node.Details.CompiledMemoryGrantKb
                    : MemoryGrantCalculator.EstimateSortGrant(
                        child.EstimatedRows, node.AverageRowBytes, node.Details.IsTopNSort, node.Details.TopN, node.IsBatchMode, Math.Max(1, effCtx.EffectiveDop)).DesiredKb;
                var cost = OperatorCostModel.CostSort(
                    child.Cost,
                    child.EstimatedRows,
                    node.AverageRowBytes,
                    effCtx,
                    new SortOptions(node.Details.IsTopNSort, node.Details.TopN, compiledGrant, node.IsBatchMode));
                return (node.Details.IsTopNSort && node.Details.TopN.HasValue ? Math.Min(child.EstimatedRows, node.Details.TopN.Value) : child.EstimatedRows, cost);
            }

            case PhysicalOperatorKind.StreamAggregate when children.Count == 1:
            {
                var child = children[0];
                var outGroups = Math.Min(child.EstimatedRows, Math.Max(1.0, node.EstimatedRows));
                var cost = OperatorCostModel.CostStreamAggregate(child.Cost, child.EstimatedRows, outGroups, node.Details.HasAggregateExpressions, effCtx);
                return (outGroups, cost);
            }

            case PhysicalOperatorKind.HashAggregate when children.Count == 1:
            {
                var child = children[0];
                var outGroups = Math.Min(child.EstimatedRows, Math.Max(1.0, node.EstimatedRows));
                var compiledGrant = node.Details.CompiledMemoryGrantKb > 0.0
                    ? node.Details.CompiledMemoryGrantKb
                    : MemoryGrantCalculator.EstimateHashGrant(outGroups, node.AverageRowBytes, isBatchMode: node.IsBatchMode, isHashJoin: false, dop: Math.Max(1, effCtx.EffectiveDop)).DesiredKb;
                var cost = OperatorCostModel.CostHashAggregate(
                    child.Cost,
                    child.EstimatedRows,
                    outGroups,
                    effCtx,
                    new HashAggregateOptions(
                        node.AverageRowBytes,
                        Math.Max(1, node.Details.GroupByColumns?.Count ?? 1),
                        node.Details.HasAggregateExpressions,
                        compiledGrant,
                        node.IsBatchMode));
                return (outGroups, cost);
            }

            case PhysicalOperatorKind.Top when children.Count == 1:
            {
                var child = children[0];
                var outRows = node.Details.TopN.HasValue ? Math.Min(child.EstimatedRows, node.Details.TopN.Value) : Math.Min(child.EstimatedRows, node.EstimatedRows);
                var cost = OperatorCostModel.CostTop(child.Cost, outRows, node.Details.Offset ?? 0L, effCtx);
                return (outRows, cost);
            }

            case PhysicalOperatorKind.TableSpool when children.Count == 1:
            {
                var child = children[0];
                var cost = OperatorCostModel.CostTableSpool(child.Cost, child.EstimatedRows, node.AverageRowBytes, Math.Max(1, node.AverageRowBytes / 8), effCtx);
                return (child.EstimatedRows, cost);
            }

            case PhysicalOperatorKind.ParallelExchange when children.Count == 1:
            {
                var child = children[0];
                var cost = OperatorCostModel.CostExchange(
                    child.Cost, child.EstimatedRows, node.AverageRowBytes,
                    node.Details.ExchangeOutputColumns, Math.Max(2, effCtx.EffectiveDop),
                    new ExchangeOptions(node.DeliveredOrder.Count > 0, node.Details.ExchangeHashKeyBytes, node.Details.ExchangeHashKeyColumns));
                return (child.EstimatedRows, cost);
            }

            case PhysicalOperatorKind.Concatenation when children.Count >= 1:
            {
                var rows = children.Sum(c => c.EstimatedRows);
                var sub = children.Sum(c => c.Cost.SubtreeCost) + CostConstants.ComputeScalarCpuPerRow;
                var io = children.Sum(c => c.Cost.EffectiveSubtreeIoCost);
                return (rows, new OperatorCost(0.0, CostConstants.ComputeScalarCpuPerRow, sub, 0.0, 0.0, 0.0, io));
            }

            default:
                return (node.EstimatedRows, node.Cost);
        }
    }

    private static double ResolveEmpiricalFilterRows(
        PhysicalPlanNode node,
        EmpiricalCardinalityContext empirical,
        double empTableRows)
    {
        if (node.Details.Table is { } table && empirical.FilterSelectivityOverrides is not null)
        {
            foreach (var (key, sel) in empirical.FilterSelectivityOverrides)
            {
                if (key.StartsWith(table.QualifiedName + "|", StringComparison.OrdinalIgnoreCase))
                {
                    return Math.Max(1.0, empTableRows * Math.Clamp(sel, 0.0, 1.0));
                }
            }
        }

        if (node.Details.Table is { RowCount: > 0 } tbl && Math.Abs(empTableRows - tbl.RowCount.Value) > 1e-3)
        {
            var ratio = empTableRows / tbl.RowCount.Value;
            return Math.Max(1.0, node.EstimatedRows * ratio);
        }

        return node.EstimatedRows;
    }

    private static double ResolveEmpiricalJoinRows(
        PhysicalPlanNode node,
        double leftRows,
        double rightRows,
        EmpiricalCardinalityContext empirical)
    {
        if (empirical.JoinRowOverrides is { Count: > 0 } && node.Details.JoinPredicates is { Count: > 0 })
        {
            foreach (var (key, overrideRows) in empirical.JoinRowOverrides)
            {
                if (node.Details.JoinPredicates.Any(p =>
                        key.Contains(p.LeftColumnName, StringComparison.OrdinalIgnoreCase)
                        && key.Contains(p.RightColumnName, StringComparison.OrdinalIgnoreCase)))
                {
                    return Math.Max(1.0, overrideRows);
                }
            }
        }

        if (node.EstimatedRows <= 0.0)
        {
            return Math.Max(1.0, Math.Min(leftRows, rightRows));
        }

        return node.EstimatedRows;
    }
}
