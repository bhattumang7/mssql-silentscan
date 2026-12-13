using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class RedundantDistinctRemovalRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "RedundantDistinctRemoval";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 15;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelGroupBy { HasAggregateExpressions: false, HasGroupingSets: false, GroupByCols.Count: > 0 } gb
            || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Properties.HasUniqueKey(ColRefSet.From(gb.GroupByCols));
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        foreach (var childExpr in childGroup.Expressions)
        {
            yield return EngineSubstitute.FromLogical(childExpr);
        }
    }
}
