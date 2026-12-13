using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class MergeStackedSelectsRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "MergeStackedSelects";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 13;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelSelect || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Expressions.Any(e => e.Op is RelSelect && e.ChildGroupIds.Count == 1);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var outerSel = (RelSelect)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var innerExpr in childGroup.Expressions)
        {
            if (innerExpr.Op is not RelSelect innerSel || innerExpr.ChildGroupIds.Count != 1)
            {
                continue;
            }

            var mergedPred = new ScaLogical(
                LogicalBoolOp.And,
                EquatableList.Of(innerSel.Predicate, outerSel.Predicate));
            var mergedSel = new RelSelect(innerSel.Child, mergedPred);
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(mergedSel, innerExpr.ChildGroupIds));
        }
    }
}
