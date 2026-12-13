namespace SilentScan.Core.Optimizer.Engine;

[Flags]
public enum EngineStages
{
    None = 0,
    TrivialPlan = 1,
    Search0 = 2,
    Search1 = 4,
    Search2 = 8,
    AllSearch = Search0 | Search1 | Search2,
}

public enum EngineRuleKind
{
    Exploration,
    Implementation,
}
