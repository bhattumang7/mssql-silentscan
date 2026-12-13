using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinAssociativityRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinAssociativity";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 8;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (!context.AllowJoinCommute || expr.Op is not RelJoin { Kind: JoinKind.Inner, IsApply: false } || expr.ChildGroupIds.Count != 2)
        {
            return false;
        }

        var leftGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return leftGroup.Expressions.Any(e => e.Op is RelJoin { Kind: JoinKind.Inner, IsApply: false });
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var topJoin = (RelJoin)expr.Op;
        var abGroupId = expr.ChildGroupIds[0];
        var cGroupId = expr.ChildGroupIds[1];
        var abGroup = context.Memo.GetGroup(abGroupId);
        var cGroup = context.Memo.GetGroup(cGroupId);

        foreach (var abExpr in abGroup.Expressions)
        {
            if (abExpr.Op is not RelJoin { Kind: JoinKind.Inner, IsApply: false } abJoin || abExpr.ChildGroupIds.Count != 2)
            {
                continue;
            }

            var aGroupId = abExpr.ChildGroupIds[0];
            var bGroupId = abExpr.ChildGroupIds[1];
            var aGroup = context.Memo.GetGroup(aGroupId);
            var bGroup = context.Memo.GetGroup(bGroupId);

            if (!context.AllowBushy && bGroup.TableCount > 1 && cGroup.TableCount > 1)
            {
                continue;
            }

            var aCols = aGroup.Properties.OutputCols;
            var bCols = bGroup.Properties.OutputCols;
            var bcCols = bCols.Union(cGroup.Properties.OutputCols);

            var bcPreds = new List<JoinColPredicate>();
            var aTopPreds = new List<JoinColPredicate>(abJoin.Predicates);

            foreach (var p in topJoin.Predicates)
            {
                var touchesB = bCols.Contains(p.LeftCol) || bCols.Contains(p.RightCol);
                var touchesA = aCols.Contains(p.LeftCol) || aCols.Contains(p.RightCol);
                if (touchesB && !touchesA)
                {
                    bcPreds.Add(p);
                }
                else
                {
                    aTopPreds.Add(p);
                }
            }

            if (bcPreds.Count == 0 && aTopPreds.Count > 0)
            {
                continue;
            }

            ScalarOp? bcResidual = null;
            var topResiduals = new List<ScalarOp>();
            foreach (var res in SplitResiduals(abJoin.ResidualPredicate, topJoin.ResidualPredicate))
            {
                var used = res.UsedColRefs();
                if (!used.IsEmpty && used.IsSubsetOf(bcCols))
                {
                    bcResidual = bcResidual is null
                        ? res
                        : new ScaLogical(LogicalBoolOp.And, EquatableList.Of(bcResidual, res));
                }
                else
                {
                    topResiduals.Add(res);
                }
            }

            var bcJoin = new RelJoin(abJoin.Right, topJoin.Right, JoinKind.Inner, EquatableList.From(bcPreds), bcResidual);
            var bcGroupId = context.Memo.CreateOrGetJoinGroup(bGroupId, cGroupId, bcJoin, context.CeOptions);

            ScalarOp? combinedTopResidual = topResiduals.Count switch
            {
                0 => null,
                1 => topResiduals[0],
                _ => new ScaLogical(LogicalBoolOp.And, EquatableList.From(topResiduals)),
            };

            var newTopJoin = new RelJoin(
                abJoin.Left,
                bcJoin,
                JoinKind.Inner,
                EquatableList.From(aTopPreds),
                combinedTopResidual);

            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(newTopJoin, EquatableList.Of(aGroupId, bcGroupId)));
        }
    }

    private static List<ScalarOp> SplitResiduals(ScalarOp? first, ScalarOp? second)
    {
        var list = new List<ScalarOp>();
        if (first is not null)
        {
            ScalarOp.CollectConjuncts(first, list);
        }

        if (second is not null)
        {
            ScalarOp.CollectConjuncts(second, list);
        }

        return list;
    }
}
