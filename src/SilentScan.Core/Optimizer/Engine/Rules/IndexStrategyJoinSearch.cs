using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class IndexStrategyJoinSearch(EngineRuleContext context, int tableGroupId)
{
    public PhysicalPlanNode? Implement(IndexStrategyJoinIdx join)
    {
        ArgumentNullException.ThrowIfNull(join);

        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var plan = context.OptimizeChild(Group(join, join), context.PassBitmaps(new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel)));
        return plan?.Node;
    }

    private int Group(IndexStrategyLogical expression, IndexStrategyJoinIdx parent)
    {
        switch (expression)
        {
            case IndexStrategyAccess access:
                var order = access.OrderedByLocator
                    ? EquatableList.From(parent.Predicates.Select(static predicate => new ColRefSortKey(predicate.LeftCol)).ToList())
                    : EquatableList<ColRefSortKey>.Empty;
                return context.Memo.InsertPlannedAccess(
                    new RelPlannedAccess(new DeliveredPlan(access.Node, order, ColRefSet.Empty, access.Node.IsParallel, IsBatchMode: false)),
                    tableGroupId);

            case IndexStrategyJoinIdx join:
                return context.Memo.InsertJoinIdx(
                    new RelJoinIdx(join.Predicates, join.Rows) { BuildColumns = join.BuildColumns },
                    Group(join.Left, join),
                    Group(join.Right, join));

            default:
                throw new NotSupportedException("The index join has an input that is not an index access.");
        }
    }
}
