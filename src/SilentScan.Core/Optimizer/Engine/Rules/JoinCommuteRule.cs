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
        return context.AllowJoinCommute
            && expr.Op is RelJoin { IsApply: false, IsNullAware: false }
            && expr.ChildGroupIds.Count == 2;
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
            JoinKind.LeftSemi => JoinKind.RightSemi,
            JoinKind.RightSemi => JoinKind.LeftSemi,
            JoinKind.LeftAntiSemi => JoinKind.RightAntiSemi,
            JoinKind.RightAntiSemi => JoinKind.LeftAntiSemi,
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
            join.IsNullAware,
            join.Hint);

        yield return EngineSubstitute.FromLogical(
            new EngineGroupExpr(swappedJoin, EquatableList.Of(rightId, leftId)));
    }

    private static JoinColPredicate Swapped(JoinColPredicate predicate)
    {
        var (first, second) = (predicate.RightCol, predicate.LeftCol);
        return new JoinColPredicate(first, second, ScalarOp.FlipComparison(predicate.Operator), predicate.IsNullSafeEqual);
    }
}
