using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class BatchModeWindowRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "BatchModeWindow";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        EngineImplementationPromise.ForSequenceProject(context);

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSequenceProject seq
        && expr.ChildGroupIds.Count == 1
        && context.CeOptions.EffectiveCompatibilityLevel >= 130
        && (!seq.HasFramingClause || seq.IsWindowAggregate)
        && !seq.RequiresRowMode
        && ((context.CostContext.ColumnstoreBatchModeEnabled && HasColumnstoreSource(context.Memo.GetGroup(expr.ChildGroupIds[0])))
            || (context.CostContext.BatchModeEnabled
                && context.CeOptions.EffectiveCompatibilityLevel >= 150
                && context.Group.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold
                && Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(context.Group.Properties.OutputCols, context.Memo.ColRefs)));

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var seq = (RelSequenceProject)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var sortOrder = WindowSortHelper.BuildRequiredOrder(seq, context.RequiredProperties);
        var childPlan = context.OptimizeChild(childId, context.ForInput(new RequiredProperties(sortOrder, parallel, PreferBatchMode: true), PhysicalOperatorKind.WindowAggregate));
        if (childPlan is null)
        {
            yield break;
        }

        var cost = OperatorCostModel.CostWindowAggregate(childPlan.Node.Cost, group.EstimatedRows, ctx, isBatchMode: true);

        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.WindowAggregate,
            "Window Aggregate (Batch)",
            group.EstimatedRows,
            group.AverageRowBytes,
            cost,
            [childPlan.Node],
            new PhysicalPlanMetadata())
        {
            IsParallel = parallel,
            IsBatchMode = true,
        };

        var delivered = WindowSortHelper.ComputeDeliveredOrder(childPlan.DeliveredOrder, sortOrder, context.RequiredProperties.RequiredOrder);
        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, delivered, childPlan.EqualityBound, parallel, IsBatchMode: true));
    }

    private static bool HasColumnstoreSource(EngineGroup childGroup) =>
        childGroup.SingleTable is { Indexes: { } idxs } && idxs.Any(i => i.IsColumnstore && !i.IsDisabled);
}
