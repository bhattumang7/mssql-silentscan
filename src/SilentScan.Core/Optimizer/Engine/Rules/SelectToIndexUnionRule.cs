using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SelectToIndexUnionRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SelectToIndexUnion";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.Search1 | EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 11;

    public static int MaxOrArms(int compatibilityLevel) => compatibilityLevel >= 160 ? 100 : 16;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSelect { Predicate: ScaLogical { Operator: LogicalBoolOp.Or } }
        && expr.ChildGroupIds.Count == 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sel = (RelSelect)expr.Op;
        var orPred = (ScaLogical)sel.Predicate;
        var arms = FlattenOrArms(orPred);
        var maxArms = MaxOrArms(context.CeOptions.EffectiveCompatibilityLevel);
        if (arms.Count < 2 || arms.Count > maxArms)
        {
            yield break;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        var getExpr = childGroup.Expressions.FirstOrDefault(e => e.Op is RelGet);
        if (getExpr?.Op is not RelGet get || get.TableHints?.ForceScan == true)
        {
            yield break;
        }

        var table = get.Table;
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };
        var totalRows = Math.Max(1.0, group.BaseRows);
        var tablePages = EngineAccessHelper.EstimateTablePages(table, totalRows);

        var armPlans = new List<PhysicalPlanNode>(arms.Count);
        var totalArmRows = 0.0;
        var allCovered = true;

        var allArmCols = ColRefSet.Empty;
        foreach (var arm in arms)
        {
            allArmCols = allArmCols.Union(arm.UsedColRefs());
        }

        foreach (var arm in arms)
        {
            var armUsed = arm.UsedColRefs();
            var armRequiredCols = get.OutputCols
                .Where(c => !allArmCols.Contains(c) || armUsed.Contains(c))
                .ToList();
            PhysicalPlanNode? bestArm = null;
            var bestArmCovered = false;
            foreach (var index in table.Indexes)
            {
                if (index.IsFiltered || !EngineAccessHelper.IsBTreeIndex(index) || index.KeyColumns.Count == 0
                    || !EngineAccessHelper.IsIndexAllowedByHints(index, get.TableHints))
                {
                    continue;
                }

                var (seekPred, residualPred, _) = EngineAccessHelper.SplitSargablePredicate(
                    index,
                    arm,
                    get.ColumnBindings,
                    context.Memo.ColRefs,
                    context.CeOptions.EffectiveCompatibilityLevel);
                if (seekPred is null
                    || EngineAccessHelper.HasPlanAffectingImplicitConvertOnSeekKeys(
                        index,
                        seekPred,
                        get.ColumnBindings,
                        context.Memo.ColRefs,
                        context.CeOptions.EffectiveCompatibilityLevel,
                        context.Memo.Catalog))
                {
                    continue;
                }

                var armSel = EngineCardinalityBridge.EstimateSelectivity(table, seekPred, context.Memo.ColRefs, context.CeOptions);
                var armSeekRows = CardinalityConstants.ApplyRowFloor(totalRows * armSel, context.CeOptions.DisableOneRowFloor);
                var idxPages = EngineAccessHelper.EstimateIndexPages(table, index, tablePages);
                var armCost = OperatorCostModel.CostRangeScanOrSeek(armSeekRows, totalRows, idxPages, isSeek: true, ctx);
                var armOutRows = armSeekRows;
                if (residualPred is not null)
                {
                    armCost = OperatorCostModel.CostFilter(armCost, armSeekRows, ctx);
                    var fullSel = EngineCardinalityBridge.EstimateSelectivity(table, arm, context.Memo.ColRefs, context.CeOptions);
                    armOutRows = CardinalityConstants.ApplyRowFloor(totalRows * fullSel, context.CeOptions.DisableOneRowFloor);
                }

                if (bestArm is null || armCost.SubtreeCost < bestArm.Cost.SubtreeCost)
                {
                    bestArmCovered = EngineAccessHelper.IndexCovers(table, index, armRequiredCols, context.Memo.ColRefs);
                    var kind = index.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek;
                    var armFilterPred = EngineCardinalityBridge.ToFilterPredicate(arm, context.Memo.ColRefs);
                    var seekFilterPred = EngineCardinalityBridge.ToFilterPredicate(seekPred, context.Memo.ColRefs);
                    var resFilterPred = residualPred is not null
                        ? EngineCardinalityBridge.ToFilterPredicate(residualPred, context.Memo.ColRefs)
                        : null;
                    bestArm = new PhysicalPlanNode(
                        kind,
                        $"{(index.IsClustered ? "Clustered Index Seek" : "Index Seek")} ({index.Name ?? table.QualifiedName})",
                        armOutRows,
                        group.AverageRowBytes,
                        armCost,
                        [],
                        new PhysicalPlanMetadata(table, index)
                        {
                            IsSeek = true,
                            Predicate = armFilterPred,
                            SeekPredicate = seekFilterPred,
                            ResidualPredicate = resFilterPred,
                            ResidualCoveredByIndex = bestArmCovered,
                        });
                }
            }

            if (bestArm is null)
            {
                yield break;
            }

            allCovered &= bestArmCovered;
            armPlans.Add(bestArm);
            totalArmRows += bestArm.EstimatedRows;
        }

        var concatCost = EngineAccessHelper.CombineConcatCosts(armPlans, isMergeConcat: false, totalArmRows);
        var concatNode = new PhysicalPlanNode(
            PhysicalOperatorKind.Concatenation,
            "Concatenation",
            totalArmRows,
            group.AverageRowBytes,
            concatCost,
            armPlans,
            new PhysicalPlanMetadata())
        {
            IsParallel = parallel,
        };

        var dedupCost = OperatorCostModel.CostSort(concatNode.Cost, totalArmRows, group.AverageRowBytes, ctx);
        var dedupNode = new PhysicalPlanNode(
            PhysicalOperatorKind.Sort,
            "Sort (Distinct Sort)",
            group.EstimatedRows,
            group.AverageRowBytes,
            dedupCost,
            [concatNode],
            new PhysicalPlanMetadata())
        {
            IsParallel = parallel,
        };

        if (allCovered)
        {
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(dedupNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: false));
            yield break;
        }

        var lookupCost = OperatorCostModel.CostKeyOrRidLookup(group.EstimatedRows, tablePages, isOrdered: false, ctx);
        var lookupNode = new PhysicalPlanNode(
            PhysicalOperatorKind.KeyLookup,
            $"Key Lookup ({table.QualifiedName})",
            group.EstimatedRows,
            group.AverageRowBytes,
            lookupCost,
            [],
            new PhysicalPlanMetadata(table));
        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(dedupNode.Cost, group.EstimatedRows, group.AverageRowBytes),
            lookupCost,
            ctx);
        var nlNode = new PhysicalPlanNode(
            PhysicalOperatorKind.NestedLoopsJoin,
            "Nested Loops (Inner Join)",
            group.EstimatedRows,
            group.AverageRowBytes,
            nlCost,
            [dedupNode, lookupNode],
            new PhysicalPlanMetadata(table, JoinKind: JoinKind.Inner))
        {
            IsParallel = parallel,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(nlNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: false));
    }

    private static List<ScalarOp> FlattenOrArms(ScaLogical orPred)
    {
        var arms = new List<ScalarOp>();
        void Collect(ScalarOp op)
        {
            if (op is ScaLogical { Operator: LogicalBoolOp.Or } nested)
            {
                foreach (var c in nested.Children)
                {
                    Collect(c);
                }

                return;
            }

            arms.Add(op);
        }

        Collect(orPred);
        return arms;
    }
}
