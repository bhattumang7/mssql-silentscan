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
            e.Op is RelJoin { Kind: JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter } join
            && e.ChildGroupIds.Count == 2
            && ComputeSimplifiedKind(join.Kind, sel.Predicate, context, e) != join.Kind);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sel = (RelSelect)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var joinExpr in childGroup.Expressions)
        {
            if (joinExpr.Op is not RelJoin { Kind: JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter } join
                || joinExpr.ChildGroupIds.Count != 2)
            {
                continue;
            }

            var simplifiedKind = ComputeSimplifiedKind(join.Kind, sel.Predicate, context, joinExpr);
            if (simplifiedKind == join.Kind)
            {
                continue;
            }

            var leftId = joinExpr.ChildGroupIds[0];
            var rightId = joinExpr.ChildGroupIds[1];
            var simplifiedJoin = join with { Kind = simplifiedKind };
            var simplifiedGroupId = context.Memo.CreateOrGetJoinGroup(leftId, rightId, simplifiedJoin, context.CeOptions);
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(new RelSelect(simplifiedJoin, sel.Predicate), EquatableList.Of(simplifiedGroupId)));
        }
    }

    private static JoinKind ComputeSimplifiedKind(JoinKind kind, ScalarOp pred, EngineRuleContext context, EngineGroupExpr joinExpr)
    {
        var leftCols = context.Memo.GetGroup(joinExpr.ChildGroupIds[0]).Properties.OutputCols;
        var rightCols = context.Memo.GetGroup(joinExpr.ChildGroupIds[1]).Properties.OutputCols;
        var rejectsLeft = RejectsAnyCol(pred, leftCols);
        var rejectsRight = RejectsAnyCol(pred, rightCols);

        return (kind, rejectsLeft, rejectsRight) switch
        {
            (JoinKind.LeftOuter, _, true) => JoinKind.Inner,
            (JoinKind.RightOuter, true, _) => JoinKind.Inner,
            (JoinKind.FullOuter, true, true) => JoinKind.Inner,
            (JoinKind.FullOuter, true, false) => JoinKind.LeftOuter,
            (JoinKind.FullOuter, false, true) => JoinKind.RightOuter,
            _ => kind,
        };
    }

    private static bool RejectsAnyCol(ScalarOp pred, ColRefSet cols)
    {
        foreach (var col in cols.ToList())
        {
            if (pred.IsNullRejecting(col))
            {
                return true;
            }
        }

        return false;
    }
}
