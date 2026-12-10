using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class LeftOuterToInnerRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "LeftOuterToInner";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStage Stages => EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 12;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelSelect sel || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Expressions.Any(e =>
            e.Op is RelJoin { Kind: JoinKind.LeftOuter }
            && e.ChildGroupIds.Count == 2
            && RejectsAnyRightCol(sel.Predicate, context.Memo.GetGroup(e.ChildGroupIds[1]).Properties.OutputCols));
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sel = (RelSelect)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var joinExpr in childGroup.Expressions)
        {
            if (joinExpr.Op is not RelJoin { Kind: JoinKind.LeftOuter } join || joinExpr.ChildGroupIds.Count != 2)
            {
                continue;
            }

            var leftId = joinExpr.ChildGroupIds[0];
            var rightId = joinExpr.ChildGroupIds[1];
            var rightCols = context.Memo.GetGroup(rightId).Properties.OutputCols;
            if (!RejectsAnyRightCol(sel.Predicate, rightCols))
            {
                continue;
            }

            var innerJoin = join with { Kind = JoinKind.Inner };
            var innerGroupId = context.Memo.CreateOrGetJoinGroup(leftId, rightId, innerJoin, context.CeOptions);
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(new RelSelect(innerJoin, sel.Predicate), EquatableList.Of(innerGroupId)));
        }
    }

    private static bool RejectsAnyRightCol(ScalarOp pred, ColRefSet rightCols)
    {
        foreach (var col in rightCols.ToList())
        {
            if (pred.IsNullRejecting(col))
            {
                return true;
            }
        }

        return false;
    }
}
