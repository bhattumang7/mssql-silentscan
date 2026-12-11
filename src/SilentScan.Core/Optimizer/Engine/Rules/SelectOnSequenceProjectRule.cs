using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SelectOnSequenceProjectRule : SelectExplorationRuleBase
{
    public override string Name => "SelectOnSequenceProject";

    public override int Promise(EngineGroupExpr expr, EngineRuleContext context) => 12;

    protected override bool MatchesChildExpression(EngineGroupExpr childExpr, ColRefSet used) =>
        childExpr.Op is RelSequenceProject seq
        && seq.PartitionByCols.Count > 0
        && used.IsSubsetOf(ColRefSet.From(seq.PartitionByCols));

    public override IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sel = (RelSelect)expr.Op;
        var used = sel.Predicate.UsedColRefs();
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);

        foreach (var seqExpr in childGroup.Expressions)
        {
            if (seqExpr.Op is not RelSequenceProject seq
                || seqExpr.ChildGroupIds.Count != 1
                || seq.PartitionByCols.Count == 0
                || !used.IsSubsetOf(ColRefSet.From(seq.PartitionByCols)))
            {
                continue;
            }

            var pushedSel = new RelSelect(seq.Child, sel.Predicate);
            var pushedGroupId = context.Memo.CreateOrGetSelectGroup(seqExpr.ChildGroupIds[0], pushedSel, context.CeOptions);
            var newSeq = seq with { Child = pushedSel };
            yield return EngineSubstitute.FromLogical(
                new EngineGroupExpr(newSeq, EquatableList.Of(pushedGroupId)));
        }
    }
}
