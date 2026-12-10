using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SortToPhysicalSortRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SortToPhysicalSort";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.TrivialPlan | EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 10;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSort && expr.ChildGroupIds.Count == 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sort = (RelSort)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var required = new RequiredProperties(
            sort.OrderBy,
            context.RequiredProperties.Parallel,
            context.RequiredProperties.RowGoal);

        var childPlan = context.OptimizeChild(childId, required);
        if (childPlan is not null)
        {
            yield return EngineSubstitute.FromPhysical(childPlan);
        }
    }
}
