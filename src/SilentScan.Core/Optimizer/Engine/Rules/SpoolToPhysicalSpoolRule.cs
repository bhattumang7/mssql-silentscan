using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SpoolToPhysicalSpoolRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SpoolToPhysicalSpool";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSpool or RelRecRef;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        if (expr.Op is RelRecRef recRef)
        {
            var readerCpu = CostConstants.ComputeScalarCpuPerRow * group.EstimatedRows;
            var readerCost = new OperatorCost(0.0, readerCpu, readerCpu, 0.0, 0.0, 0.0, 0.0);
            var readerNode = new PhysicalPlanNode(
                PhysicalOperatorKind.TableSpool,
                $"Table Spool (Lazy Spool, {recRef.SpoolName})",
                group.EstimatedRows,
                group.AverageRowBytes,
                readerCost,
                [],
                new PhysicalPlanMetadata())
            {
                IsParallel = parallel,
            };
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(readerNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: false));
            yield break;
        }

        if (expr.Op is RelSpool spool && expr.ChildGroupIds.Count == 1)
        {
            var childPlan = context.OptimizeChild(expr.ChildGroupIds[0], new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel));
            if (childPlan is null)
            {
                yield break;
            }

            var spoolCost = OperatorCostModel.CostTableSpool(
                childPlan.Node.Cost,
                group.EstimatedRows,
                group.AverageRowBytes,
                Math.Max(1, spool.OutputCols.Count),
                ctx);
            var desc = spool.IsRecursive
                ? $"Index Spool (Recursive, {spool.SpoolName})"
                : $"Table Spool ({spool.SpoolName})";
            var node = new PhysicalPlanNode(
                PhysicalOperatorKind.TableSpool,
                desc,
                group.EstimatedRows,
                group.AverageRowBytes,
                spoolCost,
                [childPlan.Node],
                new PhysicalPlanMetadata())
            {
                IsParallel = parallel,
            };
            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: false));
        }
    }
}
