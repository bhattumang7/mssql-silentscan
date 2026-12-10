using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class GetToScanRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "GetToScan";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.TrivialPlan | EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 10;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelGet get && get.TableHints?.ForceSeek != true;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var get = (RelGet)expr.Op;
        var table = get.Table;
        var group = context.Group;
        var rows = Math.Max(1.0, group.EstimatedRows);
        var totalRows = Math.Max(rows, group.BaseRows);
        var totalPages = EngineAccessHelper.EstimateTablePages(table, totalRows);
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var clustered = table.Indexes.FirstOrDefault(i => i.IsClustered && EngineAccessHelper.IsBTreeIndex(i));
        if (clustered is not null && EngineAccessHelper.IsIndexAllowedByHints(clustered, get.TableHints))
        {
            var cPages = EngineAccessHelper.EstimateIndexPages(table, clustered, totalPages);
            var cost = OperatorCostModel.CostRangeScanOrSeek(rows, totalRows, cPages, isSeek: false, ctx);
            var order = EngineAccessHelper.GetIndexOrder(clustered, get.ColumnBindings);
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
            };
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(node, order, ColRefSet.Empty, parallel, IsBatchMode: false));
        }
        else if (clustered is null && get.TableHints?.ForcedIndexes is not { Count: > 0 })
        {
            var cost = OperatorCostModel.CostRangeScanOrSeek(rows, totalRows, totalPages, isSeek: false, ctx);
            var node = new PhysicalPlanNode(
                PhysicalOperatorKind.TableScan,
                $"Table Scan ({table.QualifiedName})",
                rows,
                group.AverageRowBytes,
                cost,
                [],
                new PhysicalPlanMetadata(table))
            {
                IsParallel = parallel,
            };
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: false));
        }

        foreach (var nci in table.Indexes)
        {
            if (nci.IsClustered || nci.IsFiltered || !EngineAccessHelper.IsBTreeIndex(nci))
            {
                continue;
            }

            if (!EngineAccessHelper.IsIndexAllowedByHints(nci, get.TableHints))
            {
                continue;
            }

            if (!EngineAccessHelper.IndexCovers(table, nci, get.OutputCols, context.Memo.ColRefs))
            {
                continue;
            }

            var nciPages = EngineAccessHelper.EstimateIndexPages(table, nci, totalPages);
            var cost = OperatorCostModel.CostRangeScanOrSeek(rows, totalRows, nciPages, isSeek: false, ctx);
            var order = EngineAccessHelper.GetIndexOrder(nci, get.ColumnBindings);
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
            };
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(node, order, ColRefSet.Empty, parallel, IsBatchMode: false));
        }
    }
}
