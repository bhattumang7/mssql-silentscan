using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class IndexStrategySelectivityMap
{
    public IndexStrategySelectivityMap(double selectivity, int conjunctCount)
    {
        Selectivity = selectivity;
        PendingConjuncts = new SortedSet<int>(Enumerable.Range(0, conjunctCount));
    }

    public double Selectivity { get; }

    public SortedSet<int> PendingConjuncts { get; }
}

public sealed record IndexStrategyCardinalityCache(object? FilterKey, object TableKey, IndexStrategySelectivityMap Map)
{
    public bool IsValid { get; init; } = true;
}

public sealed record IndexStrategyRuleContext(IndexStrategyCardinalityCache? Cache);

public sealed record IndexStrategyConstructorInput(
    IndexStrategyContext Context,
    IndexStrategyGetExpression Get,
    IndexStrategyTableFacts Table,
    IndexStrategyRequirements Requirements,
    Func<IndexStrategyIndexBuildRequest, IndexStrategyIndexBuildResult>? BuildIndex = null)
{
    public IndexStrategyIndexBuildCallees? Callees { get; init; }

    public IndexStrategyCalleeSources? Sources { get; init; }

    public Func<IndexStrategyConjunct, IndexStrategyColumnRef, IndexStrategyPredicateInfo, IndexStrategyPredicateInfo>? IntervalPredicate
    {
        get;
        init;
    }

    public Func<IndexStrategyRewriteRequest, IReadOnlyList<IndexStrategyRewrite>> ImplicationRules { get; init; } =
        static _ => [];

    public Func<IndexStrategyConjunct, IndexStrategyConjunct, bool> ConjunctsMatch { get; init; } =
        static (left, right) => ReferenceEquals(left, right);

    public IndexStrategyExpression? Parent { get; init; }

    public IndexStrategyRuleContext? RuleContext { get; init; }

    public IReadOnlyList<IndexStrategyConjunct>? PredicateConjuncts { get; init; }

    public bool PredicateOperatorVirtual1E0 { get; init; }

    public IReadOnlyList<IndexStrategyConjunct>? ExplicitConjuncts { get; init; }

    public IReadOnlySet<int>? ResidualConjuncts { get; init; }

    public ColRefSet? SeekSpecificationColumns { get; init; }

    public int Argument14 { get; init; }

    public double Selectivity { get; init; }

    public bool SuppressesFlag253 { get; init; }

    public Func<IReadOnlyList<IndexStrategyConjunct>, int, IReadOnlyList<IndexStrategyConjunct>> ImpliedInequalities { get; init; } =
        static (_, _) => [];

    public Func<IReadOnlyList<IndexStrategyConjunct>, IReadOnlyList<IndexStrategyConjunct>> OrderPreservingImplied { get; init; } =
        static _ => [];

    public IndexStrategyMissingIndexInput? MissingIndex { get; init; }
}

public sealed class IndexStrategyState
{
    public int State { get; internal set; }

    public double Selectivity { get; internal set; }

    public int Argument14 { get; internal set; }

    public bool AnalyzesMultipleIntervals { get; internal set; } = true;

    public bool ReferencesBookmark { get; internal set; }

    public bool HasExpressionColumn { get; internal set; }

    public ColRefSet ReferencedColumns { get; internal set; }

    public ColRefSet OutputColumns { get; internal set; }

    public int ClusteredBaseIndexPosition { get; internal set; } = -1;

    public int Field88 { get; internal set; } = -1;

    public bool SamplesTable { get; internal set; }

    public bool CoveringAlignedOnly { get; internal set; }

    public bool Flag253 { get; internal set; }

    public bool Flag254 { get; internal set; }

    public bool Flag255 { get; internal set; }

    public IReadOnlyList<IndexStrategyConjunct> Conjuncts { get; internal set; } = [];

    public IReadOnlyList<int> ConjunctSources { get; internal set; } = [];

    public IReadOnlyList<IReadOnlyList<IReadOnlySet<int>?>?> RewriteGroups { get; internal set; } = [];

    public IReadOnlySet<int> ImpliedFromOrder { get; internal set; } = new SortedSet<int>();

    public IReadOnlySet<int>? ResidualConjuncts { get; internal set; }

    public IReadOnlyList<IndexStrategyPredicateInfo> Predicates { get; internal set; } = [];

    public IndexStrategyConjunctSets Sets { get; internal set; } = new();

    public IndexStrategySelectivityMap? SelectivityMap { get; internal set; }

    public IndexStrategyCardinalityCache? PublishedCache { get; internal set; }

    public IReadOnlyList<int>? SelectivityOrder { get; internal set; }

    public IReadOnlySet<int> ComputedColumns { get; internal set; } = new SortedSet<int>();

    public IndexStrategyAccessPathResult? AccessPaths { get; internal set; }

    public IndexStrategyFilteredStrategy? FilteredStrategy { get; internal set; }

    public IndexStrategyMissingIndexSuggestion? MissingIndex { get; internal set; }
}

public static class IndexStrategyConstructor
{
    private const int DoneState = 4;
    private const int ApplyParentOperator = 0xe;
    private const int SelectParentOperator = 0x20;
    private const int GetOperator = 0xb;
    private const ulong SampleHintBits = (1UL << 14) | (1UL << 17) | (1UL << 19);

    public static IndexStrategyState Construct(IndexStrategyConstructorInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var state = Initialize(input);
        if (!PassesEntryGates(input, out var onlineBuildInProgress))
        {
            state.State = DoneState;
            return state;
        }

        var planHint = MatchPlanHint(input);
        var referenced = IndexStrategyColumnAnalysis.CollectReferencedColumns(input.Requirements.RequiredColumns);
        state.ReferencedColumns = referenced.Columns;
        state.OutputColumns = referenced.Columns;
        state.HasExpressionColumn = referenced.HasExpressionColumn;
        state.AnalyzesMultipleIntervals = !(input.Context.ConfigurationBit443
            || input.Context.TraceFlag(8729)
            || input.SeekSpecificationColumns is not null);

        AnalyzeConjuncts(input, state);
        AttachSelectivityMap(input, state);
        CollectSelectivityData(input, state);
        FindBaseIndexPositions(input.Table, state);
        state.ComputedColumns = input.Table.CachedComputedColumns
            ?? IndexStrategyColumnAnalysis.CollectNonWideningComputedColumns(input.Table, input.Context.Flags63);
        BuildAccessPaths(input, state, planHint, onlineBuildInProgress);
        return state;
    }

    public static bool SamplesTable(IndexStrategyTableHints? hints) =>
        hints is not null && hints.SampleValue != 100f && (hints.Flags & SampleHintBits) != 0;

    public static bool ConsidersOnlyCoveringAlignedScans(IndexStrategyContext context, IndexStrategyTableFacts table)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);

        return context.OptionBit(93)
            && (context.Flags6A & 0x10) != 0
            && context.InsertTargets.Entries.Any(target =>
                target is { Columnstore: true, ColocatedInsertPlanFound: true }
                && target.DatabaseId == table.DatabaseId
                && target.ObjectId == table.ObjectId);
    }

    public static (object? FilterKey, object? TableKey) CacheKeys(IndexStrategyExpression parent)
    {
        ArgumentNullException.ThrowIfNull(parent);

        object? filterKey = null;
        IndexStrategyExpression candidate;
        switch (parent.OperatorId)
        {
            case ApplyParentOperator:
                candidate = parent.Arguments[1];
                if (candidate.OperatorId == SelectParentOperator)
                {
                    filterKey = candidate.Value70;
                    candidate = candidate.Arguments[0];
                }

                break;
            case SelectParentOperator:
                candidate = parent.Arguments[0];
                break;
            default:
                return (null, null);
        }

        return (filterKey, candidate.OperatorId == GetOperator ? candidate.Value70 : null);
    }

    private static IndexStrategyState Initialize(IndexStrategyConstructorInput input) =>
        new()
        {
            Selectivity = input.Selectivity,
            Argument14 = input.Argument14,
            Flag253 = !input.SuppressesFlag253 && input.Context.OptionBit(33),
            Flag254 = input.PredicateOperatorVirtual1E0,
            Flag255 = input.Get.OperatorVirtual1E0,
            CoveringAlignedOnly = ConsidersOnlyCoveringAlignedScans(input.Context, input.Table),
            SamplesTable = SamplesTable(input.Get.Hints),
        };

    private static bool PassesEntryGates(IndexStrategyConstructorInput input, out bool onlineBuildInProgress)
    {
        var context = input.Context;
        var table = input.Table;
        onlineBuildInProgress = false;
        if (input.Get.NeedsRemap && !input.Get.RemapSucceeded)
        {
            return false;
        }

        var baseStorageFails = table.BaseIndex is { IsClustered: true, StorageAnswersVirtual30: false };
        var reportsOnlineProperty = false;
        if ((context.Flags5C & 0x1000) != 0 && table.BaseIndex is { HasOnlineBuildState: true })
        {
            var targets = context.InsertTargets;
            onlineBuildInProgress = targets.Value30 == 1 && (context.Flags6A & 0x10) != 0;
            if ((targets.Flags18 & 4) != 0 && !onlineBuildInProgress)
            {
                reportsOnlineProperty = targets.Entries.Any(static target => target is { ReportsOnlineProperty: true });
            }
        }

        if (!baseStorageFails && !reportsOnlineProperty && context.ForceSortAndRecompute)
        {
            return false;
        }

        if ((table.FlagsD9 & 0x10) != 0
            || !IndexStrategyColumnAnalysis.HasEveryMandatoryColumn(table.MandatoryColumns, input.Get.OutputColumns))
        {
            return false;
        }

        var forcedIds = input.Get.ForcedIndexIds;
        if (IndexStrategyAccessPaths.IsZeroIndexHint(forcedIds)
            && (context.Flags48 & 2) == 0
            && !onlineBuildInProgress
            && (context.FlagsB3 & 8) == 0)
        {
            return false;
        }

        if ((input.Get.Flags48 & 1) != 0 || IndexStrategyAccessPaths.ForcesJsonIndex(forcedIds))
        {
            return false;
        }

        return !input.Requirements.HasDistributionRequirement || input.Requirements.DistributionSatisfied;
    }

    private static IndexStrategyPlanHintMatch? MatchPlanHint(IndexStrategyConstructorInput input)
    {
        var requirements = input.Requirements;
        var forcedIds = input.Get.ForcedIndexIds;
        if (!requirements.HasPlanHint
            || forcedIds is not null && !IndexStrategyAccessPaths.IsZeroIndexHint(forcedIds)
            || requirements.PlanHintMatchesIndexUnion)
        {
            return null;
        }

        return requirements.IndexIntersectionMatch;
    }

    private static void AnalyzeConjuncts(IndexStrategyConstructorInput input, IndexStrategyState state)
    {
        var conjuncts = new List<IndexStrategyConjunct>(input.ExplicitConjuncts ?? input.PredicateConjuncts ?? []);
        var originalCount = conjuncts.Count;
        var sources = Enumerable.Repeat(-1, originalCount).ToList();
        var residual = input.ExplicitConjuncts is { Count: > 0 } ? input.ResidualConjuncts : null;
        var hasSeekSpecification = input.SeekSpecificationColumns is not null;
        if (!hasSeekSpecification)
        {
            conjuncts.AddRange(input.ImpliedInequalities(conjuncts, originalCount));
        }

        var impliedFromOrder = new SortedSet<int>();
        var orderPreserving = input.OrderPreservingImplied(conjuncts);
        foreach (var implied in orderPreserving)
        {
            var position = conjuncts.Count;
            conjuncts.Add(implied);
            while (sources.Count < position)
            {
                sources.Add(0);
            }

            sources.Add(position);
            impliedFromOrder.Add(position);
        }

        var intervalPredicate = input.IntervalPredicate
            ?? ((conjunct, column, info) => IndexStrategyIntervalAnalysis.IntervalPredicate(input.Context, input.Table, conjunct, column, info));
        var rewrites = new IndexStrategyRewriteSink(conjuncts, sources);
        var predicates = new List<IndexStrategyPredicateInfo>(conjuncts.Count);
        for (var i = 0; i < conjuncts.Count; i++)
        {
            conjuncts[i] = IndexStrategyConjunctAnalysis.RewriteNotEqual(conjuncts[i], hasSeekSpecification);
            if (i < originalCount)
            {
                IndexStrategyRewritePredicates.Generate(input, rewrites, i);
            }

            predicates.Add(IndexStrategyConjunctAnalysis.Analyze(
                conjuncts[i],
                i,
                originalCount,
                input.SeekSpecificationColumns ?? ColRefSet.Empty,
                state.AnalyzesMultipleIntervals,
                intervalPredicate));
        }

        var baseIndex = input.Table.BaseIndex;
        var sets = IndexStrategyConjunctAnalysis.BuildColumnSets(new IndexStrategyConjunctSetInput(
            conjuncts,
            predicates,
            state.ReferencedColumns,
            residual,
            baseIndex is null || baseIndex.IndexId == 0 ? input.Table.BookmarkColumn : null,
            input.Context.CompatibilityLevel >= 170 && input.Context.OptionBit(271)));

        state.Conjuncts = conjuncts;
        state.ConjunctSources = sources;
        state.RewriteGroups = rewrites.Groups;
        state.ImpliedFromOrder = impliedFromOrder;
        state.ResidualConjuncts = residual;
        state.Predicates = predicates;
        state.Sets = sets;
        state.ReferencedColumns = sets.ReferencedColumns;
        state.ReferencesBookmark = sets.ReferencesBookmark;
    }

    private static void AttachSelectivityMap(IndexStrategyConstructorInput input, IndexStrategyState state)
    {
        if (input.RuleContext is { } rule && input.Parent is { } parent)
        {
            var (filterKey, tableKey) = CacheKeys(parent);
            if (tableKey is not null)
            {
                if (rule.Cache is not { } cache)
                {
                    state.SelectivityMap = new IndexStrategySelectivityMap(state.Selectivity, state.Conjuncts.Count);
                    state.PublishedCache = new IndexStrategyCardinalityCache(filterKey, tableKey, state.SelectivityMap);
                }
                else if (cache.IsValid
                    && ReferenceEquals(cache.FilterKey, filterKey)
                    && ReferenceEquals(cache.TableKey, tableKey))
                {
                    state.SelectivityMap = cache.Map;
                }
            }
        }

        state.SelectivityMap ??= new IndexStrategySelectivityMap(state.Selectivity, state.Conjuncts.Count);
    }

    private static void CollectSelectivityData(IndexStrategyConstructorInput input, IndexStrategyState state)
    {
        var context = input.Context;
        if (context.OptionBit(170) && context.SeekWarnings is { } warnings)
        {
            IndexStrategyConjunctAnalysis.CollectSeekWarnings(state.Conjuncts, input.Table.Rows, warnings);
        }

        state.SelectivityMap?.PendingConjuncts.ExceptWith(state.ImpliedFromOrder);
        if (state.Conjuncts.Count > 0 && (context.ConfigurationByte202High || context.TraceFlag(4119)))
        {
            state.SelectivityOrder = IndexStrategyConjunctAnalysis.SortBySelectivity(state.Conjuncts);
        }
    }

    private static void FindBaseIndexPositions(IndexStrategyTableFacts table, IndexStrategyState state)
    {
        var clusteredBase = table.BaseIndex is { IsClustered: true } baseIndex ? baseIndex : null;
        for (var i = 0; i < table.Indexes.Count; i++)
        {
            if (clusteredBase is not null && ReferenceEquals(table.Indexes[i], clusteredBase))
            {
                state.ClusteredBaseIndexPosition = i;
            }
            else if (!table.StorageVirtual70 && i == 0 && (table.StorageByte2D & 0x20) == 0)
            {
                state.Field88 = 0;
            }
        }
    }

    private static void BuildAccessPaths(
        IndexStrategyConstructorInput input,
        IndexStrategyState state,
        IndexStrategyPlanHintMatch? planHint,
        bool onlineBuildInProgress)
    {
        var context = input.Context;
        var table = input.Table;
        var result = IndexStrategyAccessPaths.Build(new IndexStrategyAccessPathInput(
            context,
            table,
            input.Get,
            input.Requirements,
            input.BuildIndex ?? new IndexStrategyIndexBuilder(input, state).Build)
        {
            ReferencedColumns = state.ReferencedColumns,
            HasExpressionColumn = state.HasExpressionColumn,
            SamplesTable = state.SamplesTable,
            HasSeekSpecification = input.SeekSpecificationColumns is not null,
            OnlineBuildInProgress = onlineBuildInProgress,
            CoveringAlignedOnly = state.CoveringAlignedOnly,
            ColumnstoreBaseRule = (table.FlagsD0 & 4) != 0
                && table.BaseIndex is { IsColumnstore: true }
                && context.OptionBit(115),
            PlanHintIntersection = planHint,
            Flag253 = state.Flag253,
        });

        state.AccessPaths = result;
        state.Flag253 = result.Flag253;
        if (result.Stopped)
        {
            state.State = DoneState;
        }

        if (!result.Completed)
        {
            return;
        }

        state.FilteredStrategy = IndexStrategyAccessPaths.KeepFilteredStrategy(
            result.FilteredStrategy,
            result.Candidates,
            input.Requirements.HasPlanHint);
        if (context.OptionBit(300) && input.RuleContext is not null && input.MissingIndex is { } template)
        {
            state.MissingIndex = IndexStrategyMissingIndex.Suggest(template with
            {
                SargableColumns = state.Sets.SargableColumns,
                EqualityColumns = state.Sets.EqualityColumns,
                ReferencedColumns = state.ReferencedColumns,
                OutputColumns = state.OutputColumns,
                AlwaysCheckCoverage = input.SeekSpecificationColumns is not null,
                Predicates = state.Predicates.Select(static info => info.ToMissingIndexPredicate()).ToList(),
            });
        }
    }
}
