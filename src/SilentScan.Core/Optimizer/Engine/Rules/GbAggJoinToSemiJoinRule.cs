using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class GbAggJoinToSemiJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "GbAggJoinToSemiJoin";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 11;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelGroupBy { HasAggregateExpressions: false, HasGroupingSets: false, GroupByCols.Count: > 0 }
            || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Expressions.Any(e => e.Op is RelJoin { Kind: JoinKind.Inner, IsApply: false });
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var gb = (RelGroupBy)expr.Op;
        var gbCols = ColRefSet.From(gb.GroupByCols);
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var joinExpr in childGroup.Expressions)
        {
            if (joinExpr.Op is not RelJoin { Kind: JoinKind.Inner, IsApply: false } join || joinExpr.ChildGroupIds.Count != 2)
            {
                continue;
            }

            var leftId = joinExpr.ChildGroupIds[0];
            var rightId = joinExpr.ChildGroupIds[1];
            var leftProps = context.Memo.GetGroup(leftId).Properties;
            var rightProps = context.Memo.GetGroup(rightId).Properties;

            if (!gbCols.IsSubsetOf(leftProps.OutputCols) || gbCols.Overlaps(rightProps.OutputCols))
            {
                continue;
            }

            if (!leftProps.HasUniqueKey(gbCols))
            {
                continue;
            }

            var semiJoin = join with { Kind = JoinKind.LeftSemi };
            context.Memo.MarkFromAggregateJoin(new EngineGroupExpr(semiJoin, EquatableList.Of(leftId, rightId)));
            if (leftProps.OutputCols.IsSubsetOf(ColRefSet.From(gb.OutputCols)))
            {
                yield return EngineSubstitute.FromLogical(
                    new EngineGroupExpr(semiJoin, EquatableList.Of(leftId, rightId)));
            }
            else
            {
                var semiGroupId = context.Memo.CreateOrGetJoinGroup(leftId, rightId, semiJoin, context.CeOptions);
                var proj = new RelProject(semiJoin, gb.OutputCols, EquatableList<ProjectAssignment>.Empty);
                yield return EngineSubstitute.FromLogical(
                    new EngineGroupExpr(proj, EquatableList.Of(semiGroupId)));
            }
        }
    }
}
