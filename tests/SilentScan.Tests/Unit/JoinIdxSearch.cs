using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Rules;

namespace SilentScan.Tests.Unit;

internal static class JoinIdxSearch
{
    public static EngineRuleContext Context(EngineMemo memo, int groupId, SearchSettings settings, RequiredProperties required)
    {
        EngineRuleContext Create(int id, RequiredProperties properties) =>
            new(memo, id, EngineStages.Search1, settings, properties, new SearchSwitches(true, true, true, false, false, false), Optimize);

        DeliveredPlan? Optimize(int id, RequiredProperties properties)
        {
            var context = Create(id, properties);
            IEngineRule[] rules = [new PlannedAccessRule(), new JoinIdxToHashJoinRule(), new JoinIdxToMergeJoinRule()];
            var group = memo.GetGroup(id);
            return group.Expressions
                .SelectMany(expression => rules
                    .Where(rule => rule.Matches(expression, context))
                    .SelectMany(rule => rule.Apply(expression, context)))
                .Select(substitute => EnginePropertyEnforcer.Enforce(
                    substitute.PhysicalPlan!,
                    properties,
                    group.Properties.EquivalenceClasses,
                    memo.ColRefs,
                    settings.CostContext,
                    group.Properties.OutputCols.Count,
                    false))
                .MinBy(static plan => plan.Node.Cost.SubtreeCost);
        }

        return Create(groupId, required);
    }
}
