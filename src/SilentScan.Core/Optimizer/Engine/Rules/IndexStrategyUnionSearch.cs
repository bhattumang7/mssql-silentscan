using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class IndexStrategyUnionSearch(EngineRuleContext context, int tableGroupId)
{
    public ColRefSet? RequiredColumns() => context.Memo.ColumnsRequiredFrom(context.Group.GroupId);

    public EquatableList<ColRefId> Locator()
    {
        var get = Get();
        var clustered = get.Table.Indexes.FirstOrDefault(static index => index.IsClustered && !index.IsDisabled);
        if (clustered is not { IsUnique: true })
        {
            throw new NotSupportedException("The row locator of a heap or a non-unique clustered index is not available.");
        }

        return EquatableList.From(clustered.KeyColumns
            .Select(name => get.ColumnBindings
                .First(binding => string.Equals(binding.ColumnName, name, StringComparison.OrdinalIgnoreCase))
                .ColRef)
            .ToList());
    }

    public IndexStrategyConstructorInput? ArmStrategy(
        IReadOnlyList<ScalarOp> predicates,
        IReadOnlyList<ColRefId> requiredColumns)
    {
        var request = new IndexStrategyFactoryRequest(
            context.Memo.GetGroup(tableGroupId),
            context.Memo.ColRefs,
            predicates,
            requiredColumns,
            IndexStrategyInputFactory.Context(context.CeOptions, context.Memo.Catalog))
        {
            CeOptions = context.CeOptions,
            OutputColumns = ColRefSet.From(requiredColumns),
        };
        if (IndexStrategyInputFactory.TryCreate(request) is not { Sources: { } sources })
        {
            return null;
        }

        var rows = IndexStrategyIndexBuildCallees.DerivedRows(sources, Enumerable.Range(0, sources.Conjuncts.Count));
        return IndexStrategyInputFactory.TryCreate(request with { Selectivity = rows });
    }

    public PhysicalPlanNode? Implement(
        IReadOnlyList<IndexStrategyUnionArm> arms,
        EquatableList<ColRefId> locator,
        double distinctRows)
    {
        ArgumentNullException.ThrowIfNull(arms);

        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var union = new RelUnionArms(locator);
        var unionId = context.Memo.InsertUnionArms(
            union,
            arms.Select(arm => context.Memo.InsertPlannedAccess(new RelPlannedAccess(arm.Plan), tableGroupId)).ToList(),
            tableGroupId);
        var distinctId = context.Memo.InsertDistinct(
            new RelGroupBy(union, locator, locator, HasAggregateExpressions: false),
            unionId,
            distinctRows,
            context.Group.GroupId);
        return context.OptimizeChild(distinctId, context.PassBitmaps(new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel)))?.Node;
    }

    private RelGet Get() =>
        context.Memo.GetGroup(tableGroupId).Expressions.Select(static expression => expression.Op).OfType<RelGet>().First();
}
