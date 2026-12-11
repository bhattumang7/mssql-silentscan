using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class ExpandDistinctGbAggRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "ExpandDistinctGbAgg";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStage Stages => EngineStage.Search1 | EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 10;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelGroupBy { HasAggregateExpressions: true, HasGroupingSets: false, DistinctAggCols.Count: 1 } gb
        && expr.ChildGroupIds.Count == 1
        && CanExpandSingleDistinct(gb);

    private static bool CanExpandSingleDistinct(RelGroupBy gb)
    {
        if (gb.AggInputCols is not { Count: > 0 } aggInputs)
        {
            return true;
        }

        var allowed = ColRefSet.From(gb.GroupByCols).Union(ColRefSet.From(gb.DistinctAggCols!));
        return ColRefSet.From(aggInputs).IsSubsetOf(allowed);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var gb = (RelGroupBy)expr.Op;
        if (gb.DistinctAggCols is not { Count: > 0 } distinctCols)
        {
            yield break;
        }

        var childGroupId = expr.ChildGroupIds[0];
        var innerGroupCols = new List<ColRefId>(gb.GroupByCols.Count + distinctCols.Count);
        innerGroupCols.AddRange(gb.GroupByCols);
        foreach (var d in distinctCols)
        {
            if (!innerGroupCols.Contains(d))
            {
                innerGroupCols.Add(d);
            }
        }

        var innerColsList = EquatableList.From(innerGroupCols);
        var innerGb = new RelGroupBy(
            new RelConstTableGet(0, EquatableList<ColRefId>.Empty),
            innerColsList,
            innerColsList,
            HasAggregateExpressions: false);
        var innerGroupId = context.Memo.InsertRelOpWithChild(innerGb, childGroupId, context.CeOptions);

        var outerGb = gb with { DistinctAggCols = null };
        yield return EngineSubstitute.FromLogical(
            new EngineGroupExpr(outerGb, EquatableList.Of(innerGroupId)));
    }
}
