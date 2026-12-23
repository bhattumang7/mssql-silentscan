using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SortToPhysicalSortRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SortToPhysicalSort";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSort && expr.ChildGroupIds.Count == 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sort = (RelSort)expr.Op;
        var childId = expr.ChildGroupIds[0];

        if (context.RequiredProperties.RowGoal > 0.0)
        {
            var streamingPlan = context.OptimizeChild(
                childId,
                context.PassBitmaps(context.ForInput(new RequiredProperties(
                    sort.OrderBy,
                    context.RequiredProperties.Parallel,
                    context.RequiredProperties.RowGoal,
                    Context: context.RequiredProperties.Context), PhysicalOperatorKind.Filter)));
            if (streamingPlan is not null && streamingPlan.Node.Kind != PhysicalOperatorKind.Sort)
            {
                yield return EngineSubstitute.FromPhysical(streamingPlan);
                yield break;
            }
        }

        var childPlan = context.OptimizeChild(
            childId,
            context.PassBitmaps(context.ForInput(new RequiredProperties(
                sort.OrderBy,
                context.RequiredProperties.Parallel,
                RowGoal: 0.0,
                Context: context.RequiredProperties.Context), PhysicalOperatorKind.Filter)));
        if (childPlan is not null)
        {
            yield return EngineSubstitute.FromPhysical(childPlan);
        }
    }
}
