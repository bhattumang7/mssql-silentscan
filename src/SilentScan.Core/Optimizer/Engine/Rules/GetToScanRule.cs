using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class GetToScanRule : IEngineRule
{
    private const int SampledIndexScanCompatibilityLevel = 150;
    private const ulong DirtyReadWords = TableHintState.NoLockFlag | TableHintState.ReadUncommittedFlag;

    public int RuleId { get; set; }

    public string Name => "GetToScan";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelGet get && get.TableHints?.ForceSeek != true;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var get = (RelGet)expr.Op;
        if (get.TableHints?.Resolved is { } forced && forced.Indexes.Count + (forced.Heap ? 1 : 0) > 1)
        {
            var intersections = SelectToIndexSeekRule.ForcedIntersectionSubstitutes(expr, context).ToList();
            if (intersections.Count > 0)
            {
                foreach (var intersection in intersections)
                {
                    yield return intersection;
                }

                yield break;
            }
        }

        var table = get.Table;
        var group = context.Group;
        var rows = Math.Max(1.0, group.EstimatedRows);
        var totalRows = Math.Max(rows, group.BaseRows);
        var totalPages = EngineAccessHelper.EstimateTablePages(table, totalRows);
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var rowGoal = context.RequiredProperties.RowGoal;
        var hasRowGoal = rowGoal > 0.0 && rowGoal < rows;
        var effectiveRows = hasRowGoal ? Math.Max(1.0, rowGoal) : rows;
        var goalFollowsCostLines = hasRowGoal && !parallel && table.PartitionSchemeName is null;
        OperatorCost BTreeScanCost(double pages) => goalFollowsCostLines
            ? HeapScanCostModel.Cost(HeapScanShape.Range, totalRows, pages, ctx.EstimatedPagesCached, rows, rowGoal)
            : OperatorCostModel.CostRangeScanOrSeek(effectiveRows, totalRows, pages, isSeek: hasRowGoal, ctx);
        var computed = ComputedOutputs(get);
        OperatorCost UnderComputed(OperatorCost cost, CatalogIndex? index) =>
            computed.Exists(column => index is null
                || !index.KeyColumns.Concat(index.IncludedColumns).Contains(column, StringComparer.OrdinalIgnoreCase))
                ? OperatorCostModel.CostComputeScalar(cost, effectiveRows, ctx)
                : cost;

        var clustered = table.Indexes.FirstOrDefault(i => i.IsClustered && EngineAccessHelper.IsBTreeIndex(i));
        var clusteredColumnstore = table.Indexes.FirstOrDefault(i => i.IsClustered && i.IsColumnstore && !i.IsDisabled);
        var refusesIndexScans = clusteredColumnstore is null
            && context.CeOptions.EffectiveCompatibilityLevel < SampledIndexScanCompatibilityLevel
            && !context.CeOptions.QueryOptimizerHotfixesEnabled
            && get.TableHints is { FullSample: true } sampled
            && (sampled.LockWords & DirtyReadWords) != 0;
        if (clustered is not null && EngineAccessHelper.IsScanAllowedByHints(clustered, get.TableHints))
        {
            var cPages = Math.Max(1.0, EngineAccessHelper.EstimateIndexPages(table, clustered, totalPages));
            var cost = UnderComputed(BTreeScanCost(cPages), clustered);
            var order = refusesIndexScans ? EquatableList<ColRefSortKey>.Empty : EngineAccessHelper.GetIndexOrder(clustered, get.ColumnBindings);
            var node = new PhysicalPlanNode(
                PhysicalOperatorKind.ClusteredIndexScan,
                $"Clustered Index Scan ({clustered.Name ?? table.QualifiedName})",
                rows,
                group.AverageRowBytes,
                cost,
                [],
                new PhysicalPlanMetadata(table, clustered))
            {
                IsParallel = parallel,
                ActiveRowGoal = hasRowGoal ? rowGoal : 0.0,
            };
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(node, order, ColRefSet.Empty, parallel, IsBatchMode: false));
        }
        else if (clustered is null && clusteredColumnstore is null
            && (get.TableHints?.ForcedIndexes is not { Count: > 0 } || get.TableHints.Resolved is { Heap: true, Indexes.Count: 0 }))
        {
            var useVectors = !parallel && table.PartitionSchemeName is null;
            var cost = UnderComputed(OperatorCostModel.CostRangeScanOrSeek(effectiveRows, totalRows, totalPages, isSeek: hasRowGoal, ctx), null);
            PhysicalPlanNode? alternate = null;
            if (useVectors)
            {
                var goal = hasRowGoal ? rowGoal : 0.0;
                var rangeCost = HeapScanCostModel.Cost(HeapScanShape.Range, totalRows, totalPages, ctx.EstimatedPagesCached, rows, goal);
                var tableScanCost = HeapScanCostModel.Cost(HeapScanShape.TableScan, totalRows, totalPages, ctx.EstimatedPagesCached, rows, goal);
                var trivialHeap = context.Stage == EngineStages.TrivialPlan && table.Indexes.Count == 0;
                cost = UnderComputed(trivialHeap ? tableScanCost : rangeCost, null);
                var other = UnderComputed(trivialHeap ? rangeCost : tableScanCost, null);
                alternate = new PhysicalPlanNode(
                    PhysicalOperatorKind.TableScan,
                    $"Table Scan ({table.QualifiedName})",
                    rows,
                    group.AverageRowBytes,
                    other,
                    [],
                    new PhysicalPlanMetadata(table))
                {
                    ActiveRowGoal = hasRowGoal ? rowGoal : 0.0,
                };
            }

            var node = new PhysicalPlanNode(
                PhysicalOperatorKind.TableScan,
                $"Table Scan ({table.QualifiedName})",
                rows,
                group.AverageRowBytes,
                cost,
                [],
                new PhysicalPlanMetadata(table) { HeapScanAlternate = alternate })
            {
                IsParallel = parallel,
                ActiveRowGoal = hasRowGoal ? rowGoal : 0.0,
            };
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: false));
        }

        foreach (var cs in table.Indexes)
        {
            if (refusesIndexScans || !cs.IsColumnstore || cs.IsDisabled || cs.IsFiltered || !EngineAccessHelper.IsScanAllowedByHints(cs, get.TableHints))
            {
                continue;
            }

            if (!cs.IsClustered && !EngineAccessHelper.IndexCovers(table, cs, get.OutputCols, context.Memo.ColRefs))
            {
                continue;
            }

            var csPages = Math.Max(1.0, EngineAccessHelper.EstimateIndexPages(table, cs, totalPages) * 0.25);
            var baseCost = OperatorCostModel.CostRangeScanOrSeek(effectiveRows, totalRows, csPages, isSeek: hasRowGoal, ctx);
            var batchMode = ctx.BatchModeEnabled || ctx.ColumnstoreBatchModeEnabled;
            var batchCpu = baseCost.CpuCost / (parallel ? CostConstants.BatchModeCpuSpeedup : CostConstants.BatchModeSerialCpuSpeedup);
            var csCost = batchMode
                ? baseCost with { CpuCost = batchCpu, SubtreeCost = baseCost.IoCost + batchCpu }
                : baseCost;
            var csKind = cs.IsClustered ? PhysicalOperatorKind.ClusteredIndexScan : PhysicalOperatorKind.IndexScan;
            var csLabel = cs.IsClustered ? "Clustered Columnstore Index Scan" : "Nonclustered Columnstore Index Scan";
            var csNode = new PhysicalPlanNode(
                csKind,
                $"{csLabel} ({cs.Name ?? table.QualifiedName})",
                rows,
                group.AverageRowBytes,
                UnderComputed(csCost, cs),
                [],
                new PhysicalPlanMetadata(table, cs))
            {
                IsParallel = parallel,
                IsBatchMode = batchMode,
                ActiveRowGoal = hasRowGoal ? rowGoal : 0.0,
            };
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(csNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, batchMode));
        }

        foreach (var nci in table.Indexes)
        {
            if (refusesIndexScans || nci.IsClustered || nci.IsFiltered || !EngineAccessHelper.IsBTreeIndex(nci))
            {
                continue;
            }

            if (!EngineAccessHelper.IsIndexAllowedByHints(nci, get.TableHints))
            {
                continue;
            }

            var nciPages = Math.Max(1.0, EngineAccessHelper.EstimateIndexPages(table, nci, totalPages));
            var cost = UnderComputed(BTreeScanCost(nciPages), nci);
            var order = EngineAccessHelper.GetIndexOrder(nci, get.ColumnBindings);
            var covers = EngineAccessHelper.IndexCovers(table, nci, get.OutputCols, context.Memo.ColRefs);
            if (!covers)
            {
                if ((get.TableHints is not { ForcedIndexes.Count: > 0, ForceScan: false })
                    && (context.RequiredProperties.RequiredOrder.Count == 0
                        || !RequiredProperties.OrderSatisfies(
                            order,
                            context.RequiredProperties.RequiredOrder,
                            ColRefSet.Empty,
                            group.Properties.EquivalenceClasses,
                            allowBackwardScan: !parallel)))
                {
                    continue;
                }

                var scanNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.IndexScan,
                    $"Index Scan ({nci.Name ?? table.QualifiedName})",
                    rows,
                    group.AverageRowBytes,
                    cost,
                    [],
                    new PhysicalPlanMetadata(table, nci))
                {
                    IsParallel = parallel,
                    ActiveRowGoal = hasRowGoal ? rowGoal : 0.0,
                };
                var lookupCost = OperatorCostModel.CostKeyOrRidLookup(effectiveRows, totalPages, isOrdered: true, ctx);
                var combinedCost = new OperatorCost(
                    scanNode.Cost.IoCost + lookupCost.IoCost,
                    scanNode.Cost.CpuCost + lookupCost.CpuCost,
                    scanNode.Cost.SubtreeCost + lookupCost.SubtreeCost,
                    scanNode.Cost.MemoryGrantKb + lookupCost.MemoryGrantKb,
                    scanNode.Cost.SpillIoCost + lookupCost.SpillIoCost,
                    0.0,
                    scanNode.Cost.EffectiveSubtreeIoCost + lookupCost.EffectiveSubtreeIoCost);
                var lookupNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.KeyLookup,
                    $"Key Lookup ({table.QualifiedName})",
                    rows,
                    group.AverageRowBytes,
                    combinedCost,
                    [scanNode],
                    new PhysicalPlanMetadata(table, nci) { IsOrderedLookup = true })
                {
                    IsParallel = parallel,
                    ActiveRowGoal = hasRowGoal ? rowGoal : 0.0,
                };
                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(lookupNode, order, ColRefSet.Empty, parallel, IsBatchMode: false));
                continue;
            }

            var node = new PhysicalPlanNode(
                PhysicalOperatorKind.IndexScan,
                $"Index Scan ({nci.Name ?? table.QualifiedName})",
                rows,
                group.AverageRowBytes,
                cost,
                [],
                new PhysicalPlanMetadata(table, nci))
            {
                IsParallel = parallel,
                ActiveRowGoal = hasRowGoal ? rowGoal : 0.0,
            };
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(node, order, ColRefSet.Empty, parallel, IsBatchMode: false));
        }
    }

    private static List<string> ComputedOutputs(RelGet get) =>
    [
        .. get.ColumnBindings
            .Where(binding => get.OutputCols.Contains(binding.ColRef)
                && get.Table.Columns.Any(column => column.IsComputed
                    && !column.IsPersisted
                    && string.Equals(column.Name, binding.ColumnName, StringComparison.OrdinalIgnoreCase)))
            .Select(static binding => binding.ColumnName),
    ];
}
