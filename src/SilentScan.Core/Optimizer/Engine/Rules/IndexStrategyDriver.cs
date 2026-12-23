using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyDriverInput(
    IndexStrategyConstructorInput Strategy,
    CostModelContext CostContext,
    int AverageRowBytes)
{
    public bool Parallel { get; init; }

    public Func<IndexStrategyJoinIdx, PhysicalPlanNode?>? ImplementJoin { get; init; }

    public ColRefSet? OutputColumns { get; init; }

    public IndexStrategyUnionSearch? Union { get; init; }
}

public sealed record IndexStrategyDriverResult(
    IndexStrategyState? State,
    IReadOnlyList<IndexStrategySolution<PhysicalPlanNode>> Solutions,
    string? Unsupported);

public static class IndexStrategyDriver
{
    internal const int DoneState = 4;
    private const int LogicalOperator = 0x59;
    private const int OrKind = 2;
    private const int MultipleSeekPredicateKind = 5;
    private const int BothBoundsPredicateKind = 9;
    private const int NoUnionTraceFlag = 8727;
    private const int DominatedIndexTraceFlag = 10217;
    private const int FixesCompatibilityLevel = 160;
    internal const ulong UnionHintBit = 1UL << 26;
    private const byte MemoryOptimizedFlag = 2;
    private const uint DisjunctRowWeight = 10;
    private const uint ModernDisjunctLimit = 100;
    private const uint LegacyDisjunctLimit = 64;

    public static IndexStrategyDriverResult Run(IndexStrategyDriverInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        IndexStrategyState? state = null;
        var solutions = new List<IndexStrategySolution<PhysicalPlanNode>>();
        string? unsupported = null;
        try
        {
            state = IndexStrategyConstructor.Construct(input.Strategy);
            unsupported = GenerateAndCollect(input, state, solutions);
        }
        catch (NotSupportedException exception)
        {
            unsupported = exception.Message;
        }
        catch (UnmodeledEstimateException exception)
        {
            unsupported = exception.Message;
        }

        return new IndexStrategyDriverResult(state, solutions, unsupported);
    }

    public static IReadOnlyList<int> UnionConjuncts(
        IndexStrategyContext context,
        IndexStrategyTableFacts table,
        IndexStrategyTableHints? hints,
        IndexStrategyState state,
        bool requiresOrder)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(state);

        if (context.TraceFlag(NoUnionTraceFlag) || requiresOrder || state.CoveringAlignedOnly)
        {
            return [];
        }

        var hinted = hints is not null && (hints.Flags & UnionHintBit) != 0;
        var limit = context.CompatibilityLevel >= FixesCompatibilityLevel || (context.Flags6C & 8) != 0
            ? ModernDisjunctLimit
            : LegacyDisjunctLimit;
        var rows = table.CardinalityObjectRows ?? 0.0;
        var found = new List<int>();
        for (var i = 0; i < state.Conjuncts.Count; i++)
        {
            var conjunct = state.Conjuncts[i];
            var predicate = state.Predicates[i];
            if (IsImplied(predicate)
                || !IsDisjunction(conjunct)
                || predicate.Kind == MultipleSeekPredicateKind
                || predicate.Kind == BothBoundsPredicateKind
                    && (predicate.SecondMarks & IndexStrategyPredicateInfo.EqualitySecondMark) == 0)
            {
                continue;
            }

            var count = conjunct.Arity;
            var smallTable = unchecked(DisjunctRowWeight * count) > rows
                || (table.FlagsD2 & MemoryOptimizedFlag) == 0 && count > 2.0 * table.Pages;
            if (!hinted && (smallTable || count > limit))
            {
                continue;
            }

            found.Add(i);
        }

        return found;
    }

    private static string? GenerateAndCollect(
        IndexStrategyDriverInput input,
        IndexStrategyState state,
        List<IndexStrategySolution<PhysicalPlanNode>> solutions)
    {
        if (state.State == DoneState)
        {
            return null;
        }

        if (state.FilteredStrategy is not null)
        {
            throw new NotSupportedException("The filtered index concatenation strategy is not available.");
        }

        var strategy = input.Strategy;
        var paths = state.AccessPaths;
        if (paths is not { Completed: true })
        {
            return null;
        }

        if ((strategy.Table.FlagsD2 & MemoryOptimizedFlag) != 0)
        {
            throw new NotSupportedException("The index type bits of a memory optimized table are not supplied.");
        }

        var planInput = PlanInput(input, state, paths);
        IReadOnlyList<int> unions = [];
        var selection = paths.Forced
            ? new IndexStrategySelection(
                paths.RecordedPositions,
                paths.RecordedPositions.Count,
                0,
                state.ClusteredBaseIndexPosition,
                false)
            : Select(strategy, state, paths, planInput.Estimates, out unions);
        var source = new IndexStrategyPlanSource(
            new IndexStrategyPlanAssembler(planInput),
            selection,
            new IndexStrategyPlanSourceOptions { SortOrder = SortOrder(strategy) });
        var builder = new IndexStrategySolutions<PhysicalPlanNode>(source);
        while (builder.BuildNext(callerHandlesRemap: false, out var plan, out var ordinal))
        {
            solutions.Add(new IndexStrategySolution<PhysicalPlanNode>(plan, ordinal));
        }

        if (unions.Count == 0)
        {
            return null;
        }

        if (input.Union is not { } search)
        {
            return "The index union solution is not available.";
        }

        foreach (var conjunct in unions)
        {
            if (IndexStrategyIndexUnion.Generate(input, search, state, paths, conjunct) is { } union)
            {
                solutions.Add(new IndexStrategySolution<PhysicalPlanNode>(union, solutions.Count));
            }
        }

        return null;
    }

    private static IndexStrategySelection Select(
        IndexStrategyConstructorInput strategy,
        IndexStrategyState state,
        IndexStrategyAccessPathResult paths,
        IndexStrategyPlanEstimates estimates,
        out IReadOnlyList<int> unions)
    {
        unions = [];
        var selectionInput = SelectionInput(strategy, state, paths, estimates);
        var optimal = IndexStrategyPlanOptimal.Find(OptimalInput(strategy, state, selectionInput));
        if (optimal is not null)
        {
            return optimal;
        }

        var chosen = IndexStrategyPlanSelection.Intersection(selectionInput);
        unions = UnionConjuncts(strategy.Context, strategy.Table, strategy.Get.Hints, state, selectionInput.RequiresOrder);
        return chosen;
    }

    internal static IndexStrategySelectionInput SelectionInput(
        IndexStrategyConstructorInput strategy,
        IndexStrategyState state,
        IndexStrategyAccessPathResult paths,
        IndexStrategyPlanEstimates estimates)
    {
        var context = strategy.Context;
        var table = strategy.Table;
        return new IndexStrategySelectionInput(
            table.Indexes,
            paths.Candidates,
            state.ReferencedColumns,
            state.Conjuncts.Count,
            table.CardinalityObjectRows ?? 0.0,
            table.Pages,
            context.CompatibilityLevel,
            table.FlagsD2,
            (conjuncts, _) => estimates.ConjunctRows(conjuncts))
        {
            BaseIndex = table.BaseIndex,
            ListsHeap = state.ReferencesBookmark,
            SizeLimit = paths.IndexSetSizeLimit,
            RequiresOrder = strategy.Requirements.RequiredOrderCount != 0,
            SingleIndexOnly = (context.Flags48 & 1) != 0,
            AlignedCoveringOnly = state.CoveringAlignedOnly,
        };
    }

    internal static IndexStrategyOptimalInput OptimalInput(
        IndexStrategyConstructorInput strategy,
        IndexStrategyState state,
        IndexStrategySelectionInput selectionInput)
    {
        var context = strategy.Context;
        var table = strategy.Table;
        return new IndexStrategyOptimalInput(
            selectionInput,
            state.Conjuncts.Select(IsDisjunction).ToList(),
            table.Indexes.Select(static index => index.IndexId != 0 && index.StorageAnswersVirtual8).ToList(),
            0,
            false,
            false,
            context.TraceFlag(DominatedIndexTraceFlag),
            IndexStrategyAccessPaths.PermitsMemoryOptimizedHeap(context.CompatibilityLevel, table.FlagsD9));
    }

    private static List<SortKey> SortOrder(IndexStrategyConstructorInput strategy) =>
        strategy.Sources is { } sources
            ? sources.RequiredOrder
                .Select(key => new SortKey(
                    sources.ColRefs.Get(key.ColRef).BaseColumnName ?? sources.ColRefs.Get(key.ColRef).DebugName,
                    key.Descending))
                .ToList()
            : [];

    internal static IndexStrategyPlanInput PlanInput(
        IndexStrategyDriverInput input,
        IndexStrategyState state,
        IndexStrategyAccessPathResult paths)
    {
        var strategy = input.Strategy;
        var sources = strategy.Sources
            ?? throw new NotSupportedException("The catalog facts behind the strategy are not available.");
        var table = strategy.Table;
        var get = sources.TableGroup.Expressions.Select(static expression => expression.Op).OfType<RelGet>().First();
        var derived = sources with { Conjuncts = state.Conjuncts };
        var baseRows = sources.TableGroup.BaseRows;
        var indexes = table.Indexes
            .Select((facts, position) => new IndexStrategyPlanIndex(
                sources.IndexesByPosition.GetValueOrDefault(position),
                facts.CoveredColumns)
            {
                FilteredRows = facts.HasFilter ? facts.FilteredRows : null,
            })
            .ToList();
        var bindings = get.ColumnBindings.ToDictionary(
            static binding => binding.ColumnName,
            static binding => binding.ColRef,
            StringComparer.OrdinalIgnoreCase);
        var computed = ColRefSet.From(get.Table.Columns
            .Where(column => column.IsComputed && !column.IsPersisted && bindings.ContainsKey(column.Name))
            .Select(column => bindings[column.Name]));
        var locator = table.BaseIndex is { IsClustered: true } clustered ? clustered.KeyColumns : [];
        return new IndexStrategyPlanInput(
            get.Table,
            indexes,
            paths.Candidates,
            state.Conjuncts
                .Select(static conjunct => new IndexStrategyPlanConjunct(
                    conjunct.Source,
                    ColRefSet.From(conjunct.UsedColumns.Select(static column => column.Column))))
                .ToList(),
            state.ReferencedColumns,
            locator,
            sources.ColRefs,
            new IndexStrategyPlanEstimates(
                baseRows,
                table.Pages,
                input.AverageRowBytes,
                conjuncts => IndexStrategyIndexBuildCallees.DerivedRows(derived, conjuncts)),
            input.CostContext)
        {
            Parallel = input.Parallel,
            ImplementJoin = input.ImplementJoin,
            OutputColumns = input.OutputColumns,
            ComputedColumns = computed,
            NonNullJoinColumns = ColRefSet.From(get.Table.Columns
                .Where(column => !column.IsNullable && bindings.ContainsKey(column.Name))
                .Select(column => bindings[column.Name])),
            ConjunctsToApply = new SortedSet<int>(Enumerable.Range(0, state.Predicates.Count)
                .Where(i => !IsImplied(state.Predicates[i]))),
            ConjunctLimit = state.ResidualConjuncts,
            AppliedConjuncts = state.Sets.RedundantNotNullConjuncts,
        };
    }

    internal static bool IsImplied(IndexStrategyPredicateInfo predicate) =>
        (predicate.Marks & IndexStrategyPredicateInfo.Implied) != 0;

    private static bool IsDisjunction(IndexStrategyConjunct conjunct) =>
        conjunct.OperatorId == LogicalOperator && conjunct.LogicalKind == OrKind;
}
