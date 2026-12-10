using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SelectPushThroughJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SelectPushThroughJoin";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStage Stages => EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 11;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelSelect sel || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        var used = sel.Predicate.UsedColRefs();
        return !used.IsEmpty && childGroup.Expressions.Any(e => e.Op is RelJoin { Kind: JoinKind.Inner } && e.ChildGroupIds.Count == 2);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sel = (RelSelect)expr.Op;
        var used = sel.Predicate.UsedColRefs();
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var joinExpr in childGroup.Expressions)
        {
            if (joinExpr.Op is not RelJoin { Kind: JoinKind.Inner } join || joinExpr.ChildGroupIds.Count != 2)
            {
                continue;
            }

            var leftId = joinExpr.ChildGroupIds[0];
            var rightId = joinExpr.ChildGroupIds[1];
            var leftCols = context.Memo.GetGroup(leftId).Properties.OutputCols;
            var rightCols = context.Memo.GetGroup(rightId).Properties.OutputCols;

            if (used.IsSubsetOf(leftCols) && !used.Overlaps(rightCols))
            {
                var pushedLeft = new RelSelect(join.Left, sel.Predicate);
                var newLeftId = context.Memo.CreateOrGetSelectGroup(leftId, pushedLeft, context.CeOptions);
                var newJoin = join with { Left = pushedLeft };
                yield return EngineSubstitute.FromLogical(
                    new EngineGroupExpr(newJoin, EquatableList.Of(newLeftId, rightId)));
            }
            else if (used.IsSubsetOf(rightCols) && !used.Overlaps(leftCols))
            {
                var pushedRight = new RelSelect(join.Right, sel.Predicate);
                var newRightId = context.Memo.CreateOrGetSelectGroup(rightId, pushedRight, context.CeOptions);
                var newJoin = join with { Right = pushedRight };
                yield return EngineSubstitute.FromLogical(
                    new EngineGroupExpr(newJoin, EquatableList.Of(leftId, newRightId)));
            }
        }
    }
}
