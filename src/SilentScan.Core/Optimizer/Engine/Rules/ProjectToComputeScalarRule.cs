using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class ProjectToComputeScalarRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "ProjectToComputeScalar";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.TrivialPlan | EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 10;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelProject && expr.ChildGroupIds.Count == 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var proj = (RelProject)expr.Op;
        var childPlan = context.OptimizeChild(expr.ChildGroupIds[0], context.RequiredProperties);
        if (childPlan is null)
        {
            yield break;
        }

        if (proj.Assignments.Count == 0)
        {
            yield return EngineSubstitute.FromPhysical(childPlan);
            yield break;
        }

        var cost = OperatorCostModel.CostComputeScalar(childPlan.Node.Cost, childPlan.Node.EstimatedRows, context.CostContext);
        var node = childPlan.Node with { Cost = cost };
        yield return EngineSubstitute.FromPhysical(childPlan with { Node = node });
    }
}
