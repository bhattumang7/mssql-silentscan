using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class FojToLojUnionLasjRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "FojToLojUnionLasj";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 7;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoin { Kind: JoinKind.FullOuter, IsApply: false } join
        && expr.ChildGroupIds.Count == 2
        && (join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal && !p.IsNullSafeEqual)
            || !join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal))
        && !IsRemotableGroup(context.Memo.GetGroup(expr.ChildGroupIds[0]))
        && !IsRemotableGroup(context.Memo.GetGroup(expr.ChildGroupIds[1]));

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];

        var leftCols = context.Memo.GetGroup(leftId).Properties.OutputCols.ToList();
        var rightCols = context.Memo.GetGroup(rightId).Properties.OutputCols.ToList();
        var leftDummy = new RelConstTableGet(0, EquatableList.From(leftCols));
        var rightDummy = new RelConstTableGet(0, EquatableList.From(rightCols));
        var leftSpool = new RelSpool(leftDummy, $"foj_spool_{leftId}", IsRecursive: false, EquatableList.From(leftCols));
        var rightSpool = new RelSpool(rightDummy, $"foj_spool_{rightId}", IsRecursive: false, EquatableList.From(rightCols));
        var leftSpoolId = context.Memo.InsertRelOpWithChild(leftSpool, leftId, context.CeOptions);
        var rightSpoolId = context.Memo.InsertRelOpWithChild(rightSpool, rightId, context.CeOptions);

        var loj = new RelJoin(leftSpool, rightSpool, JoinKind.LeftOuter, join.Predicates, join.ResidualPredicate, Hint: join.Hint);
        var lojGroupId = context.Memo.CreateOrGetJoinGroup(leftSpoolId, rightSpoolId, loj, context.CeOptions);

        var swappedPreds = EquatableList.From(
            join.Predicates.Select(Swapped));
        var lasj = new RelJoin(rightSpool, leftSpool, JoinKind.LeftAntiSemi, swappedPreds, join.ResidualPredicate, Hint: join.Hint);
        var lasjGroupId = context.Memo.CreateOrGetJoinGroup(rightSpoolId, leftSpoolId, lasj, context.CeOptions);

        var projOutCols = new List<ColRefId>(rightCols.Count + leftCols.Count);
        projOutCols.AddRange(rightCols);
        var nullAssigns = new List<ProjectAssignment>(leftCols.Count);
        var maps = new List<UnionColumnMap>(leftCols.Count + rightCols.Count);

        foreach (var c in leftCols)
        {
            var meta = context.Memo.ColRefs.Get(c);
            var nullCol = context.Memo.ColRefs.AllocateComputed($"null_{meta.DebugName}", meta.Type, isNullable: true);
            projOutCols.Add(nullCol);
            nullAssigns.Add(new ProjectAssignment(nullCol, new ScaConst(null, meta.Type, IsNull: true)));
            maps.Add(new UnionColumnMap(c, c, nullCol));
        }

        foreach (var c in rightCols)
        {
            maps.Add(new UnionColumnMap(c, c, c));
        }

        RelOp lasjBranchOp = lasj;
        var lasjBranchId = lasjGroupId;
        if (nullAssigns.Count > 0)
        {
            var nullProj = new RelProject(lasj, EquatableList.From(projOutCols), EquatableList.From(nullAssigns));
            lasjBranchId = context.Memo.InsertRelOpWithChild(nullProj, lasjGroupId, context.CeOptions);
            lasjBranchOp = nullProj;
        }

        var unionOp = new RelUnionAll(loj, lasjBranchOp, EquatableList.From(maps));
        yield return EngineSubstitute.FromLogical(
            new EngineGroupExpr(unionOp, EquatableList.Of(lojGroupId, lasjBranchId)));
    }

    private static bool IsRemotableGroup(EngineGroup group) =>
        group.Expressions.Any(e => e.Op is RelGet { TvfKind: not null });

    private static JoinColPredicate Swapped(JoinColPredicate predicate)
    {
        var (first, second) = (predicate.RightCol, predicate.LeftCol);
        return new JoinColPredicate(first, second, ScalarOp.FlipComparison(predicate.Operator), predicate.IsNullSafeEqual);
    }
}
