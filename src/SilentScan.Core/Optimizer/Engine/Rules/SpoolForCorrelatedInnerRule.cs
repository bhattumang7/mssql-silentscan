using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SpoolForCorrelatedInnerRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SpoolForCorrelatedInner";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 9;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2)
        {
            return false;
        }

        if ((context.ForceHash || context.ForceMerge) && !context.ForceLoop)
        {
            return false;
        }

        return join.Kind is JoinKind.Inner or JoinKind.LeftOuter && (join.IsApply || join.Predicates.Count > 0);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);

        var distinctOuter = Math.Max(1.0, Math.Min(leftGroup.EstimatedRows, rightGroup.EstimatedRows));
        if (leftGroup.EstimatedRows <= distinctOuter * 2.0)
        {
            yield break;
        }

        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var outerPlan = context.OptimizeChild(leftId, new RequiredProperties(context.RequiredProperties.RequiredOrder, parallel));
        var innerPlan = context.OptimizeChild(rightId, RequiredProperties.AnySerial);
        if (outerPlan is null || innerPlan is null)
        {
            yield break;
        }

        var innerRowsPerExec = Math.Max(1.0, group.EstimatedRows / Math.Max(1.0, leftGroup.EstimatedRows));
        var numCols = Math.Max(1, rightGroup.Properties.OutputCols.Count);
        var spoolCost = OperatorCostModel.CostTableSpool(innerPlan.Node.Cost, innerRowsPerExec, rightGroup.AverageRowBytes, numCols, ctx);
        var spoolNode = new PhysicalPlanNode(
            PhysicalOperatorKind.TableSpool,
            "Table Spool (Lazy Spool)",
            innerRowsPerExec,
            rightGroup.AverageRowBytes,
            spoolCost,
            [innerPlan.Node],
            new PhysicalPlanMetadata());

        var nlOpts = new NestedLoopsOptions(
            IsCorrelated: true,
            DistinctOuterKeys: distinctOuter,
            InnerRowsPerExecution: innerRowsPerExec,
            InnerRebindIoFactor: 1.0,
            InnerRewindIoFactor: 0.0);
        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(outerPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
            spoolCost,
            ctx,
            nlOpts);

        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
        var nlNode = new PhysicalPlanNode(
            PhysicalOperatorKind.NestedLoopsJoin,
            $"Nested Loops ({join.Kind})",
            group.EstimatedRows,
            group.AverageRowBytes,
            nlCost,
            [outerPlan.Node, spoolNode],
            new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
        {
            IsParallel = parallel,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(nlNode, outerPlan.DeliveredOrder, outerPlan.EqualityBound, parallel, IsBatchMode: false));
    }
}
