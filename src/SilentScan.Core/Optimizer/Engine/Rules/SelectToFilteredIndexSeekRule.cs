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

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSelect ? EngineImplementationPromise.ForIndexStrategy(expr) : EngineImplementationPromise.IndexStrategy;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelSelect && expr.ChildGroupIds.Count == 1 && !SelectToIndexSeekRule.DriverCovers(expr, context);

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (!EngineAccessHelper.TryBuildSeekRuleContext(expr, context, out var seekCtx))
        {
            yield break;
        }

        var get = seekCtx.Get;
        var table = get.Table;
        var queryConstraint = ConstraintProperty.ExtractFromScalar(
            seekCtx.Select.Predicate,
            ColRefSet.From(get.ColumnBindings.Select(binding => binding.ColRef)),
            context.Group.Properties.EquivalenceClasses,
            context.Memo.ColRefs);

        foreach (var index in table.Indexes)
        {
            if (!index.IsFiltered
                || !EngineAccessHelper.IsBTreeIndex(index)
                || index.KeyColumns.Count == 0
                || !EngineAccessHelper.IsIndexAllowedByHints(index, get.TableHints))
            {
                continue;
            }

            var filterConstraint = ConstraintProperty.ExtractFromFilterDefinition(index.FilterDefinition, get.ColumnBindings, context.Memo.ColRefs, out var hasResidual);
            if (hasResidual || filterConstraint.Domains.Count == 0 || !queryConstraint.Implies(filterConstraint))
            {
                continue;
            }

            var singlePointFilteredCols = filterConstraint.Domains
                .Where(kv => !kv.Value.AllowsNull
                    && kv.Value.Intervals is [{ Low: var low, High: var high }]
                    && low.IsInclusive && high.IsInclusive && low.CompareTo(high) == 0)
                .Select(kv => kv.Key)
                .ToHashSet();
            var requiredCols = get.OutputCols.Where(c => !singlePointFilteredCols.Contains(c)).ToList();
            if (EngineAccessHelper.TryBuildIndexSeekDeliveredPlan(index, seekCtx, requiredCols, context) is { } delivered)
            {
                yield return EngineSubstitute.FromPhysical(delivered);
            }
        }
    }
}
