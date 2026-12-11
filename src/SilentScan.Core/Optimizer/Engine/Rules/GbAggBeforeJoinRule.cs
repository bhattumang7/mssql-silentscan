using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class GbAggBeforeJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "GbAggBeforeJoin";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStage Stages => EngineStage.Search1 | EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 9;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelGroupBy { HasGroupingSets: false, GroupByCols.Count: > 0 } gb || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Expressions.Any(e =>
            e.Op is RelJoin { Kind: JoinKind.Inner or JoinKind.LeftOuter, IsApply: false } && e.ChildGroupIds.Count == 2);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var gb = (RelGroupBy)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        var gbSet = ColRefSet.From(gb.GroupByCols);

        foreach (var joinExpr in childGroup.Expressions)
        {
            if (joinExpr.Op is not RelJoin { Kind: JoinKind.Inner or JoinKind.LeftOuter, IsApply: false, ResidualPredicate: null } join
                || joinExpr.ChildGroupIds.Count != 2)
            {
                continue;
            }

            var leftId = joinExpr.ChildGroupIds[0];
            var rightId = joinExpr.ChildGroupIds[1];
            var leftProps = context.Memo.GetGroup(leftId).Properties;
            var leftCols = leftProps.OutputCols;
            var rightCols = context.Memo.GetGroup(rightId).Properties.OutputCols;

            var rightJoinCols = ColRefSet.From(join.Predicates.Select(p => p.RightCol));
            if (rightJoinCols.IsEmpty || !rightJoinCols.IsSubsetOf(rightCols))
            {
                continue;
            }

            if (gb.HasAggregateExpressions)
            {
                var leftJoinCols = ColRefSet.From(join.Predicates.Select(p => p.LeftCol));
                if (!leftProps.HasUniqueKey(leftJoinCols))
                {
                    continue;
                }

                if (gb.AggInputCols is { Count: > 0 } aggInputs && !ColRefSet.From(aggInputs).IsSubsetOf(rightCols))
                {
                    continue;
                }
            }

            var pushedGbCols = gbSet.Intersect(rightCols).Union(rightJoinCols);
            if (!pushedGbCols.IsSubsetOf(rightCols) || pushedGbCols.Overlaps(leftCols))
            {
                continue;
            }

            var pushedList = EquatableList.From(pushedGbCols.ToList());
            var pushedGb = new RelGroupBy(join.Right, pushedList, pushedList, gb.HasAggregateExpressions);
            var pushedGroupId = context.Memo.InsertRelOpWithChild(pushedGb, rightId, context.CeOptions);
            var newJoin = join with { Right = pushedGb };
            var newJoinGroupId = context.Memo.CreateOrGetJoinGroup(leftId, pushedGroupId, newJoin, context.CeOptions);

            var topGb = gb with { Child = newJoin };
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(topGb, EquatableList.Of(newJoinGroupId)));
        }
    }
}
