using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class PushTopBelowUnionAllRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "PushTopBelowUnionAll";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.Search0 | EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 10;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelTop { ConstantCount: > 0, Percent: null, Offset: null, WithTies: false } || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Expressions.Any(e => e.Op is RelUnionAll && e.ChildGroupIds.Count == 2);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var top = (RelTop)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var childExpr in childGroup.Expressions)
        {
            if (childExpr.Op is not RelUnionAll union || childExpr.ChildGroupIds.Count != 2)
            {
                continue;
            }

            var armTop = top with { Child = new RelConstTableGet(0, EquatableList<ColRefId>.Empty) };
            var leftTopId = context.Memo.InsertRelOpWithChild(armTop, childExpr.ChildGroupIds[0], context.CeOptions);
            var rightTopId = context.Memo.InsertRelOpWithChild(armTop, childExpr.ChildGroupIds[1], context.CeOptions);
            var unionGroupId = context.Memo.InsertUnionAllGroup(union, leftTopId, rightTopId, context.CeOptions);

            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(top, EquatableList.Of(unionGroupId)));
        }
    }
}
