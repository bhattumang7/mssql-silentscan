using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Normalization;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SelectPushThroughJoinRule : SelectExplorationRuleBase
{
    public override string Name => "SelectPushThroughJoin";

    public override int Promise(EngineGroupExpr expr, EngineRuleContext context) => 11;

    protected override bool MatchesChildExpression(EngineGroupExpr childExpr, ColRefSet used) =>
        childExpr.Op is RelJoin { Kind: JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi }
        && childExpr.ChildGroupIds.Count == 2;

    public override IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sel = (RelSelect)expr.Op;
        var conjuncts = new List<ScalarOp>();
        ScalarOp.CollectConjuncts(sel.Predicate, conjuncts);
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var joinExpr in childGroup.Expressions)
        {
            if (joinExpr.Op is not RelJoin { Kind: JoinKind.Inner or JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi } join
                || joinExpr.ChildGroupIds.Count != 2)
            {
                continue;
            }

            var leftId = joinExpr.ChildGroupIds[0];
            var rightId = joinExpr.ChildGroupIds[1];
            var leftCols = context.Memo.GetGroup(leftId).Properties.OutputCols;
            var rightCols = context.Memo.GetGroup(rightId).Properties.OutputCols;

            var leftPush = new List<ScalarOp>();
            var rightPush = new List<ScalarOp>();
            var keepAbove = new List<ScalarOp>();
            var analysed = join is { Kind: JoinKind.Inner, IsApply: false };
            var joinPredicates = join.Predicates;
            var joinResidual = join.ResidualPredicate;

            if (analysed)
            {
                var analysis = new JoinPredicateAnalysis<ScalarOp>(ScalarJoinPredicateTerms.Instance, leftCols.Union(rightCols));
                analysis.Add(JoinConjuncts(join));
                analysis.Add(conjuncts);
                leftPush.AddRange(analysis.Push(leftCols, out var afterLeft));
                rightPush.AddRange(afterLeft.Push(rightCols, out var remainder));
                (joinPredicates, joinResidual) = Split(remainder.Residual(), leftCols, rightCols);
            }
            else
            {
                foreach (var c in conjuncts)
                {
                    var used = c.UsedColRefs();
                    if (!used.IsEmpty && !used.Overlaps(rightCols)
                        && join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi)
                    {
                        leftPush.Add(c);
                    }
                    else if (!used.IsEmpty && !used.Overlaps(leftCols)
                        && join.Kind is JoinKind.Inner or JoinKind.RightOuter)
                    {
                        rightPush.Add(c);
                    }
                    else
                    {
                        keepAbove.Add(c);
                    }
                }
            }

            if (!analysed && leftPush.Count == 0 && rightPush.Count == 0)
            {
                continue;
            }

            var newLeftId = leftId;
            var newLeftOp = join.Left;
            if (leftPush.Count > 0)
            {
                var pushedLeft = new RelSelect(join.Left, Combine(leftPush));
                newLeftId = context.Memo.CreateOrGetSelectGroup(leftId, pushedLeft, context.CeOptions);
                newLeftOp = pushedLeft;
            }

            var newRightId = rightId;
            var newRightOp = join.Right;
            if (rightPush.Count > 0)
            {
                var pushedRight = new RelSelect(join.Right, Combine(rightPush));
                newRightId = context.Memo.CreateOrGetSelectGroup(rightId, pushedRight, context.CeOptions);
                newRightOp = pushedRight;
            }

            var newJoin = join with
            {
                Left = newLeftOp,
                Right = newRightOp,
                Predicates = joinPredicates,
                ResidualPredicate = joinResidual,
            };
            if (keepAbove.Count == 0)
            {
                yield return EngineSubstitute.FromLogical(
                    new EngineGroupExpr(newJoin, EquatableList.Of(newLeftId, newRightId)));
            }
            else
            {
                var newJoinId = context.Memo.CreateOrGetJoinGroup(newLeftId, newRightId, newJoin, context.CeOptions);
                yield return EngineSubstitute.FromLogical(
                    new EngineGroupExpr(new RelSelect(newJoin, Combine(keepAbove)), EquatableList.Of(newJoinId)));
            }
        }
    }

    private static IEnumerable<ScalarOp> JoinConjuncts(RelJoin join)
    {
        foreach (var predicate in join.Predicates)
        {
            yield return new ScaComp(predicate.Operator, new ScaColRef(predicate.LeftCol), new ScaColRef(predicate.RightCol), predicate.IsNullSafeEqual);
        }

        if (join.ResidualPredicate is not { } residual)
        {
            yield break;
        }

        foreach (var conjunct in ScalarOp.FlattenConjuncts(residual))
        {
            yield return conjunct;
        }
    }

    private static (EquatableList<JoinColPredicate> Predicates, ScalarOp? Residual) Split(
        IReadOnlyList<ScalarOp> conjuncts,
        ColRefSet leftCols,
        ColRefSet rightCols)
    {
        var predicates = new List<JoinColPredicate>();
        var residual = new List<ScalarOp>();
        foreach (var conjunct in conjuncts)
        {
            if (conjunct is ScaComp { Left: ScaColRef first, Right: ScaColRef second } comparison
                && leftCols.Contains(first.ColRef) && rightCols.Contains(second.ColRef))
            {
                predicates.Add(new JoinColPredicate(first.ColRef, second.ColRef, comparison.Operator, comparison.IsNullSafe));
            }
            else if (conjunct is ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef right, Right: ScaColRef left } swapped
                && leftCols.Contains(left.ColRef) && rightCols.Contains(right.ColRef))
            {
                predicates.Add(new JoinColPredicate(left.ColRef, right.ColRef, swapped.Operator, swapped.IsNullSafe));
            }
            else
            {
                residual.Add(conjunct);
            }
        }

        return (EquatableList.From(predicates), residual.Count == 0 ? null : Combine(residual));
    }

    private static ScalarOp Combine(List<ScalarOp> ops) =>
        ops.Count == 1 ? ops[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(ops));
}
