using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinCommuteRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinCommute";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 10;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (!context.AllowJoinCommute || expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2)
        {
            return false;
        }

        if (join.IsApply || join.IsNullAware)
        {
            return false;
        }

        return join.Kind is JoinKind.Inner or JoinKind.FullOuter or JoinKind.LeftOuter or JoinKind.RightOuter;
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];

        var swappedKind = join.Kind switch
        {
            JoinKind.LeftOuter => JoinKind.RightOuter,
            JoinKind.RightOuter => JoinKind.LeftOuter,
            _ => join.Kind,
        };

        var swappedPreds = EquatableList.From(
            join.Predicates.Select(Swapped));

        var (newOuter, newInner) = (join.Right, join.Left);
        var swappedJoin = new RelJoin(
            newOuter,
            newInner,
            swappedKind,
            swappedPreds,
            join.ResidualPredicate,
            join.IsApply,
            join.IsNullAware);

        yield return EngineSubstitute.FromLogical(
            new EngineGroupExpr(swappedJoin, EquatableList.Of(rightId, leftId)));
    }

    private static JoinColPredicate Swapped(JoinColPredicate predicate)
    {
        var (first, second) = (predicate.RightCol, predicate.LeftCol);
        return new JoinColPredicate(first, second, ScalarOp.FlipComparison(predicate.Operator), predicate.IsNullSafeEqual);
    }
}
