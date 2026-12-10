using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SequenceProjectToWindowRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SequenceProjectToWindow";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 10;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSequenceProject && expr.ChildGroupIds.Count == 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var seq = (RelSequenceProject)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var reqKeys = new List<ColRefSortKey>(seq.PartitionByCols.Count + seq.OrderBy.Count);
        foreach (var p in seq.PartitionByCols)
        {
            reqKeys.Add(new ColRefSortKey(p));
        }

        foreach (var o in seq.OrderBy)
        {
            reqKeys.Add(o);
        }

        var sortOrder = EquatableList.From(reqKeys);
        var childPlan = context.OptimizeChild(childId, new RequiredProperties(sortOrder, parallel));
        if (childPlan is null)
        {
            yield break;
        }

        var cost = OperatorCostModel.CostComputeScalar(childPlan.Node.Cost, group.EstimatedRows, ctx);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.Filter,
            "Sequence Project (Window)",
            group.EstimatedRows,
            group.AverageRowBytes,
            cost,
            [childPlan.Node],
            new PhysicalPlanMetadata())
        {
            IsParallel = parallel,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, sortOrder, childPlan.EqualityBound, parallel, IsBatchMode: false));
    }
}
