using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class PullProjectOverTopRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "PullProjectOverTop";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.Search0 | EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 11;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelTop || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Expressions.Any(e => e.Op is RelProject proj
            && e.ChildGroupIds.Count == 1
            && IsPurePassThroughProjection(proj));
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var top = (RelTop)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var childExpr in childGroup.Expressions)
        {
            if (childExpr.Op is not RelProject proj
                || childExpr.ChildGroupIds.Count != 1
                || !IsPurePassThroughProjection(proj))
            {
                continue;
            }

            var pushedTop = top with { Child = new RelConstTableGet(0, EquatableList<ColRefId>.Empty) };
            var newTopGroupId = context.Memo.InsertRelOpWithChild(pushedTop, childExpr.ChildGroupIds[0], context.CeOptions);
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(proj, EquatableList.Of(newTopGroupId)));
        }
    }

    private static bool IsPurePassThroughProjection(RelProject proj) =>
        proj.Assignments.All(a => a.Expression is ScaColRef);
}
