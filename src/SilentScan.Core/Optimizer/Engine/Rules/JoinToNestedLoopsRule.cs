using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinToNestedLoopsRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinToNestedLoops";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        context.ForceLoop ? 30 : 12;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2)
        {
            return false;
        }

        if (context.ForceHash || context.ForceMerge)
        {
            if (!context.ForceLoop)
            {
                return false;
            }
        }

        return join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var outerReq = new RequiredProperties(context.RequiredProperties.RequiredOrder, parallel, context.RequiredProperties.RowGoal);
        var outerPlan = context.OptimizeChild(leftId, outerReq);
        if (outerPlan is null)
        {
            yield break;
        }

        var innerRowsPerExec = Math.Max(1.0, group.EstimatedRows / Math.Max(1.0, leftGroup.EstimatedRows));
        var distinctOuter = Math.Max(1.0, Math.Min(leftGroup.EstimatedRows, rightGroup.EstimatedRows));

        foreach (var indexSeekInner in TryBuildCorrelatedIndexSeekInner(join, rightGroup, outerPlan, leftGroup.EstimatedRows, distinctOuter, innerRowsPerExec, ctx, context.Memo.ColRefs))
        {
            var nlOpts = new NestedLoopsOptions(
                IsCorrelated: true,
                DistinctOuterKeys: distinctOuter,
                InnerRowsPerExecution: innerRowsPerExec,
                InnerRebindIoFactor: 1.0,
                InnerRewindIoFactor: 0.0);

            var nlCost = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(outerPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
                indexSeekInner.Cost,
                ctx,
                nlOpts);

            var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
            var nlNode = new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                $"Nested Loops ({join.Kind})",
                group.EstimatedRows,
                group.AverageRowBytes,
                nlCost,
                [outerPlan.Node, indexSeekInner],
                new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
            {
                IsParallel = parallel,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(nlNode, outerPlan.DeliveredOrder, outerPlan.EqualityBound, parallel, IsBatchMode: false));
        }

        var innerPlan = context.OptimizeChild(rightId, RequiredProperties.AnySerial);
        if (innerPlan is not null)
        {
            var nlOpts = new NestedLoopsOptions(
                IsCorrelated: join.IsApply || join.Predicates.Count > 0,
                DistinctOuterKeys: distinctOuter,
                InnerRowsPerExecution: innerRowsPerExec);

            var cost = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(outerPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
                innerPlan.Node.Cost,
                ctx,
                nlOpts);

            var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
            var nlNode = new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                $"Nested Loops ({join.Kind})",
                group.EstimatedRows,
                group.AverageRowBytes,
                cost,
                [outerPlan.Node, innerPlan.Node],
                new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
            {
                IsParallel = parallel,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(nlNode, outerPlan.DeliveredOrder, outerPlan.EqualityBound, parallel, IsBatchMode: false));
        }
    }

    private static IEnumerable<PhysicalPlanNode> TryBuildCorrelatedIndexSeekInner(
        RelJoin join,
        EngineGroup rightGroup,
        DeliveredPlan outerPlan,
        double outerRows,
        double distinctOuter,
        double innerRowsPerExec,
        CostModelContext ctx,
        ColRefTable colRefs)
    {
        if (join.Predicates.Count == 0 || rightGroup.SingleTable is not { } rightTable)
        {
            yield break;
        }

        var rightGet = FindBaseGet(rightGroup);
        if (rightGet is null)
        {
            yield break;
        }

        var eqJoinRightCols = join.Predicates
            .Where(p => p.Operator == ComparisonOperator.Equal)
            .Select(p => colRefs.Get(p.RightCol).BaseColumnName)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (eqJoinRightCols.Count == 0)
        {
            yield break;
        }

        var totalRows = Math.Max(1.0, rightGroup.BaseRows);
        var tablePages = EngineAccessHelper.EstimateTablePages(rightTable, totalRows);

        foreach (var index in rightTable.Indexes)
        {
            if (index.IsFiltered || !EngineAccessHelper.IsBTreeIndex(index) || index.KeyColumns.Count == 0)
            {
                continue;
            }

            if (!eqJoinRightCols.Contains(index.KeyColumns[0]))
            {
                continue;
            }

            var idxPages = EngineAccessHelper.EstimateIndexPages(rightTable, index, tablePages);
            var singleSeekCost = OperatorCostModel.CostRangeScanOrSeek(innerRowsPerExec, totalRows, idxPages, isSeek: true, ctx);
            var seekKind = index.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek;
            var seekDesc = $"{(index.IsClustered ? "Clustered Index Seek" : "Index Seek")} ({index.Name ?? rightTable.QualifiedName})";

            var seekNode = new PhysicalPlanNode(
                seekKind,
                seekDesc,
                innerRowsPerExec,
                rightGroup.AverageRowBytes,
                singleSeekCost,
                [],
                new PhysicalPlanMetadata(rightTable, index) { IsSeek = true });

            var covers = EngineAccessHelper.IndexCovers(rightTable, index, rightGet.OutputCols, colRefs);
            if (covers)
            {
                yield return seekNode;
                continue;
            }

            var lookupCost = OperatorCostModel.CostKeyOrRidLookup(innerRowsPerExec, tablePages, isOrdered: false, ctx);
            var lookupNode = new PhysicalPlanNode(
                PhysicalOperatorKind.KeyLookup,
                $"Key Lookup ({rightTable.QualifiedName})",
                innerRowsPerExec,
                rightGroup.AverageRowBytes,
                lookupCost,
                [],
                new PhysicalPlanMetadata(rightTable));

            var innerNlCost = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(seekNode.Cost, innerRowsPerExec, rightGroup.AverageRowBytes),
                lookupCost,
                ctx);
            yield return new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                "Nested Loops (Inner Join)",
                innerRowsPerExec,
                rightGroup.AverageRowBytes,
                innerNlCost,
                [seekNode, lookupNode],
                new PhysicalPlanMetadata(rightTable, index, JoinKind.Inner));
        }

        _ = outerPlan;
        _ = outerRows;
        _ = distinctOuter;
    }

    private static RelGet? FindBaseGet(EngineGroup group) =>
        group.Expressions.Select(e => e.Op).OfType<RelGet>().FirstOrDefault()
        ?? group.Expressions.Select(e => e.Op).OfType<RelSelect>().Select(s => s.Child).OfType<RelGet>().FirstOrDefault();
}
