using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class ProbeFilterScanRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "ProbeFilterScan";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelProbeFilter
        && expr.ChildGroupIds.Count == 1
        && context.RequiredProperties.Parallel
        && context.CostContext.EffectiveDop > 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var filter = (RelProbeFilter)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var childGroup = context.Memo.GetGroup(childId);
        var childPlan = context.OptimizeChild(childId, RequiredProperties.AnyParallel with { PreferBatchMode = context.RequiredProperties.PreferBatchMode });
        if (childPlan is null || ScanPredicateCost.TryUnits(filter.Condition()) is not { } units)
        {
            yield break;
        }

        var node = childPlan.Node;
        var filtersBelow = childGroup.Expressions[0].Op is RelSelect;
        var chargedUnits = filtersBelow && filter.Predicate is not null ? ScanPredicateCost.TryUnits(filter.Predicate) : null;
        var rows = childGroup.BaseRows;
        var cpu = ScanPredicateCost.PerExecutionCpu(rows, units)
            - (chargedUnits is { } charged ? ScanPredicateCost.PerExecutionCpu(rows, charged) : 0.0);
        if (node.IsParallel)
        {
            cpu /= context.CostContext.EffectiveDop;
        }

        var cost = node.Cost with { SubtreeCost = node.Cost.SubtreeCost + cpu, Lines = null };
        var probed = node with
        {
            EstimatedRows = filter.Predicate is null ? node.EstimatedRows : context.Group.EstimatedRows,
            Cost = cost,
            Metadata = node.Details with { PushedFilterCost = node.Details.PushedFilterCost + cpu },
        };
        yield return EngineSubstitute.FromPhysical(childPlan with { Node = probed });
    }
}
