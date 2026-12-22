using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyPlanSourceOptions
{
    public PhysicalPlanNode? PrebuiltPlan { get; init; }

    public IReadOnlyList<PhysicalPlanNode>? FilteredPlans { get; init; }

    public IReadOnlyList<SortKey> SortOrder { get; init; } = [];

    public bool RemapsOutput { get; init; }
}

public sealed class IndexStrategyPlanSource(
    IndexStrategyPlanAssembler assembler,
    IndexStrategySelection selection,
    IndexStrategyPlanSourceOptions options) : IIndexStrategySolutionSource<PhysicalPlanNode>
{
    private int _filtered;

    public bool HasForcedSet => selection.OffersBase;

    public int IndexCount => selection.ChosenCount;

    public int MinimumJoinSize => selection.SeekCount;

    public PhysicalPlanNode? PrebuiltPlan => options.PrebuiltPlan;

    public bool HasFilteredStrategy => options.FilteredPlans is not null;

    public bool RequiresSort => options.SortOrder.Count > 0 && selection.IsOptimal;

    public bool FirstIndexProvidesOrder =>
        selection.Chosen.Count > 0
        && assembler.Input.Candidates[selection.Chosen[0]] is { } first
        && (first.Flags & 1) != 0;

    public bool HasOutputRemap => options.RemapsOutput;

    public IndexStrategySolution<PhysicalPlanNode> AssembleForcedSet() =>
        new(assembler.Assemble([selection.BasePosition]).Plan, selection.BasePosition);

    public IndexStrategySolution<PhysicalPlanNode> AssembleIndexJoin(int indexCount)
    {
        var ordinals = selection.Chosen.Take(indexCount).ToList();
        return new IndexStrategySolution<PhysicalPlanNode>(assembler.Assemble(ordinals).Plan, ordinals[0]);
    }

    public PhysicalPlanNode? NextFilteredSolution() =>
        options.FilteredPlans is { } plans && _filtered < plans.Count ? plans[_filtered++] : null;

    public PhysicalPlanNode AddSort(PhysicalPlanNode plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var input = assembler.Input;
        var context = input.Parallel ? input.CostContext : input.CostContext with { EffectiveDop = 1 };
        return new PhysicalPlanNode(
            PhysicalOperatorKind.Sort,
            "Sort",
            plan.EstimatedRows,
            plan.AverageRowBytes,
            OperatorCostModel.CostSort(plan.Cost, plan.EstimatedRows, plan.AverageRowBytes, context),
            [plan])
        {
            IsParallel = plan.IsParallel,
            DeliveredOrder = options.SortOrder,
        };
    }

    public PhysicalPlanNode AddRemap(PhysicalPlanNode plan) => plan;
}
