using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine;

public readonly record struct SearchSettings(CardinalityModelOptions CeOptions, CostModelContext CostContext);

public readonly record struct SearchSwitches(bool AllowJoinCommute, bool AllowBushy, bool AllowMergeJoin, bool ForceHash, bool ForceMerge, bool ForceLoop, bool DisableRowGoal = false, bool ForceOrderGroup = false, bool ForceHashGroup = false, bool NoPerformanceSpool = false)
{
    public bool DisableLeftJoins { get; init; }

    public bool DisableRightJoins { get; init; }
}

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
        DisableLeftJoins = switches.DisableLeftJoins;
        DisableRightJoins = switches.DisableRightJoins;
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

    public bool DisableLeftJoins { get; }

    public bool DisableRightJoins { get; }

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

    public RequiredProperties ForInput(RequiredProperties child, PhysicalOperatorKind parent, bool returnsOneRow = false)
    {
        ArgumentNullException.ThrowIfNull(child);
        return child with { Halloween = RequiredProperties.Halloween?.ForInput(parent, returnsOneRow) };
    }

    public RequiredProperties ForJoinInput(RequiredProperties child, EngineGroup input)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(input);
        return RequiredProperties.Halloween is { } halloween
            ? child with { Halloween = halloween.ForJoinInput(input.Properties.Tables) }
            : child;
    }

    public RequiredProperties ForHashBuildInput(RequiredProperties child, EngineGroup input)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(input);
        return RequiredProperties.Halloween is { } halloween
            ? child with { Halloween = halloween.ForHashBuildInput(input.Properties.Tables, !Group.Properties.OuterRefs.IsEmpty) }
            : child;
    }

    public RequiredProperties PassBitmaps(RequiredProperties child)
    {
        ArgumentNullException.ThrowIfNull(child);
        return child with { Bitmaps = RequiredProperties.Bitmaps };
    }

    public RequiredProperties JoinBitmaps(
        RequiredProperties child,
        JoinKind kind,
        int childIndex,
        int childGroupId,
        int otherGroupId,
        bool innerCanBeParallel = true)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (RequiredProperties.Bitmaps.Equals(BitmapContext.Empty)
            || !BitmapContext.CanPush(kind, childIndex, innerCanBeParallel, CeOptions.EffectiveCompatibilityLevel))
        {
            return child;
        }

        var inherited = RequiredProperties.Bitmaps.Inherit(
            BaseTables(childGroupId),
            BaseTables(otherGroupId),
            false,
            CeOptions.EffectiveCompatibilityLevel);
        return child with { Bitmaps = inherited };
    }

    public RequiredProperties ProbeBitmaps(RequiredProperties probe, RelJoin join, int buildGroupId, int probeGroupId)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(join);
        var keys = join.Predicates.Where(static p => p.Operator == ComparisonOperator.Equal).Select(static p => p.RightCol).ToList();
        if (join.Kind is JoinKind.FullOuter or JoinKind.RightOuter or JoinKind.RightAntiSemi || keys.Count == 0)
        {
            return probe;
        }

        var factor = RequiredProperties.Bitmaps.Inherit(
            BaseTables(buildGroupId),
            BaseTables(probeGroupId),
            false,
            CeOptions.EffectiveCompatibilityLevel).BuildSideFactor;
        var swapped = join.Predicates.Select(static p => new JoinColPredicate(p.RightCol, p.LeftCol, ScalarOp.FlipComparison(p.Operator), p.IsNullSafeEqual));
        var semiJoin = new RelJoin(join.Right, join.Left, JoinKind.LeftSemi, EquatableList.From(swapped), join.ResidualPredicate);
        var semiJoinRows = Memo.SemiJoinRows(probeGroupId, buildGroupId, semiJoin, CeOptions);
        if (join.Kind == JoinKind.Inner)
        {
            semiJoinRows = Math.Min(semiJoinRows, Group.EstimatedRows);
        }

        var probability = BitmapContext.Probability(Memo.GetGroup(probeGroupId).EstimatedRows, semiJoinRows, factor);
        var gets = BaseGets(probeGroupId);
        var keyTables = keys
            .Select(key => gets.Find(get => get.OutputCols.Contains(key)) is { } owner ? owner.OutputCols[0] : (ColRefId?)null)
            .ToList();
        var stringKey = keys.TrueForAll(key => Memo.ColRefs.Get(key).Type?.Category
            is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar);
        return probe with { Bitmaps = probe.Bitmaps.WithBitmap(keyTables, probability, false, stringKey) };
    }

    private List<ColRefId> BaseTables(int groupId) => BaseGets(groupId).ConvertAll(static get => get.OutputCols[0]);

    internal List<RelGet> BaseGets(int groupId)
    {
        var expression = Memo.GetGroup(groupId).Expressions[0];
        return expression.Op is RelGet { OutputCols.Count: > 0 } get
            ? [get]
            : expression.ChildGroupIds.SelectMany(BaseGets).ToList();
    }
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
