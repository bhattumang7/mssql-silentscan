using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class GbAggOnEmptyRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "GbAggOnEmpty";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 16;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelGroupBy { HasGroupingSets: false } groupBy
            || (groupBy.GroupByCols.Count == 0 && !groupBy.EmptyGroupingList)
            || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Expressions.Any(e => e.Op is RelConstTableGet { RowCount: 0 });
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var gb = (RelGroupBy)expr.Op;
        yield return EngineSubstitute.FromLogical(
            new EngineGroupExpr(new RelConstTableGet(0, gb.OutputCols), EquatableList<int>.Empty));
    }
}
