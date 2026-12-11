using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class ApplyDecorrelationRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "ApplyDecorrelation";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStage Stages => EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 14;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelJoin { IsApply: true } || expr.ChildGroupIds.Count != 2)
        {
            return false;
        }

        var rightGroup = context.Memo.GetGroup(expr.ChildGroupIds[1]);
        foreach (var re in rightGroup.Expressions)
        {
            if (re.Op is RelSelect)
            {
                return true;
            }

            if (re.Op is RelProject && re.ChildGroupIds.Count == 1
                && context.Memo.GetGroup(re.ChildGroupIds[0]).Expressions.Any(ce => ce.Op is RelSelect))
            {
                return true;
            }
        }

        return false;
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var leftCols = context.Memo.GetGroup(leftId).Properties.OutputCols;
        var rightGroup = context.Memo.GetGroup(rightId);

        foreach (var rightExpr in rightGroup.Expressions)
        {
            EngineGroupExpr? selectExpr = rightExpr.Op is RelSelect
                ? rightExpr
                : rightExpr.Op is RelProject && rightExpr.ChildGroupIds.Count == 1
                    ? context.Memo.GetGroup(rightExpr.ChildGroupIds[0]).Expressions.FirstOrDefault(ce => ce.Op is RelSelect)
                    : null;

            if (selectExpr?.Op is not RelSelect innerSel || selectExpr.ChildGroupIds.Count != 1)
            {
                continue;
            }

            var innerChildId = selectExpr.ChildGroupIds[0];
            var innerCols = context.Memo.GetGroup(innerChildId).Properties.OutputCols;
            var pulledPreds = new List<JoinColPredicate>(join.Predicates);
            var remainingInner = new List<ScalarOp>();

            foreach (var conj in SplitConjuncts(innerSel.Predicate))
            {
                if (conj is ScaComp { Left: ScaColRef lCol, Right: ScaColRef rCol } cmp)
                {
                    if (leftCols.Contains(lCol.ColRef) && innerCols.Contains(rCol.ColRef))
                    {
                        pulledPreds.Add(new JoinColPredicate(lCol.ColRef, rCol.ColRef, cmp.Operator, cmp.IsNullSafe));
                        continue;
                    }

                    if (leftCols.Contains(rCol.ColRef) && innerCols.Contains(lCol.ColRef))
                    {
                        pulledPreds.Add(new JoinColPredicate(rCol.ColRef, lCol.ColRef, ScalarOp.FlipComparison(cmp.Operator), cmp.IsNullSafe));
                        continue;
                    }
                }

                remainingInner.Add(conj);
            }

            if (pulledPreds.Count == join.Predicates.Count)
            {
                continue;
            }

            RelOp newRightOp;
            int newRightGroupId;
            if (remainingInner.Count == 0)
            {
                newRightOp = innerSel.Child;
                newRightGroupId = innerChildId;
            }
            else
            {
                var remPred = remainingInner.Count == 1
                    ? remainingInner[0]
                    : new ScaLogical(LogicalBoolOp.And, EquatableList.From(remainingInner));
                newRightOp = new RelSelect(innerSel.Child, remPred);
                newRightGroupId = context.Memo.CreateOrGetSelectGroup(innerChildId, (RelSelect)newRightOp, context.CeOptions);
            }

            if (rightExpr.Op is RelProject outerProj && join.Kind is not (JoinKind.LeftSemi or JoinKind.LeftAntiSemi))
            {
                var updatedOutCols = new List<ColRefId>(outerProj.OutputCols);
                foreach (var pulledPred in pulledPreds)
                {
                    if (innerCols.Contains(pulledPred.RightCol) && !updatedOutCols.Contains(pulledPred.RightCol))
                    {
                        updatedOutCols.Add(pulledPred.RightCol);
                    }
                }

                var updatedProj = outerProj with
                {
                    Child = newRightOp,
                    OutputCols = EquatableList.From(updatedOutCols),
                };
                newRightOp = updatedProj;
                newRightGroupId = context.Memo.InsertRelOpWithChild(updatedProj, newRightGroupId, context.CeOptions);
            }

            var rightOuterRefs = context.Memo.GetGroup(newRightGroupId).Properties.OuterRefs;
            var stillCorrelated = rightOuterRefs.Overlaps(leftCols);

            var decorrelatedJoin = new RelJoin(
                join.Left,
                newRightOp,
                join.Kind,
                EquatableList.From(pulledPreds),
                join.ResidualPredicate,
                IsApply: stillCorrelated,
                join.IsNullAware);

            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(decorrelatedJoin, EquatableList.Of(leftId, newRightGroupId)));
        }
    }

    private static IEnumerable<ScalarOp> SplitConjuncts(ScalarOp pred) =>
        ScalarOp.FlattenConjuncts(pred);
}
