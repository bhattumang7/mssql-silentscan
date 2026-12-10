using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class FojToLojUnionLasjRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "FojToLojUnionLasj";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStage Stages => EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 7;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoin { Kind: JoinKind.FullOuter, IsApply: false } && expr.ChildGroupIds.Count == 2;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];

        var loj = join with { Kind = JoinKind.LeftOuter };
        var lojGroupId = context.Memo.CreateOrGetJoinGroup(leftId, rightId, loj, context.CeOptions);

        var swappedPreds = EquatableList.From(
            join.Predicates.Select(p => new JoinColPredicate(p.RightCol, p.LeftCol, FlipComparison(p.Operator), p.IsNullSafeEqual)));
        var lasj = new RelJoin(join.Right, join.Left, JoinKind.LeftAntiSemi, swappedPreds, join.ResidualPredicate);
        var lasjGroupId = context.Memo.CreateOrGetJoinGroup(rightId, leftId, lasj, context.CeOptions);

        var leftCols = context.Memo.GetGroup(leftId).Properties.OutputCols.ToList();
        var rightCols = context.Memo.GetGroup(rightId).Properties.OutputCols.ToList();
        var maps = new List<UnionColumnMap>(leftCols.Count + rightCols.Count);
        foreach (var c in leftCols)
        {
            maps.Add(new UnionColumnMap(c, c, c));
        }

        foreach (var c in rightCols)
        {
            maps.Add(new UnionColumnMap(c, c, c));
        }

        var unionOp = new RelUnionAll(loj, lasj, EquatableList.From(maps));
        yield return EngineSubstitute.FromLogical(
            new EngineGroupExpr(unionOp, EquatableList.Of(lojGroupId, lasjGroupId)));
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
