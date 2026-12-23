using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinToApplyRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinToApply";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 13;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelJoin { Kind: JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi, IsApply: false, IsNullAware: false } join
            || expr.ChildGroupIds.Count != 2
            || !join.Allows(JoinHint.Loop))
        {
            return false;
        }

        var inner = context.Memo.GetGroup(expr.ChildGroupIds[1]);
        return !IsIndexLookupInner(inner) && PredicateColumns(join).Overlaps(inner.Properties.OutputCols);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var outer = context.Memo.GetGroup(leftId);
        var inner = context.Memo.GetGroup(rightId);
        if (HasColumnstoreBelow(outer) && !HasColumnstoreBelow(inner))
        {
            throw new UnmodeledEstimateException("A join whose outer side reads a columnstore index and whose inner side does not is not modelled as a correlated apply.");
        }

        var select = new RelSelect(join.Right, Condition(join));
        var selectId = context.Memo.CreateOrGetSelectGroup(rightId, select, context.CeOptions);
        var apply = new RelJoin(join.Left, select, join.Kind, EquatableList<JoinColPredicate>.Empty, IsApply: true);
        yield return EngineSubstitute.FromLogical(new EngineGroupExpr(apply, EquatableList.Of(leftId, selectId)));
    }

    private static bool IsIndexLookupInner(EngineGroup inner) =>
        inner.TableCount == 0 || (inner.TableCount == 1 && inner.Properties.Tables.Count == 1);

    private static ColRefSet PredicateColumns(RelJoin join)
    {
        var used = join.ResidualPredicate?.UsedColRefs() ?? ColRefSet.Empty;
        foreach (var predicate in join.Predicates)
        {
            used = used.Add(predicate.LeftCol).Add(predicate.RightCol);
        }

        return used;
    }

    private static ScalarOp Condition(RelJoin join)
    {
        var conjuncts = new List<ScalarOp>();
        foreach (var predicate in join.Predicates)
        {
            conjuncts.Add(new ScaComp(predicate.Operator, new ScaColRef(predicate.LeftCol), new ScaColRef(predicate.RightCol), predicate.IsNullSafeEqual));
        }

        if (join.ResidualPredicate is { } residual)
        {
            ScalarOp.CollectConjuncts(residual, conjuncts);
        }

        return conjuncts.Count == 1 ? conjuncts[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(conjuncts));
    }

    private static bool HasColumnstoreBelow(EngineGroup group) =>
        group.Properties.Tables.Any(t => t.Indexes.Any(i => i.IsColumnstore && !i.IsDisabled));
}
