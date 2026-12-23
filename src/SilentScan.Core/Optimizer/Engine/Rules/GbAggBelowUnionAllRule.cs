using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class GbAggBelowUnionAllRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "GbAggBelowUnionAll";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 9;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelGroupBy { HasGroupingSets: false, HasAggregateExpressions: false, GroupByCols.Count: > 0 } gb
            || gb.DistinctAggCols is { Count: > 0 }
            || expr.ChildGroupIds.Count != 1
            || UnionArms.DistinctOverConcatDisabled(expr, context.Memo))
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Expressions.Any(e => e.Op is RelUnionAll && e.ChildGroupIds.Count == 2);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var gb = (RelGroupBy)expr.Op;
        if (gb.HasAggregateExpressions || gb.GroupByCols.Count == 0 || gb.DistinctAggCols is { Count: > 0 })
        {
            yield break;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var unionExpr in childGroup.Expressions)
        {
            if (unionExpr.Op is not RelUnionAll union || unionExpr.ChildGroupIds.Count != 2)
            {
                continue;
            }

            var leftId = unionExpr.ChildGroupIds[0];
            var rightId = unionExpr.ChildGroupIds[1];

            var leftGbCols = new List<ColRefId>(gb.GroupByCols.Count);
            var rightGbCols = new List<ColRefId>(gb.GroupByCols.Count);
            var newMappings = new List<UnionColumnMap>(gb.GroupByCols.Count);
            foreach (var gbCol in gb.GroupByCols)
            {
                var map = union.ColumnMappings.FirstOrDefault(m => m.OutputCol == gbCol);
                if (map is null)
                {
                    leftGbCols.Clear();
                    break;
                }

                leftGbCols.Add(map.LeftCol);
                rightGbCols.Add(map.RightCol);
                newMappings.Add(map);
            }

            if (leftGbCols.Count != gb.GroupByCols.Count)
            {
                continue;
            }

            if (context.Memo.GetGroup(leftId).Properties.HasUniqueKey(ColRefSet.From(leftGbCols))
                && context.Memo.GetGroup(rightId).Properties.HasUniqueKey(ColRefSet.From(rightGbCols)))
            {
                continue;
            }

            var leftDummy = new RelConstTableGet(0, EquatableList.From(leftGbCols));
            var rightDummy = new RelConstTableGet(0, EquatableList.From(rightGbCols));
            var leftGb = new RelGroupBy(leftDummy, EquatableList.From(leftGbCols), EquatableList.From(leftGbCols), HasAggregateExpressions: false);
            var rightGb = new RelGroupBy(rightDummy, EquatableList.From(rightGbCols), EquatableList.From(rightGbCols), HasAggregateExpressions: false);
            var newLeftId = context.Memo.InsertRelOpWithChild(leftGb, leftId, context.CeOptions);
            var newRightId = context.Memo.InsertRelOpWithChild(rightGb, rightId, context.CeOptions);

            var newUnion = new RelUnionAll(leftGb, rightGb, EquatableList.From(newMappings));
            var newUnionGroupId = context.Memo.InsertUnionAllGroup(newUnion, newLeftId, newRightId, context.CeOptions);
            var topGb = gb with { Child = newUnion };
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(topGb, EquatableList.Of(newUnionGroupId)));
        }
    }
}
