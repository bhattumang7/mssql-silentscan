using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class WindowSortElisionRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "WindowSortElision";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSequenceProject && expr.ChildGroupIds.Count == 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var seq = (RelSequenceProject)expr.Op;
        return WindowSortHelper.ApplyRowMode(
            seq,
            expr.ChildGroupIds[0],
            context,
            seq.IsWindowAggregate ? "Window Spool" : "Sequence Project");
    }
}

internal static class WindowSortHelper
{
    public static EquatableList<ColRefSortKey> BuildRequiredOrder(RelSequenceProject seq, RequiredProperties parentReq)
    {
        var reqKeys = new List<ColRefSortKey>(seq.PartitionByCols.Count + seq.OrderBy.Count);
        var addedPart = new HashSet<ColRefId>();
        var partSet = seq.PartitionByCols.ToHashSet();

        if (partSet.Count > 0 && parentReq.RequiredOrder.Count > 0)
        {
            var prefixLimit = Math.Min(parentReq.RequiredOrder.Count, partSet.Count);
            for (var i = 0; i < prefixLimit; i++)
            {
                var reqKey = parentReq.RequiredOrder[i];
                if (partSet.Contains(reqKey.ColRef) && addedPart.Add(reqKey.ColRef))
                {
                    reqKeys.Add(reqKey);
                }
                else
                {
                    break;
                }
            }
        }

        foreach (var p in seq.PartitionByCols.Where(p => addedPart.Add(p)))
        {
            reqKeys.Add(new ColRefSortKey(p));
        }

        foreach (var o in seq.OrderBy)
        {
            reqKeys.Add(o);
        }

        return EquatableList.From(reqKeys);
    }

    public static EquatableList<ColRefSortKey> ComputeDeliveredOrder(
        EquatableList<ColRefSortKey> childDelivered,
        EquatableList<ColRefSortKey> sortOrder,
        EquatableList<ColRefSortKey> parentReqOrder)
    {
        if (parentReqOrder.Count > 0
            && childDelivered.Count >= parentReqOrder.Count
            && RequiredProperties.OrderSatisfies(childDelivered, parentReqOrder, ColRefSet.Empty, ColRefEquivalenceClasses.Empty, allowBackwardScan: true))
        {
            return childDelivered;
        }

        return childDelivered.Count > sortOrder.Count ? childDelivered : sortOrder;
    }

    public static IEnumerable<EngineSubstitute> ApplyRowMode(
        RelSequenceProject seq,
        int childId,
        EngineRuleContext context,
        string description)
    {
        var group = context.Group;
        var forcesSerialZone = seq.PartitionByCols.Count == 0
            && (seq.IsWindowAggregate || context.CeOptions.EffectiveCompatibilityLevel < 160);
        var parallel = !forcesSerialZone && context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var sortOrder = BuildRequiredOrder(seq, context.RequiredProperties);
        var supportsRowGoal = !seq.IsWindowAggregate || (seq.PartitionByCols.Count == 0 && !seq.HasFramingClause);
        var rowGoal = context.RequiredProperties.RowGoal > 0.0 && supportsRowGoal
            ? context.RequiredProperties.RowGoal
            : 0.0;

        var childPlan = context.OptimizeChild(childId, context.ForInput(new RequiredProperties(sortOrder, parallel, RowGoal: rowGoal), PhysicalOperatorKind.WindowAggregate));
        if (childPlan is null)
        {
            yield break;
        }

        var effectiveRows = rowGoal > 0.0 ? Math.Min(group.EstimatedRows, rowGoal) : group.EstimatedRows;
        var cost = OperatorCostModel.CostComputeScalar(childPlan.Node.Cost, effectiveRows, ctx);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.Filter,
            description,
            effectiveRows,
            group.AverageRowBytes,
            cost,
            [childPlan.Node],
            new PhysicalPlanMetadata())
        {
            IsParallel = parallel,
        };

        var delivered = ComputeDeliveredOrder(childPlan.DeliveredOrder, sortOrder, context.RequiredProperties.RequiredOrder);
        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, delivered, childPlan.EqualityBound, parallel, IsBatchMode: false));
    }
}
