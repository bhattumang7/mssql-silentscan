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

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public Action<IndexStrategyState>? StrategyBuilt { get; set; }

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 15;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSelect && expr.ChildGroupIds.Count == 1;

    public static IndexStrategyState? BuildStrategy(EngineGroupExpr expr, EngineRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(context);

        var sel = (RelSelect)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        if (childGroup.Expressions.Select(static child => child.Op).OfType<RelGet>().FirstOrDefault() is not { } get)
        {
            return null;
        }

        var input = IndexStrategyInputFactory.TryCreate(new IndexStrategyFactoryRequest(
            childGroup,
            context.Memo.ColRefs,
            [sel.Predicate],
            get.OutputCols,
            IndexStrategyInputFactory.Context(context.CeOptions, context.Memo.Catalog))
        {
            CeOptions = context.CeOptions,
            RequiredOrder = context.RequiredProperties.RequiredOrder,
            Selectivity = context.Group.EstimatedRows,
        });
        return input is null ? null : IndexStrategyConstructor.Construct(input);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (StrategyBuilt is { } built && BuildStrategy(expr, context) is { } strategy)
        {
            built(strategy);
        }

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
                var foldsIntoScan = childPlan.Node.Kind is PhysicalOperatorKind.ClusteredIndexScan
                    or PhysicalOperatorKind.TableScan
                    or PhysicalOperatorKind.IndexScan
                    && childPlan.Node.Details.Predicate is null;
                var predicateUnits = foldsIntoScan && childGoal <= 0.0 ? ScanPredicateCost.TryUnits(sel.Predicate) : null;
                var baseLines = childPlan.Node.Cost.Lines;
                var foldedLines = predicateUnits is { } units && baseLines is not null
                    ? baseLines.WithCard(group.EstimatedRows)?.WithPredicateCpu(ScanPredicateCost.PerExecutionCpu(baseLines.RowsRead, units))
                    : null;
                var filterCost = foldedLines is not null
                    ? childPlan.Node.Cost with { SubtreeCost = foldedLines.Displayed().InitialAtGoal(0.0), Lines = foldedLines }
                    : OperatorCostModel.CostFilter(childPlan.Node.Cost, filterInRows, ctx, outputRows: group.EstimatedRows);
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
                    && childPlan.Node.Details.Predicate is null
                    ? new PhysicalPlanNode(
                        childPlan.Node.Kind,
                        childPlan.Node.Description,
                        group.EstimatedRows,
                        childPlan.Node.AverageRowBytes,
                        filterCost,
                        childPlan.Node.Children,
                        childPlan.Node.Details with
                        {
                            Predicate = filterPred,
                            HeapScanAlternate = foldedLines is not null ? WithFoldedCard(childPlan.Node.Details.HeapScanAlternate, group.EstimatedRows, predicateUnits!.Value) : childPlan.Node.Details.HeapScanAlternate,
                        })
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

        if (!EngineAccessHelper.TryBuildSeekRuleContext(expr, context, out var seekCtx))
        {
            yield break;
        }

        var get = seekCtx.Get;
        foreach (var index in get.Table.Indexes)
        {
            if (index.IsFiltered
                || !EngineAccessHelper.IsBTreeIndex(index)
                || index.KeyColumns.Count == 0
                || !EngineAccessHelper.IsIndexAllowedByHints(index, get.TableHints))
            {
                continue;
            }

            if (EngineAccessHelper.TryBuildIndexSeekDeliveredPlan(index, seekCtx, get.OutputCols, context) is { } delivered)
            {
                yield return EngineSubstitute.FromPhysical(delivered);
            }
        }
    }

    private static PhysicalPlanNode? WithFoldedCard(PhysicalPlanNode? alternate, double rows, double predicateUnits)
    {
        if (alternate?.Cost.Lines is not { } baseLines)
        {
            return alternate;
        }

        var lines = baseLines.WithCard(rows)?.WithPredicateCpu(ScanPredicateCost.PerExecutionCpu(baseLines.RowsRead, predicateUnits));
        if (lines is null)
        {
            return alternate;
        }

        return alternate with
        {
            EstimatedRows = rows,
            Cost = alternate.Cost with { SubtreeCost = lines.Displayed().InitialAtGoal(0.0), Lines = lines },
        };
    }
}
