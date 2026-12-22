using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

public readonly record struct SearchSettings(CardinalityModelOptions CeOptions, CostModelContext CostContext);

public readonly record struct SearchSwitches(bool AllowJoinCommute, bool AllowBushy, bool AllowMergeJoin, bool ForceHash, bool ForceMerge, bool ForceLoop, bool DisableRowGoal = false, bool ForceOrderGroup = false, bool ForceHashGroup = false, bool NoPerformanceSpool = false);

public sealed class EngineRuleContext
{
    private readonly Func<int, RequiredProperties, DeliveredPlan?> _optimizeChild;

    public EngineRuleContext(
        EngineMemo memo,
        int groupId,
        EngineStages stage,
        SearchSettings settings,
        RequiredProperties requiredProperties,
        SearchSwitches switches,
        Func<int, RequiredProperties, DeliveredPlan?> optimizeChild)
    {
        var (ceOptions, costContext) = settings;
        var (allowJoinCommute, allowBushy, allowMergeJoin, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool) = switches;

        Memo = memo;
        GroupId = groupId;
        Stage = stage;
        CeOptions = ceOptions;
        CostContext = costContext;
        RequiredProperties = requiredProperties;
        AllowJoinCommute = allowJoinCommute;
        AllowBushy = allowBushy;
        AllowMergeJoin = allowMergeJoin;
        ForceHash = forceHash;
        ForceMerge = forceMerge;
        ForceLoop = forceLoop;
        DisableRowGoal = disableRowGoal;
        ForceOrderGroup = forceOrderGroup;
        ForceHashGroup = forceHashGroup;
        NoPerformanceSpool = noPerformanceSpool;
        _optimizeChild = optimizeChild;
    }

    public EngineMemo Memo { get; }

    public int GroupId { get; }

    public EngineStages Stage { get; }

    public CardinalityModelOptions CeOptions { get; }

    public CostModelContext CostContext { get; }

    public RequiredProperties RequiredProperties { get; }

    public bool AllowJoinCommute { get; }

    public bool AllowBushy { get; }

    public bool AllowMergeJoin { get; }

    public bool ForceHash { get; }

    public bool ForceMerge { get; }

    public bool ForceLoop { get; }

    public bool DisableRowGoal { get; }

    public bool ForceOrderGroup { get; }

    public bool ForceHashGroup { get; }

    public bool NoPerformanceSpool { get; }

    public EngineGroup Group => Memo.GetGroup(GroupId);

    public DeliveredPlan? OptimizeChild(int childGroupId, RequiredProperties required) =>
        _optimizeChild(childGroupId, required);
}

public readonly record struct EngineSubstitute(EngineGroupExpr? LogicalExpr, DeliveredPlan? PhysicalPlan)
{
    public static EngineSubstitute FromLogical(EngineGroupExpr expr) => new(expr, null);

    public static EngineSubstitute FromPhysical(DeliveredPlan plan) => new(null, plan);
}

public interface IEngineRule
{
    int RuleId { get; set; }

    string Name { get; }

    EngineRuleKind Kind { get; }

    EngineStages Stages { get; }

    bool Matches(EngineGroupExpr expr, EngineRuleContext context);

    int Promise(EngineGroupExpr expr, EngineRuleContext context);

    IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context);
}
