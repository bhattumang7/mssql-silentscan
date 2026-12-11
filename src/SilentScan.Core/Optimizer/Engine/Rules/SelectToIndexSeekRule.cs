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
                var selEqBound = EngineAccessHelper.ExtractEqualityBoundColumns(sel.Predicate, childGroup.Properties.OutputCols);
                var mergedEqBound = childPlan.EqualityBound.Union(selEqBound);
                HashSet<string>? mergedEqNames = null;
                if (childPlan.Node.EqualityBoundColumns is not null || !mergedEqBound.IsEmpty)
                {
                    mergedEqNames = new HashSet<string>(
                        childPlan.Node.EqualityBoundColumns ?? Enumerable.Empty<string>(),
                        StringComparer.OrdinalIgnoreCase);
                    foreach (var id in selEqBound.ToList())
                    {
                        mergedEqNames.Add(context.Memo.ColRefs.Get(id).BaseColumnName ?? context.Memo.ColRefs.Get(id).DebugName);
                    }
                }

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
                        EqualityBoundColumns = mergedEqNames,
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
                        EqualityBoundColumns = mergedEqNames,
                    };
                yield return EngineSubstitute.FromPhysical(
                    childPlan with { Node = filterNode, EqualityBound = mergedEqBound });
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

            if (EngineAccessHelper.HasPlanAffectingImplicitConvertOnSeekKeys(
                index,
                seekPred,
                get.ColumnBindings,
                context.Memo.ColRefs,
                context.CeOptions.EffectiveCompatibilityLevel,
                context.Memo.Catalog))
            {
                continue;
            }

            var seekSel = EngineCardinalityBridge.EstimateSelectivity(table, seekPred, context.Memo.ColRefs, context.CeOptions);
            var seekRows = CardinalityConstants.ApplyRowFloor(totalRows * seekSel, context.CeOptions.DisableOneRowFloor);
            var order = EngineAccessHelper.GetIndexOrder(index, get.ColumnBindings);
            var planNode = EngineAccessHelper.BuildIndexSeekPlan(
                table,
                index,
                get.OutputCols,
                seekPred,
                residualPred,
                totalRows,
                seekRows,
                group.EstimatedRows,
                group.AverageRowBytes,
                tablePages,
                parallel,
                ctx,
                context.Memo.ColRefs);

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(planNode, order, eqBound, parallel, IsBatchMode: false));
        }
    }
}
