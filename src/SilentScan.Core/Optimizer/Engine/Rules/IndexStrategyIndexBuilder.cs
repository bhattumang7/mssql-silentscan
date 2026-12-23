using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class IndexStrategyIndexBuilder(IndexStrategyConstructorInput input, IndexStrategyState state)
{
    private const int NoSeekKind = 0;
    private const int DefaultSeekKind = 1;
    private const int DisjunctSeekKind = 2;
    private const int LowerBoundKind = 3;
    private const int UpperBoundKind = 4;
    private const int RangeSeekKind = 4;
    private const int MultipleRangeSeekKind = 5;
    private const int DisjunctionKind = 8;
    private const int BothBoundsKind = 9;
    private const int RangeTraceFlag = 4119;
    private const byte HiddenIndexBit = 0x80;
    private const ulong ForceScanFlag = 1UL << 28;
    private const ulong FilteredStrategyHintMask = 0x8000;
    private const double CheapSeeks = 64.0;
    private static readonly double MaximumCardinality = BitConverter.Int64BitsToDouble(0x5FEFFFFFFECD1186);

    private IndexStrategyIndexBuildCallees Callees =>
        input.Callees ?? throw new InvalidOperationException("Building an index path needs the engine facts.");

    public IndexStrategyIndexBuildResult Build(IndexStrategyIndexBuildRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var table = input.Table;
        var callees = Callees;
        var index = table.Indexes[request.Position];
        var columns = request.Forced
            ? index.CoveredColumns.Intersect(state.ReferencedColumns)
            : index.CoveredColumns;
        if (columns.Overlaps(table.UnavailableColumns)
            || index.HasFilter && !(callees.SetOptions
                ?? throw new NotSupportedException("SetOptions: the session options of a filtered index")).AllowsFilteredIndex
            || (index.SecondTypeBits & HiddenIndexBit) != 0 && !request.Forced)
        {
            return new IndexStrategyIndexBuildResult((IndexStrategyCoveringCandidate?)null);
        }

        var partitionColumn = index.HasPartitionScheme ? index.KeyColumns[0] : (ColRefId?)null;
        var unconstrained = partitionColumn is { } leading && !state.Sets.EqualityColumns.Contains(leading);
        var disallowed = IndexStrategySeekPrefix.DisallowsSeek(
            input.Context,
            index,
            input.Get.Hints,
            state.SamplesTable);
        var prefix = IndexStrategySeekPrefix.Find(new IndexStrategySeekPrefixInput(
            input.Context,
            table,
            input.Get.Hints,
            request.Position,
            state.SamplesTable,
            unconstrained ? 1 : 0,
            state.Sets,
            state.Predicates,
            state.SelectivityOrder,
            state.Conjuncts,
            callees));

        var seek = prefix.SeekConjuncts;
        var evaluated = new SortedSet<int>();
        var excluded = new SortedSet<int>();
        var kind = NoSeekKind;
        var seekColumnCount = prefix.SeekColumnCount;
        if (!prefix.UsesMultipleSeek && !disallowed)
        {
            SeekDisjunction(request.Position, prefix.PrefixLength, seek, ref unconstrained, ref kind, ref seekColumnCount);
        }

        var stops = false;
        var filterFacts = index.HasFilter ? callees.FilteredIndex(request.Position) : null;
        if (filterFacts is not null)
        {
            var match = IndexStrategyFilteredIndexMatching.Process(
                filterFacts,
                state.Conjuncts,
                evaluated,
                excluded);
            stops = match.StopsStrategy;
            if (!match.Matched)
            {
                return new IndexStrategyIndexBuildResult((IndexStrategyCoveringCandidate?)null)
                {
                    StopsStrategy = stops,
                    FilteredStrategy = KeepsFilteredStrategy(request, index)
                        ? new IndexStrategyFilteredStrategy(index) { Forced = request.Forced }
                        : null,
                };
            }
        }

        var specification = prefix.ReferencesSeekSpecification;
        if (kind != DisjunctSeekKind
            && prefix.PrefixLength < index.KeyColumns.Count
            && index.IndexId != 0
            && index.StorageAnswersVirtual8
            && (!prefix.UsesMultipleSeek || KeyDescends(index, prefix.PrefixLength) == prefix.Descending)
            && !disallowed)
        {
            SeekRange(
                request,
                prefix,
                excluded,
                ref kind,
                ref specification,
                ref seekColumnCount);
        }

        var rejected = new IndexStrategyIndexBuildResult((IndexStrategyCoveringCandidate?)null) { StopsStrategy = stops };
        if (seekColumnCount < request.HintValue)
        {
            return rejected;
        }

        var other = prefix.SecondEqualityConjuncts;
        var partitionColumnId = unconstrained && partitionColumn is { } column ? column.Value : -1;
        var partitionInput = new IndexStrategyPartitionInput(
            IndexStrategySeekPrefix.ForcesIndexSeek(input.Get.Hints),
            excluded,
            state.Predicates,
            predicate => IndexStrategyDisjointIntervals.OutsidePartitionColumn(
                state.Conjuncts[predicate],
                table.Columns,
                index.PartitionIdColumn),
            callees.ColumnReferenceClass,
            unconstrained,
            () =>
            {
                var found = IndexStrategyInequalitySeekSearch.Find(new IndexStrategyInequalityQuery(
                    input.Context,
                    state.Predicates,
                    state.SelectivityOrder,
                    partitionColumnId,
                    input.Requirements.SeekMarksRequired,
                    state.Sets.OtherColumns,
                    true,
                    excluded,
                    state.Sets.RedundantNotNullConjuncts));
                specification |= found.ReferencesSeekSpecification;
                return found.Seeks;
            });
        if (!IndexStrategyPredicateSets.ProcessPartitionIndices(partitionInput, seek, other, ref kind))
        {
            return rejected;
        }

        var impliedOnly = SeeksOnlyOutsideResidual(seek);
        var provides = ProvidedColumns(index);
        if (filterFacts is not null)
        {
            provides = provides.Union(filterFacts.ConsumedColumns);
        }

        if (RequiresCovering() && !state.ReferencedColumns.IsSubsetOf(provides))
        {
            return rejected;
        }

        CoverConjuncts(seek, provides, evaluated);
        RemoveDerivedConjuncts(seek, evaluated);
        IndexStrategyPredicateSets.ConstructRedundantPredicateSet(evaluated, state.RewriteGroups, seek, excluded);
        if (impliedOnly && state.ResidualConjuncts is { } explicitResidual && !evaluated.Overlaps(explicitResidual))
        {
            kind = NoSeekKind;
            seek.Clear();
            evaluated.Clear();
        }

        var candidate = Describe(request.Position, index, provides, seek, evaluated, excluded, other, prefix, kind, unconstrained, specification);
        return new IndexStrategyIndexBuildResult(candidate) { StopsStrategy = stops };
    }

    private static bool KeyDescends(IndexStrategyIndexFacts index, int position) =>
        position < index.KeyDescending.Count && index.KeyDescending[position];

    private static long EstimateSeekPages(long pages, double cardinality, double divisor)
    {
        var quotient = CorrelatedExecutionModel.Handle(
            CorrelatedExecutionModel.Handle(pages * cardinality) / divisor);
        if (quotient >= 9223372036854775808.0)
        {
            return long.MinValue;
        }

        return quotient <= -9223372036854775808.0 ? long.MinValue + 1 : unchecked((long)quotient + 1);
    }

    private void SeekDisjunction(
        int position,
        int prefixLength,
        SortedSet<int> seek,
        ref bool unconstrained,
        ref int kind,
        ref uint seekColumnCount)
    {
        var order = state.SelectivityOrder;
        for (var i = 0; i < state.Predicates.Count; i++)
        {
            var conjunct = order is null ? i : (i < order.Count ? order[i] : 0);
            if (state.Predicates[conjunct].Kind != DisjunctionKind)
            {
                continue;
            }

            var length = unconstrained && prefixLength == 1 ? 0 : prefixLength;
            var interval = new IndexStrategyIntervalRequest(state.Conjuncts[conjunct], position, length);
            if (IndexStrategyDisjointIntervals.Check(interval, input.Table.Indexes[position], Callees.Intervals) is not { } found)
            {
                continue;
            }

            kind = DisjunctSeekKind;
            seek.Add(conjunct);
            if (found.KeyPosition == 0)
            {
                unconstrained = false;
            }

            seekColumnCount = unchecked(seekColumnCount + found.ColumnsAdded);
            return;
        }
    }

    private bool KeepsFilteredStrategy(IndexStrategyIndexBuildRequest request, IndexStrategyIndexFacts index)
    {
        var hints = input.Get.Hints;
        return request.Flag253
            && index.IsColumnstore
            && !request.HasFilteredStrategy
            && (hints is null || (hints.Flags & ~FilteredStrategyHintMask) == 0 && !hints.HasValue20)
            && input.Requirements.RequiredOrderCount == 0
            && input.SeekSpecificationColumns is null
            && state.Argument14 == 0
            && input.Get.Arity <= 0
            && (request.Forced
                || state.ReferencedColumns.IsSubsetOf(index.CoveredColumns) && !(CheapSeeks >= state.Selectivity));
    }

    private void SeekRange(
        IndexStrategyIndexBuildRequest request,
        IndexStrategySeekPrefixResult prefix,
        SortedSet<int> excluded,
        ref int kind,
        ref bool specification,
        ref uint seekColumnCount)
    {
        var index = input.Table.Indexes[request.Position];
        var filtering = request.UnmatchedByPlanHint || prefix.UsesMultipleSeek;
        var order = state.SelectivityOrder;
        var lower = false;
        var upper = false;
        for (var i = 0; i < state.Predicates.Count; i++)
        {
            var conjunct = order is null ? i : (i < order.Count ? order[i] : 0);
            if (excluded.Contains(conjunct))
            {
                continue;
            }

            var info = state.Predicates[conjunct];
            if (info.Kind is not (LowerBoundKind or UpperBoundKind or BothBoundsKind)
                || filtering && (info.Marks & IndexStrategyPredicateInfo.SkipsOtherColumnSet) != 0
                || info.Column != prefix.NextColumn
                || state.Sets.RedundantNotNullConjuncts.Contains(conjunct)
                || SkipsOtherColumn(input.Context, state.Sets.OtherColumns, info)
                || SkipsBound(input.Requirements.SeekMarksRequired, info, lower, upper))
            {
                continue;
            }

            prefix.SeekConjuncts.Add(conjunct);
            specification |= (info.Marks & IndexStrategyPredicateInfo.ReferencesSeekSpecification) != 0;
            kind = NextRangeKind(kind, info.Marks, lower || upper);
            lower |= info.Kind is LowerBoundKind or BothBoundsKind;
            upper |= info.Kind is UpperBoundKind or BothBoundsKind;
        }

        if ((lower || upper) && index.PartitionIdColumn?.Value != prefix.NextColumn)
        {
            seekColumnCount++;
        }
    }

    internal static bool SkipsOtherColumn(
        IndexStrategyContext context,
        ColRefSet otherColumns,
        IndexStrategyPredicateInfo info)
    {
        if (!otherColumns.Contains(new ColRefId(info.Column)))
        {
            return false;
        }

        return (info.Marks & IndexStrategyPredicateInfo.MultipleKindMark) != 0
            || !context.ConfigurationByte202High
                && !context.TraceFlag(RangeTraceFlag)
                && (info.Marks & IndexStrategyPredicateInfo.RangeKindMark) != 0;
    }

    internal static bool SkipsBound(
        bool seekMarksRequired,
        IndexStrategyPredicateInfo info,
        bool lower,
        bool upper)
    {
        if (seekMarksRequired
            && ((info.Marks & IndexStrategyPredicateInfo.MultipleKindMark) != 0
                || (lower || upper) && (info.Marks & IndexStrategyPredicateInfo.RangeKindMark) != 0))
        {
            return true;
        }

        return lower && info.Kind is LowerBoundKind or BothBoundsKind
            || upper && info.Kind is UpperBoundKind or BothBoundsKind;
    }

    internal static int NextRangeKind(int current, byte marks, bool bounded)
    {
        if (current == MultipleRangeSeekKind)
        {
            return current;
        }

        if (current == RangeSeekKind || (marks & IndexStrategyPredicateInfo.MultipleKindMark) != 0)
        {
            return MultipleRangeSeekKind;
        }

        if ((marks & IndexStrategyPredicateInfo.RangeKindMark) != 0)
        {
            return bounded ? MultipleRangeSeekKind : RangeSeekKind;
        }

        return (marks & IndexStrategyPredicateInfo.DefaultKindMark) != 0 ? DefaultSeekKind : current;
    }

    private int SourceOf(int conjunct) =>
        conjunct < state.ConjunctSources.Count ? state.ConjunctSources[conjunct] : 0;

    private bool SeeksOnlyOutsideResidual(SortedSet<int> seek)
    {
        if (state.ResidualConjuncts is not { } explicitResidual || seek.Overlaps(explicitResidual))
        {
            return false;
        }

        return !seek
            .Where(conjunct => !state.Sets.OriginalConjuncts.Contains(conjunct))
            .Select(SourceOf)
            .Any(source => source >= 0 && explicitResidual.Contains(source));
    }

    private ColRefSet ProvidedColumns(IndexStrategyIndexFacts index)
    {
        var provides = index.CoveredColumns;
        var baseIndex = input.Table.BaseIndex;
        var appliesBaseRule = (input.Context.Flags5C & 0x1000) != 0 && index.IndexId != 0 && !index.IsClustered;
        foreach (var computed in input.Table.ComputedInputs)
        {
            if (appliesBaseRule
                && baseIndex is not null
                && baseIndex.CoveredColumns.Contains(computed.Column)
                && !index.CoveredColumns.Contains(computed.Column))
            {
                continue;
            }

            if (computed.UsedColumns is not { } used || used.IsSubsetOf(index.CoveredColumns))
            {
                provides = provides.Add(computed.Column);
            }
        }

        return provides;
    }

    private bool RequiresCovering()
    {
        var context = input.Context;
        return input.Get.Hints is { } hints && (hints.Flags & ForceScanFlag) != 0
            || (context.Flags68 & 0x20) != 0 && context.OptionBit(180)
            || (context.Flags69 & 8) != 0;
    }

    private void CoverConjuncts(SortedSet<int> seek, ColRefSet provides, SortedSet<int> evaluated)
    {
        for (var i = 0; i < state.Predicates.Count; i++)
        {
            var info = state.Predicates[i];
            if (seek.Contains(i))
            {
                if (info.HasIndexResidual)
                {
                    evaluated.Add(i);
                }
            }
            else if (info.Columns.IsSubsetOf(provides))
            {
                evaluated.Add(i);
            }
        }
    }

    private void RemoveDerivedConjuncts(SortedSet<int> seek, SortedSet<int> evaluated)
    {
        foreach (var conjunct in evaluated.ToList())
        {
            var source = SourceOf(conjunct);
            if (source >= 0 && (evaluated.Contains(source) || seek.Contains(source)))
            {
                evaluated.Remove(conjunct);
            }
        }
    }

    private IndexStrategyCoveringCandidate Describe(
        int position,
        IndexStrategyIndexFacts index,
        ColRefSet provides,
        SortedSet<int> seek,
        SortedSet<int> evaluated,
        SortedSet<int> excluded,
        SortedSet<int> other,
        IndexStrategySeekPrefixResult prefix,
        int kind,
        bool unconstrained,
        bool specification)
    {
        var table = input.Table;
        var callees = Callees;
        var pages = IndexStrategyAccessPaths.StrategyPages(index);
        double tableRows;
        double seekCardinality;
        var fraction = 1.0;
        if (seek.Count == 0 && !index.HasFilter)
        {
            seekCardinality = table.CardinalityObjectRows ?? 0.0;
            tableRows = table.StatisticsRows;
        }
        else
        {
            var estimate = Estimate(position, seek, index.HasFilter);
            seekCardinality = estimate.Cardinality;
            tableRows = estimate.TableRows;
            var divisor = index.HasFilter ? index.FilteredRows : table.CardinalityObjectRows ?? 0.0;
            var seekPages = 1L;
            if (divisor > 0.0)
            {
                fraction = CorrelatedExecutionModel.Handle(seekCardinality / divisor);
                seekPages = EstimateSeekPages(pages, seekCardinality, divisor);
            }

            pages = Math.Min(pages, seekPages);
        }

        var sorted = IndexStrategySortProvided.Provided(
            new IndexStrategySortQuery(
                input.Context,
                index,
                position,
                input.Requirements.RequiredOrderCount,
                tableRows,
                unconstrained,
                kind,
                state.Sets.EqualityColumns),
            callees.Sort);
        var specificationFlag = input.SeekSpecificationColumns is null || specification;
        var multipleCardinality = MaximumCardinality;
        var ratio = 1.0;
        if (!input.Context.ConfigurationByte12BHigh && !input.Context.TraceFlag(2399))
        {
            if (other.Count > 0)
            {
                multipleCardinality = Estimate(position, other, index.HasFilter).Cardinality;
            }

            if (input.SeekSpecificationColumns is not null
                && prefix.FirstColumn is not null
                && prefix.CompareOperand is { } operand)
            {
                ratio = callees.PagesTouchedRatio(new IndexStrategyRatioRequest(position, prefix.FirstColumn, operand))
                    ?? 1.0;
            }
        }

        var partitions = index.HasPartitionScheme && seek.Count > 0
            ? IndexStrategyPartitionCosting.Compute(
                new IndexStrategyPartitionQuery(
                    table,
                    state.Conjuncts,
                    state.Predicates,
                    callees.ConvertedColumns,
                    index.KeyColumns[0],
                    index.PartitionSchemeArgument,
                    seek),
                callees.Partitions)
            : new IndexStrategyPartitionsUsed(-1, 0, 0.0);
        var flags = (byte)((sorted ? 1 : 0) | (unconstrained ? 2 : 0) | (specificationFlag ? 4 : 0));
        return new IndexStrategyCoveringCandidate(flags, Math.Max(pages, 1), provides)
        {
            Kind = kind,
            TableRows = tableRows,
            PrefixLength = prefix.PrefixLength,
            SeekConjuncts = seek.Count > 0 ? seek : null,
            ResidualConjuncts = evaluated.Count > 0 ? evaluated : null,
            CoveredConjuncts = excluded.Count > 0 ? excluded : null,
            SeekCardinality = seekCardinality,
            HasFilter = index.HasFilter,
            MultipleSeekCardinality = multipleCardinality,
            PagesTouchedRatio = ratio,
            FirstPartitionValue = partitions.First,
            SecondPartitionValue = partitions.Second,
            PartitionFraction = partitions.Fraction,
            SelectivityFraction = fraction,
        };
    }

    private IndexStrategyCardinalityEstimate Estimate(int position, SortedSet<int> conjuncts, bool hasFilter) =>
        IndexStrategyCardinality.Estimate(
            new IndexStrategyCardinalityQuery(
                input.Table,
                state,
                state.RewriteGroups,
                new IndexStrategyDerivationRequest(conjuncts, position, hasFilter)),
            Callees.Cardinality);
}
