using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SequenceProjectToWindowRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SequenceProjectToWindow";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.Search0;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSequenceProject && expr.ChildGroupIds.Count == 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context) =>
        WindowSortHelper.ApplyRowMode(
            (RelSequenceProject)expr.Op,
            expr.ChildGroupIds[0],
            context,
            "Sequence Project");
}
