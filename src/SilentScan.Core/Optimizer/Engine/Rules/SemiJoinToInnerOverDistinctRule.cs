using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SemiJoinToInnerOverDistinctRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "LsjnToJoinNonDistinct";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 100;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelJoin { Kind: JoinKind.LeftSemi or JoinKind.LeftAntiSemi, IsApply: false, IsNullAware: false }
            || expr.ChildGroupIds.Count != 2
            || context.Memo.IsFromAggregateJoin(expr))
        {
            return false;
        }

        var left = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return left.EstimatedRows > 1.0 && !left.Properties.OutputCols.IsEmpty;
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var right = context.Memo.GetGroup(rightId).Properties;
        var usesRight = join.Predicates.Count > 0
            || (join.ResidualPredicate?.UsedColRefs().Overlaps(right.OutputCols) ?? false);
        if (!usesRight && context.Memo.GetGroup(rightId).EstimatedRows > 1.0)
        {
            var top = new RelTop(join.Right, 1, null, null, false);
            var topGroupId = context.Memo.InsertRelOpWithChild(top, rightId, context.CeOptions);
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(join with { Right = top }, EquatableList.Of(leftId, topGroupId)));
            yield break;
        }

        if (join.ResidualPredicate is not null
            || join.Predicates.Count == 0
            || !join.Predicates.All(p => p.Operator == ComparisonOperator.Equal && !p.IsNullSafeEqual))
        {
            yield break;
        }

        var keys = EquatableList.From(join.Predicates.Select(p => p.RightCol).Distinct().ToList());
        var keySet = ColRefSet.From(keys);
        var innerRight = join.Right;
        var innerRightId = rightId;
        while (!keySet.IsSubsetOf(context.Memo.GetGroup(innerRightId).Properties.OutputCols)
            && context.Memo.GetGroup(innerRightId).Expressions.FirstOrDefault(static e => e.Op is RelProject && e.ChildGroupIds.Count == 1) is { } projection)
        {
            innerRightId = projection.ChildGroupIds[0];
            innerRight = ((RelProject)projection.Op).Child;
        }

        right = context.Memo.GetGroup(innerRightId).Properties;
        if (!keySet.IsSubsetOf(right.OutputCols))
        {
            yield break;
        }

        var alreadyDistinct = right.HasUniqueKey(keySet);
        if (alreadyDistinct && join.Kind == JoinKind.LeftAntiSemi)
        {
            yield break;
        }

        if (!alreadyDistinct)
        {
            var distinct = new RelGroupBy(innerRight, keys, keys, HasAggregateExpressions: false);
            innerRight = distinct;
            innerRightId = context.Memo.InsertRelOpWithChild(distinct, innerRightId, context.CeOptions);
        }

        if (join.Kind == JoinKind.LeftAntiSemi)
        {
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(join with { Right = innerRight }, EquatableList.Of(leftId, innerRightId)));
            yield break;
        }

        var inner = join with { Kind = JoinKind.Inner, Right = innerRight };
        var innerGroupId = context.Memo.CreateOrGetJoinGroup(leftId, innerRightId, inner, context.CeOptions);
        var project = new RelProject(
            inner,
            EquatableList.From(context.Group.Properties.OutputCols.ToList()),
            EquatableList<ProjectAssignment>.Empty);
        yield return EngineSubstitute.FromLogical(
            new EngineGroupExpr(project, EquatableList.Of(innerGroupId)));
    }
}
