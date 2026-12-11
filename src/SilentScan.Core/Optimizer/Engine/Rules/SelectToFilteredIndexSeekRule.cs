using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class SelectToFilteredIndexSeekRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "SelectToFilteredIndexSeek";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.TrivialPlan | EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 16;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSelect && expr.ChildGroupIds.Count == 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var sel = (RelSelect)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        var getExpr = childGroup.Expressions.FirstOrDefault(e => e.Op is RelGet);
        if (getExpr?.Op is not RelGet get || get.TableHints?.ForceScan == true)
        {
            yield break;
        }

        var table = get.Table;
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };
        var totalRows = Math.Max(1.0, group.BaseRows);
        var tablePages = EngineAccessHelper.EstimateTablePages(table, totalRows);

        var queryConstraint = ConstraintProperty.ExtractFromScalar(sel.Predicate, group.Properties.EquivalenceClasses);

        foreach (var index in table.Indexes)
        {
            if (!index.IsFiltered || !EngineAccessHelper.IsBTreeIndex(index) || index.KeyColumns.Count == 0)
            {
                continue;
            }

            if (!EngineAccessHelper.IsIndexAllowedByHints(index, get.TableHints))
            {
                continue;
            }

            var filterConstraint = ConstraintProperty.ExtractFromFilterDefinition(index.FilterDefinition, get.ColumnBindings, context.Memo.ColRefs);
            if (filterConstraint.Domains.Count == 0 || !queryConstraint.Implies(filterConstraint))
            {
                continue;
            }

            var (seekPred, residualPred, eqBound) = EngineAccessHelper.SplitSargablePredicate(
                index,
                sel.Predicate,
                get.ColumnBindings,
                context.Memo.ColRefs,
                context.CeOptions.EffectiveCompatibilityLevel);
            if (seekPred is null)
            {
                continue;
            }

            if (EngineAccessHelper.HasPlanAffectingImplicitConvertOnSeekKeys(
                index,
                seekPred,
                get.ColumnBindings,
                context.Memo.ColRefs,
                context.CeOptions.EffectiveCompatibilityLevel,
                context.Memo.Catalog))
            {
                continue;
            }

            var seekSel = EngineCardinalityBridge.EstimateSelectivity(table, seekPred, context.Memo.ColRefs, context.CeOptions);
            var seekRows = CardinalityConstants.ApplyRowFloor(totalRows * seekSel, context.CeOptions.DisableOneRowFloor);
            var order = EngineAccessHelper.GetIndexOrder(index, get.ColumnBindings);
            var singlePointFilteredCols = filterConstraint.Domains
                .Where(kv => !kv.Value.AllowsNull
                    && kv.Value.Intervals is [{ Low: var low, High: var high }]
                    && low.IsInclusive && high.IsInclusive && low.CompareTo(high) == 0)
                .Select(kv => kv.Key)
                .ToHashSet();
            var requiredCols = get.OutputCols.Where(c => !singlePointFilteredCols.Contains(c)).ToList();
            var planNode = EngineAccessHelper.BuildIndexSeekPlan(
                table,
                index,
                requiredCols,
                seekPred,
                residualPred,
                totalRows,
                seekRows,
                group.EstimatedRows,
                group.AverageRowBytes,
                tablePages,
                parallel,
                ctx,
                context.Memo.ColRefs);

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(planNode, order, eqBound, parallel, IsBatchMode: false));
        }
    }
}
