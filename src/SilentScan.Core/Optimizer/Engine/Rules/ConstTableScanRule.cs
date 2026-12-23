using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class ConstTableScanRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "ConstTableScan";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) => expr.Op is RelConstTableGet;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var group = context.Group;
        var cost = OperatorCostModel.CostConstantScan(group.EstimatedRows, context.CostContext);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.ConstantScan,
            "Constant Scan",
            group.EstimatedRows,
            group.AverageRowBytes,
            cost,
            [],
            new PhysicalPlanMetadata());
        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, IsParallel: false, IsBatchMode: false));
    }
}
