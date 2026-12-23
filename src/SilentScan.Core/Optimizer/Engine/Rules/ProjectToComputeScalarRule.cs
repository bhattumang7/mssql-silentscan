using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class ProjectToComputeScalarRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "ProjectToComputeScalar";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelProject && expr.ChildGroupIds.Count == 1;

    private static (Dictionary<ColRefId, ColRefId> AliasToSource, Dictionary<ColRefId, List<ColRefId>> SourceToTargets, HashSet<ColRefId> OverwrittenNonIdentity) ClassifyAssignments(RelProject proj)
    {
        var aliasToSource = new Dictionary<ColRefId, ColRefId>();
        var sourceToTargets = new Dictionary<ColRefId, List<ColRefId>>();
        var overwrittenNonIdentity = new HashSet<ColRefId>();
        foreach (var assignment in proj.Assignments)
        {
            if (assignment.Expression is ScaColRef src)
            {
                aliasToSource[assignment.OutputCol] = src.ColRef;
                if (!sourceToTargets.TryGetValue(src.ColRef, out var targets))
                {
                    targets = [];
                    sourceToTargets[src.ColRef] = targets;
                }

                targets.Add(assignment.OutputCol);
            }
            else
            {
                overwrittenNonIdentity.Add(assignment.OutputCol);
            }
        }

        return (aliasToSource, sourceToTargets, overwrittenNonIdentity);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var proj = (RelProject)expr.Op;
        if (proj.Assignments.Count == 0)
        {
            var passPlan = context.OptimizeChild(expr.ChildGroupIds[0], context.RequiredProperties);
            if (passPlan is not null)
            {
                yield return EngineSubstitute.FromPhysical(WithGroupRows(passPlan, expr.ChildGroupIds[0], context));
            }

            yield break;
        }

        var (aliasToSource, sourceToTargets, overwrittenNonIdentity) = ClassifyAssignments(proj);

        var mappedReqOrder = RemapRequiredOrder(
            context.RequiredProperties.RequiredOrder,
            aliasToSource,
            overwrittenNonIdentity);

        var computes = !proj.Assignments.All(a => a.Expression is ScaColRef or ScaAggFunc);
        var childReq = context.RequiredProperties with { RequiredOrder = mappedReqOrder };
        var unbound = !context.Memo.GetGroup(expr.ChildGroupIds[0]).Properties.OuterRefs.IsEmpty;
        if (computes)
        {
            childReq = childReq with { Context = LoopJoinChildContext.Rebind(childReq.Context, unbound) };
        }

        var childPlan = context.OptimizeChild(expr.ChildGroupIds[0], childReq);
        if (childPlan is null)
        {
            yield break;
        }

        var deliveredOrder = RemapDeliveredOrder(
            childPlan.DeliveredOrder,
            context.RequiredProperties.RequiredOrder,
            proj.OutputCols,
            sourceToTargets,
            overwrittenNonIdentity);

        var eqBound = childPlan.EqualityBound;
        foreach (var assignment in proj.Assignments)
        {
            if (assignment.Expression is ScaConst
                || (assignment.Expression is ScaColRef s && childPlan.EqualityBound.Contains(s.ColRef)))
            {
                eqBound = eqBound.Add(assignment.OutputCol);
            }
        }

        var cost = !computes
            ? childPlan.Node.Cost
            : OperatorCostModel.CostComputeScalar(childPlan.Node.Cost, childPlan.Node.EstimatedRows, context.CostContext, childHasUnboundParameters: unbound);
        var node = childPlan.Node with { Cost = cost };
        yield return EngineSubstitute.FromPhysical(
            childPlan with
            {
                Node = node,
                DeliveredOrder = deliveredOrder,
                EqualityBound = eqBound,
            });
    }

    private static DeliveredPlan WithGroupRows(DeliveredPlan plan, int childGroupId, EngineRuleContext context)
    {
        var childRows = context.Memo.GetGroup(childGroupId).EstimatedRows;
        var groupRows = context.Group.EstimatedRows;
        return plan.Node.EstimatedRows == childRows && childRows != groupRows
            ? plan with { Node = plan.Node with { EstimatedRows = groupRows } }
            : plan;
    }

    private static EquatableList<ColRefSortKey> RemapRequiredOrder(
        EquatableList<ColRefSortKey> requiredOrder,
        Dictionary<ColRefId, ColRefId> aliasToSource,
        HashSet<ColRefId> overwrittenNonIdentity)
    {
        if (requiredOrder.Count == 0)
        {
            return EquatableList<ColRefSortKey>.Empty;
        }

        var list = new List<ColRefSortKey>(requiredOrder.Count);
        foreach (var rk in requiredOrder)
        {
            if (overwrittenNonIdentity.Contains(rk.ColRef))
            {
                return EquatableList<ColRefSortKey>.Empty;
            }

            list.Add(aliasToSource.TryGetValue(rk.ColRef, out var innerCol)
                ? new ColRefSortKey(innerCol, rk.Descending)
                : rk);
        }

        return EquatableList.From(list);
    }

    private static EquatableList<ColRefSortKey> RemapDeliveredOrder(
        EquatableList<ColRefSortKey> childDelivered,
        EquatableList<ColRefSortKey> requiredOrder,
        EquatableList<ColRefId> projOutputs,
        Dictionary<ColRefId, List<ColRefId>> sourceToTargets,
        HashSet<ColRefId> overwrittenNonIdentity)
    {
        if (childDelivered.Count == 0)
        {
            return EquatableList<ColRefSortKey>.Empty;
        }

        var outSet = projOutputs.ToHashSet();
        var reqSet = requiredOrder.Select(k => k.ColRef).ToHashSet();
        var mapped = new List<ColRefSortKey>(childDelivered.Count);
        foreach (var dk in childDelivered)
        {
            if (overwrittenNonIdentity.Contains(dk.ColRef))
            {
                break;
            }

            if (sourceToTargets.TryGetValue(dk.ColRef, out var aliases))
            {
                var preferred = aliases.FirstOrDefault(a => reqSet.Contains(a));
                if (preferred != default)
                {
                    mapped.Add(new ColRefSortKey(preferred, dk.Descending));
                    continue;
                }

                if (outSet.Contains(dk.ColRef))
                {
                    mapped.Add(dk);
                    continue;
                }

                mapped.Add(new ColRefSortKey(aliases[0], dk.Descending));
            }
            else
            {
                mapped.Add(dk);
            }
        }

        return EquatableList.From(mapped);
    }
}
