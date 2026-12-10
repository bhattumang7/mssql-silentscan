using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SimplifyJoinWithEmptyRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SimplifyJoinWithEmpty";

    public EngineRuleKind Kind => EngineRuleKind.Exploration;

    public EngineStage Stages => EngineStage.Search0 | EngineStage.Search1 | EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 15;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2)
        {
            return false;
        }

        var leftProps = context.Memo.GetGroup(expr.ChildGroupIds[0]).Properties;
        var rightProps = context.Memo.GetGroup(expr.ChildGroupIds[1]).Properties;
        return leftProps.MaxCardinality == 0L || rightProps.MaxCardinality == 0L;
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftEmpty = context.Memo.GetGroup(expr.ChildGroupIds[0]).Properties.MaxCardinality == 0L;
        var rightEmpty = context.Memo.GetGroup(expr.ChildGroupIds[1]).Properties.MaxCardinality == 0L;

        var foldsToEmpty = (join.Kind, leftEmpty, rightEmpty) switch
        {
            (JoinKind.Inner, true, _) => true,
            (JoinKind.Inner, _, true) => true,
            (JoinKind.LeftOuter, true, _) => true,
            (JoinKind.RightOuter, _, true) => true,
            (JoinKind.LeftSemi, true, _) => true,
            (JoinKind.LeftSemi, _, true) => true,
            (JoinKind.LeftAntiSemi, true, _) => true,
            (JoinKind.RightSemi, true, _) => true,
            (JoinKind.RightSemi, _, true) => true,
            (JoinKind.RightAntiSemi, _, true) => true,
            _ => false,
        };

        if (foldsToEmpty)
        {
            var emptyGet = new RelConstTableGet(0, EquatableList.From(context.Group.Properties.OutputCols.ToList()));
            yield return EngineSubstitute.FromLogical(new EngineGroupExpr(emptyGet, EquatableList<int>.Empty));
        }
    }
}
