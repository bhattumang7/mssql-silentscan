namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class PlannedAccessRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "PlannedAccess";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) => expr.Op is RelPlannedAccess;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(expr);

        yield return EngineSubstitute.FromPhysical(((RelPlannedAccess)expr.Op).Plan);
    }
}
