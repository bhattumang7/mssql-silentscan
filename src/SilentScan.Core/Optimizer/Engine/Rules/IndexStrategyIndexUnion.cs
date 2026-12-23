using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyUnionArm(DeliveredPlan Plan, double Rows);

public static class IndexStrategyIndexUnion
{
    private const int LogicalOperator = 0x59;
    private const int OrKind = 2;
    private const int EqualityPredicateKind = 1;
    private const int MergedState = 1;
    private const int NotSimpleState = 2;
    private const double CheapArmRows = 50.0;
    private const double FractionScale = 100.0;

    public static PhysicalPlanNode? Generate(
        IndexStrategyDriverInput input,
        IndexStrategyUnionSearch search,
        IndexStrategyState state,
        IndexStrategyAccessPathResult paths,
        int conjunct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(search);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(paths);

        var strategy = input.Strategy;
        var required = search.RequiredColumns()
            ?? throw new NotSupportedException("The columns the index union has to produce are not available.");
        var locator = search.Locator();
        var eligible = Enumerable.Range(0, state.Predicates.Count)
            .Where(i => !IndexStrategyDriver.IsImplied(state.Predicates[i]))
            .ToList();
        var union = state.Predicates[conjunct];
        var added = eligible
            .Where(i => i != conjunct
                && state.Predicates[i].Kind != EqualityPredicateKind
                && (union.Kind == EqualityPredicateKind || state.Predicates[i].Column != union.Column))
            .ToList();
        var hinted = strategy.Get.Hints is { } hints && (hints.Flags & IndexStrategyDriver.UnionHintBit) != 0;
        var lowest = paths.Candidates
            .OfType<IndexStrategyCoveringCandidate>()
            .Select(static candidate => candidate.SeekCardinality)
            .Where(static rows => !double.IsNaN(rows))
            .DefaultIfEmpty(double.NaN)
            .Min();
        var tableRows = strategy.Table.CardinalityObjectRows ?? 0.0;

        var arms = new List<IndexStrategyUnionArm>();
        var summed = 0.0;
        foreach (var disjunct in MergeSimpleConstEqualities(state.Conjuncts[conjunct]))
        {
            var predicates = Conjuncts(disjunct).Concat(added.Select(i => Source(state.Conjuncts[i]))).ToList();
            if (Arm(input, search, predicates, locator) is not { } arm)
            {
                return null;
            }

            summed += arm.Rows;
            if (!hinted && (summed > lowest
                || state.Conjuncts.Count > 1 && arm.Rows > CheapArmRows && summed * FractionScale > tableRows))
            {
                return null;
            }

            arms.Add(arm);
        }

        var applied = new SortedSet<int>(added) { conjunct };
        var sources = strategy.Sources
            ?? throw new NotSupportedException("The catalog facts behind the strategy are not available.");
        var distinctRows = IndexStrategyIndexBuildCallees.DerivedRows(sources with { Conjuncts = state.Conjuncts }, applied);
        if (search.Implement(arms, locator, distinctRows) is not { } distinct)
        {
            return null;
        }

        var remaining = new SortedSet<int>(eligible.Except(applied));
        var assembler = new IndexStrategyPlanAssembler(IndexStrategyDriver.PlanInput(input, state, paths));
        return assembler.Complete(
            distinct,
            required.Except(ColRefSet.From(locator)),
            remaining,
            state.ClusteredBaseIndexPosition,
            strategy.Selectivity);
    }

    public static IReadOnlyList<ScalarOp> MergeSimpleConstEqualities(IndexStrategyConjunct disjunction)
    {
        ArgumentNullException.ThrowIfNull(disjunction);

        var disjuncts = Disjuncts(disjunction).Select(Source).ToList();
        var states = new int[disjuncts.Count];
        var merged = new List<ScalarOp>();
        for (var i = 0; i < disjuncts.Count; i++)
        {
            if (states[i] == MergedState)
            {
                continue;
            }

            if (states[i] != 0 || SimpleEqualityColumn(disjuncts[i]) is not { } column)
            {
                merged.Add(disjuncts[i]);
                continue;
            }

            var group = new List<ScalarOp> { disjuncts[i] };
            for (var j = i + 1; j < disjuncts.Count; j++)
            {
                if (states[j] != 0)
                {
                    continue;
                }

                if (SimpleEqualityColumn(disjuncts[j]) is not { } other)
                {
                    states[j] = NotSimpleState;
                }
                else if (other == column)
                {
                    group.Add(disjuncts[j]);
                    states[j] = MergedState;
                }
            }

            merged.Add(group.Count > 1 ? new ScaLogical(LogicalBoolOp.Or, EquatableList.From(group)) : disjuncts[i]);
        }

        return merged.Count == 1 ? disjuncts : merged;
    }

    private static ColRefId? SimpleEqualityColumn(ScalarOp op) =>
        op is ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaColRef column, Right: ScaConst }
            ? column.ColRef
            : null;

    private static IEnumerable<IndexStrategyConjunct> Disjuncts(IndexStrategyConjunct conjunct) =>
        conjunct.OperatorId == LogicalOperator && conjunct.LogicalKind == OrKind
            ? conjunct.Operands.SelectMany(Disjuncts)
            : [conjunct];

    private static IEnumerable<ScalarOp> Conjuncts(ScalarOp op) =>
        op is ScaLogical { Operator: LogicalBoolOp.And } conjunction ? conjunction.Children.SelectMany(Conjuncts) : [op];

    private static ScalarOp Source(IndexStrategyConjunct conjunct) =>
        conjunct.Source
        ?? throw new NotSupportedException("A conjunct of the index union has no scalar expression.");

    private static IndexStrategyUnionArm? Arm(
        IndexStrategyDriverInput input,
        IndexStrategyUnionSearch search,
        IReadOnlyList<ScalarOp> predicates,
        EquatableList<ColRefId> locator)
    {
        var strategy = search.ArmStrategy(predicates, locator)
            ?? throw new NotSupportedException("The index strategy of a union arm is not available.");
        var state = IndexStrategyConstructor.Construct(strategy);
        if (state.State == IndexStrategyDriver.DoneState || state.AccessPaths is not { Completed: true } paths)
        {
            return null;
        }

        if (state.FilteredStrategy is not null || paths.Forced)
        {
            throw new NotSupportedException("A union arm with a filtered or forced index is not available.");
        }

        var planInput = IndexStrategyDriver.PlanInput(input with { Strategy = strategy }, state, paths);
        var selectionInput = IndexStrategyDriver.SelectionInput(strategy, state, paths, planInput.Estimates);
        if (IndexStrategyPlanSelection.SingleIndex(
                state.State,
                false,
                selectionInput,
                IndexStrategyDriver.OptimalInput(strategy, state, selectionInput),
                out var selection) is not { } single
            || selection is null)
        {
            return null;
        }

        var position = selection.OffersBase ? selection.BasePosition : selection.Chosen[0];
        var assembler = new IndexStrategyPlanAssembler(planInput);
        if (assembler.Assemble([position]).Plan is not { } node)
        {
            return null;
        }

        var order = assembler.OrderedByLocator(position)
            ? EquatableList.From(locator.Select(static column => new ColRefSortKey(column)).ToList())
            : EquatableList<ColRefSortKey>.Empty;
        return new IndexStrategyUnionArm(
            new DeliveredPlan(node, order, ColRefSet.Empty, node.IsParallel, IsBatchMode: false),
            single.Rows);
    }
}
