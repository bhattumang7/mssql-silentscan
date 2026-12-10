using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class GbAggBelowUnionAllRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "GbAggBelowUnionAll";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStage Stages => EngineStage.Search1 | EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 9;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelGroupBy { HasGroupingSets: false } || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Expressions.Any(e => e.Op is RelUnionAll && e.ChildGroupIds.Count == 2);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var gb = (RelGroupBy)expr.Op;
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
            }

            if (leftGbCols.Count != gb.GroupByCols.Count)
            {
                continue;
            }

            var leftGb = new RelGroupBy(union.Left, EquatableList.From(leftGbCols), EquatableList.From(leftGbCols), gb.HasAggregateExpressions);
            var rightGb = new RelGroupBy(union.Right, EquatableList.From(rightGbCols), EquatableList.From(rightGbCols), gb.HasAggregateExpressions);
            var newLeftId = context.Memo.InsertRelOp(leftGb, context.CeOptions);
            var newRightId = context.Memo.InsertRelOp(rightGb, context.CeOptions);

            var newUnion = new RelUnionAll(leftGb, rightGb, union.ColumnMappings);
            var newUnionGroupId = context.Memo.InsertRelOp(newUnion, context.CeOptions);
            var topGb = gb with { Child = newUnion };
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(topGb, EquatableList.Of(newUnionGroupId)));

            _ = newLeftId;
            _ = newRightId;
        }
    }
}
