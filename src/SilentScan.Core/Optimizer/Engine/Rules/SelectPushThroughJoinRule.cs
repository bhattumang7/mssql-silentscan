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
        return !used.IsEmpty && childGroup.Expressions.Any(e =>
            e.Op is RelJoin { Kind: JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi }
            && e.ChildGroupIds.Count == 2);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sel = (RelSelect)expr.Op;
        var conjuncts = new List<ScalarOp>();
        ScalarOp.CollectConjuncts(sel.Predicate, conjuncts);
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var joinExpr in childGroup.Expressions)
        {
            if (joinExpr.Op is not RelJoin { Kind: JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi } join
                || joinExpr.ChildGroupIds.Count != 2)
            {
                continue;
            }

            var leftId = joinExpr.ChildGroupIds[0];
            var rightId = joinExpr.ChildGroupIds[1];
            var leftCols = context.Memo.GetGroup(leftId).Properties.OutputCols;
            var rightCols = context.Memo.GetGroup(rightId).Properties.OutputCols;

            var leftPush = new List<ScalarOp>();
            var rightPush = new List<ScalarOp>();
            var keepAbove = new List<ScalarOp>();

            foreach (var c in conjuncts)
            {
                var used = c.UsedColRefs();
                if (!used.IsEmpty && used.IsSubsetOf(leftCols) && !used.Overlaps(rightCols)
                    && join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi)
                {
                    leftPush.Add(c);
                }
                else if (!used.IsEmpty && used.IsSubsetOf(rightCols) && !used.Overlaps(leftCols)
                    && join.Kind is JoinKind.Inner or JoinKind.RightOuter)
                {
                    rightPush.Add(c);
                }
                else
                {
                    keepAbove.Add(c);
                }
            }

            if (leftPush.Count == 0 && rightPush.Count == 0)
            {
                continue;
            }

            var newLeftId = leftId;
            var newLeftOp = join.Left;
            if (leftPush.Count > 0)
            {
                var pushedLeft = new RelSelect(join.Left, Combine(leftPush));
                newLeftId = context.Memo.CreateOrGetSelectGroup(leftId, pushedLeft, context.CeOptions);
                newLeftOp = pushedLeft;
            }

            var newRightId = rightId;
            var newRightOp = join.Right;
            if (rightPush.Count > 0)
            {
                var pushedRight = new RelSelect(join.Right, Combine(rightPush));
                newRightId = context.Memo.CreateOrGetSelectGroup(rightId, pushedRight, context.CeOptions);
                newRightOp = pushedRight;
            }

            var newJoin = join with { Left = newLeftOp, Right = newRightOp };
            if (keepAbove.Count == 0)
            {
                yield return EngineSubstitute.FromLogical(
                    new EngineGroupExpr(newJoin, EquatableList.Of(newLeftId, newRightId)));
            }
            else
            {
                var newJoinId = context.Memo.CreateOrGetJoinGroup(newLeftId, newRightId, newJoin, context.CeOptions);
                yield return EngineSubstitute.FromLogical(
                    new EngineGroupExpr(new RelSelect(newJoin, Combine(keepAbove)), EquatableList.Of(newJoinId)));
            }
        }
    }

    private static ScalarOp Combine(List<ScalarOp> ops) =>
        ops.Count == 1 ? ops[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(ops));
}
