using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SelectToIndexSeekRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SelectToIndexSeek";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.TrivialPlan | EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 15;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSelect && expr.ChildGroupIds.Count == 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sel = (RelSelect)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var childGroup = context.Memo.GetGroup(childId);
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var getExpr = childGroup.Expressions.FirstOrDefault(e => e.Op is RelGet);
        var forceSeek = (getExpr?.Op as RelGet)?.TableHints?.ForceSeek == true;

        if (!forceSeek)
        {
            var childGoal = context.RequiredProperties.RowGoal > 0.0
                ? PhysicalProperties.CalculateChildRowGoal(childGroup.EstimatedRows, group.EstimatedRows, context.RequiredProperties.RowGoal)
                : 0.0;
            var childPlan = context.OptimizeChild(
                childId,
                new RequiredProperties(context.RequiredProperties.RequiredOrder, parallel, childGoal));
            if (childPlan is not null)
            {
                var filterInRows = childGoal > 0.0 && childGoal < childGroup.EstimatedRows
                    ? childGoal
                    : childGroup.EstimatedRows;
                var filterCost = OperatorCostModel.CostFilter(childPlan.Node.Cost, filterInRows, ctx);
                var filterPred = EngineCardinalityBridge.ToFilterPredicate(sel.Predicate, context.Memo.ColRefs);
                var filterNode = childPlan.Node.Kind is PhysicalOperatorKind.ClusteredIndexScan
                    or PhysicalOperatorKind.TableScan
                    or PhysicalOperatorKind.IndexScan
                    ? new PhysicalPlanNode(
                        childPlan.Node.Kind,
                        childPlan.Node.Description,
                        group.EstimatedRows,
                        childPlan.Node.AverageRowBytes,
                        filterCost,
                        childPlan.Node.Children,
                        childPlan.Node.Details with { Predicate = filterPred })
                    {
                        IsParallel = childPlan.Node.IsParallel,
                        IsBatchMode = childPlan.Node.IsBatchMode,
                        ActiveRowGoal = childPlan.Node.ActiveRowGoal,
                        DeliveredOrder = childPlan.Node.DeliveredOrder,
                        EqualityBoundColumns = childPlan.Node.EqualityBoundColumns,
                    }
                    : new PhysicalPlanNode(
                        PhysicalOperatorKind.Filter,
                        "Filter",
                        group.EstimatedRows,
                        group.AverageRowBytes,
                        filterCost,
                        [childPlan.Node],
                        new PhysicalPlanMetadata() { Predicate = filterPred })
                    {
                        IsParallel = parallel,
                    };
                yield return EngineSubstitute.FromPhysical(
                    childPlan with { Node = filterNode });
            }
        }

        if (getExpr?.Op is not RelGet get || get.TableHints?.ForceScan == true)
        {
            yield break;
        }

        var table = get.Table;
        var totalRows = Math.Max(1.0, group.BaseRows);
        var tablePages = EngineAccessHelper.EstimateTablePages(table, totalRows);

        foreach (var index in table.Indexes)
        {
            if (index.IsFiltered || !EngineAccessHelper.IsBTreeIndex(index) || index.KeyColumns.Count == 0)
            {
                continue;
            }

            if (!EngineAccessHelper.IsIndexAllowedByHints(index, get.TableHints))
            {
                continue;
            }

            var (seekPred, residualPred, eqBound) = EngineAccessHelper.SplitSargablePredicate(
                index,
                sel.Predicate,
                get.ColumnBindings,
                context.Memo.ColRefs,
                context.CeOptions.EffectiveCompatibilityLevel);
            if (seekPred is null)
            {
                continue;
            }

            var leadingBinding = get.ColumnBindings.FirstOrDefault(b => string.Equals(b.ColumnName, index.KeyColumns[0], StringComparison.OrdinalIgnoreCase));
            if (leadingBinding is not null
                && ScalarTypeBinder.HasPlanAffectingImplicitConvertOnColumn(seekPred, leadingBinding.ColRef, context.Memo.ColRefs, context.CeOptions.EffectiveCompatibilityLevel, context.Memo.Catalog))
            {
                continue;
            }

            var seekSel = EngineCardinalityBridge.EstimateSelectivity(table, seekPred, context.Memo.ColRefs, context.CeOptions);
            var seekRows = CardinalityConstants.ApplyRowFloor(totalRows * seekSel, context.CeOptions.DisableOneRowFloor);
            var idxPages = EngineAccessHelper.EstimateIndexPages(table, index, tablePages);
            var seekCost = OperatorCostModel.CostRangeScanOrSeek(seekRows, totalRows, idxPages, isSeek: true, ctx);
            var order = EngineAccessHelper.GetIndexOrder(index, get.ColumnBindings);
            var covers = EngineAccessHelper.IndexCovers(table, index, get.OutputCols, context.Memo.ColRefs);

            var seekKind = index.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek;
            var seekDesc = $"{(index.IsClustered ? "Clustered Index Seek" : "Index Seek")} ({index.Name ?? table.QualifiedName})";

            var seekNode = new PhysicalPlanNode(
                seekKind,
                seekDesc,
                residualPred is null ? group.EstimatedRows : seekRows,
                group.AverageRowBytes,
                seekCost,
                [],
                new PhysicalPlanMetadata(table, index) { IsSeek = true, ResidualCoveredByIndex = covers })
            {
                IsParallel = parallel,
            };

            if (covers)
            {
                if (residualPred is not null)
                {
                    var resCost = OperatorCostModel.CostFilter(seekNode.Cost, seekRows, ctx);
                    seekNode = seekNode with
                    {
                        EstimatedRows = group.EstimatedRows,
                        Cost = resCost,
                    };
                }

                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(seekNode, order, eqBound, parallel, IsBatchMode: false));
                continue;
            }

            var lookupCost = OperatorCostModel.CostKeyOrRidLookup(seekRows, tablePages, isOrdered: false, ctx);
            var lookupNode = new PhysicalPlanNode(
                PhysicalOperatorKind.KeyLookup,
                $"Key Lookup ({table.QualifiedName})",
                seekRows,
                group.AverageRowBytes,
                lookupCost,
                [],
                new PhysicalPlanMetadata(table));

            var nlCost = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(seekNode.Cost, seekRows, group.AverageRowBytes),
                lookupCost,
                ctx);
            var nlNode = new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                "Nested Loops (Inner Join)",
                group.EstimatedRows,
                group.AverageRowBytes,
                nlCost,
                [seekNode, lookupNode],
                new PhysicalPlanMetadata(table, index, JoinKind.Inner))
            {
                IsParallel = parallel,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(nlNode, order, eqBound, parallel, IsBatchMode: false));
        }
    }
}
