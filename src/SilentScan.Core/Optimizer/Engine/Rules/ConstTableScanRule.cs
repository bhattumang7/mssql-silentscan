using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class ConstTableScanRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "ConstTableScan";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.TrivialPlan | EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 20;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) => expr.Op is RelConstTableGet;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var group = context.Group;
        var cost = new OperatorCost(0.0, CostConstants.ComputeScalarCpuPerRow, CostConstants.ComputeScalarCpuPerRow);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.TableScan,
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
