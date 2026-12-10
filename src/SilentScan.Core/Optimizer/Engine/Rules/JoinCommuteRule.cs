using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinCommuteRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinCommute";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStage Stages => EngineStage.Search1 | EngineStage.Search2;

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
            join.Predicates.Select(p => new JoinColPredicate(
                p.RightCol,
                p.LeftCol,
                FlipComparison(p.Operator),
                p.IsNullSafeEqual)));

        var swappedJoin = new RelJoin(
            join.Right,
            join.Left,
            swappedKind,
            swappedPreds,
            join.ResidualPredicate,
            join.IsApply,
            join.IsNullAware);

        yield return EngineSubstitute.FromLogical(
            new EngineGroupExpr(swappedJoin, EquatableList.Of(rightId, leftId)));
    }

    private static ComparisonOperator FlipComparison(ComparisonOperator op) => op switch
    {
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
        _ => op,
    };
}
