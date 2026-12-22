using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyIndexBuildRequest(int Position, uint HintValue, bool Forced, bool UnmatchedByPlanHint)
{
    public bool Flag253 { get; init; }

    public bool HasFilteredStrategy { get; init; }
}

public sealed record IndexStrategyFilteredStrategy(IndexStrategyIndexFacts Index)
{
    public bool Forced { get; init; }
}

public sealed record IndexStrategyIndexBuildResult(IndexStrategyCoveringCandidate? Info)
{
    public bool StopsStrategy { get; init; }

    public IndexStrategyFilteredStrategy? FilteredStrategy { get; init; }
}

public sealed record IndexStrategyAccessPathInput(
    IndexStrategyContext Context,
    IndexStrategyTableFacts Table,
    IndexStrategyGetExpression Get,
    IndexStrategyRequirements Requirements,
    Func<IndexStrategyIndexBuildRequest, IndexStrategyIndexBuildResult> BuildIndex)
{
    public ColRefSet ReferencedColumns { get; init; }

    public bool HasExpressionColumn { get; init; }

    public bool SamplesTable { get; init; }

    public bool HasSeekSpecification { get; init; }

    public bool OnlineBuildInProgress { get; init; }

    public bool CoveringAlignedOnly { get; init; }

    public bool ColumnstoreBaseRule { get; init; }

    public IndexStrategyPlanHintMatch? PlanHintIntersection { get; init; }

    public bool Flag253 { get; init; }
}

public sealed class IndexStrategyAccessPathResult(int indexCount)
{
    private readonly List<int> _recorded = [];

    public IndexStrategyCoveringCandidate?[] Candidates { get; } = new IndexStrategyCoveringCandidate?[indexCount];

    public IReadOnlyList<int> RecordedPositions => _recorded;

    public bool Forced { get; internal set; }

    public bool Stopped { get; internal set; }

    public bool Completed { get; internal set; } = true;

    public bool Flag253 { get; internal set; }

    public int IndexSetSizeLimit { get; internal set; } = 0x14;

    public IndexStrategyFilteredStrategy? FilteredStrategy { get; internal set; }

    internal void Record(int position) => _recorded.Add(position);
}

public static class IndexStrategyAccessPaths
{
    private const int NarrowSizeLimit = 1;
    private const int OnlineIndexState = 2;
    private const int JsonIndexFirstId = 1216000;
    private const int JsonIndexIdSpan = 0xf8;

    public static bool IsZeroIndexHint(IReadOnlyList<int>? forcedIds) => forcedIds is [0];

    public static bool ForcesJsonIndex(IReadOnlyList<int>? forcedIds) =>
        forcedIds is not null && forcedIds.Any(static id => (uint)(id - JsonIndexFirstId) <= JsonIndexIdSpan);

    public static bool UsesForcedPath(
        IReadOnlyList<int>? forcedIds,
        byte contextFlagsB3,
        bool planHintIntersection)
    {
        var zeroOnly = IsZeroIndexHint(forcedIds);
        return planHintIntersection
            || forcedIds is not null && !zeroOnly
            || zeroOnly && (contextFlagsB3 & 8) != 0;
    }

    public static bool DisallowsColumnstore(byte contextFlags48, bool samplesTable) =>
        (contextFlags48 & 1) != 0 || samplesTable;

    public static bool PermitsMemoryOptimizedHeap(int compatibilityLevel, byte tableFlagsD9) =>
        compatibilityLevel >= 130 && (tableFlagsD9 & 4) == 0;

    public static bool ConsidersIndexForSampling(IndexStrategyIndexFacts index, ColRefSet excluded)
    {
        ArgumentNullException.ThrowIfNull(index);

        var keys = index.KeyColumns;
        if (keys.Count == 0 || keys.Count == 1 && index.HasPartitionIdColumn)
        {
            return true;
        }

        var position = index.IsPartitioned ? 1 : 0;
        if (position >= keys.Count)
        {
            throw new InvalidOperationException("Index key column position is out of range.");
        }

        return !excluded.Contains(keys[position]);
    }

    public static IndexStrategyAccessPathResult Build(IndexStrategyAccessPathInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var result = new IndexStrategyAccessPathResult(input.Table.Indexes.Count)
        {
            Flag253 = input.Flag253,
            Forced = UsesForcedPath(
                input.Get.ForcedIndexIds,
                input.Context.FlagsB3,
                input.PlanHintIntersection is not null),
        };

        if (result.Forced)
        {
            BuildForced(input, result);
        }
        else
        {
            BuildUnforced(input, result);
        }

        return result;
    }

    public static IndexStrategyFilteredStrategy? KeepFilteredStrategy(
        IndexStrategyFilteredStrategy? strategy,
        IReadOnlyList<IndexStrategyCoveringCandidate?> candidates,
        bool hasPlanHint)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        if (strategy is null)
        {
            return null;
        }

        var minimum = long.MaxValue;
        foreach (var candidate in candidates)
        {
            if (candidate is not null && candidate.Cost < minimum)
            {
                minimum = candidate.Cost;
            }
        }

        if (!strategy.Forced && minimum <= StrategyPages(strategy.Index))
        {
            return null;
        }

        return strategy with { Forced = strategy.Forced || hasPlanHint };
    }

    internal static long StrategyPages(IndexStrategyIndexFacts index)
    {
        if (!index.IsColumnstore)
        {
            return index.Pages;
        }

        return index.HasDeltaStore
            ? unchecked(index.SegmentPages + index.DeltaStorePagesAt48 + index.DeltaStorePagesAt28)
            : 0;
    }

    private static void Stop(IndexStrategyAccessPathResult result)
    {
        result.Stopped = true;
        result.Completed = false;
    }

    private static void BuildForced(IndexStrategyAccessPathInput input, IndexStrategyAccessPathResult result)
    {
        var context = input.Context;
        var match = input.PlanHintIntersection;
        var ids = match is null ? input.Get.ForcedIndexIds : match.IndexIds;
        if (ids is not null)
        {
            var count = ids.Count;
            if (count > 1 || match is not null)
            {
                result.Flag253 = false;
                if (count > 1
                    && ((context.Flags68 & 0x20) != 0 && context.OptionBit(180) || (context.Flags69 & 8) != 0))
                {
                    Stop(result);
                    return;
                }
            }

            for (var i = 0; i < count; i++)
            {
                if (!BuildForcedIndex(input, result, ids, i))
                {
                    Stop(result);
                    return;
                }
            }
        }

        if (result.FilteredStrategy is not null)
        {
            return;
        }

        var recorded = result.RecordedPositions;
        if (recorded.Count == 0 || input.HasSeekSpecification && recorded.Count > 1)
        {
            Stop(result);
            return;
        }

        if ((input.Requirements.RequiredOrderCount != 0 || input.HasSeekSpecification)
            && result.Candidates[recorded[0]] is not { IsUsable: true })
        {
            Stop(result);
        }
    }

    private static bool BuildForcedIndex(
        IndexStrategyAccessPathInput input,
        IndexStrategyAccessPathResult result,
        IReadOnlyList<int> ids,
        int ordinal)
    {
        var context = input.Context;
        var table = input.Table;
        if (ids.Count > 1 && (context.Flags48 & 1) != 0)
        {
            return false;
        }

        var id = ids[ordinal];
        var position = 0;
        while (position < table.Indexes.Count && table.Indexes[position].IndexId != id)
        {
            position++;
        }

        var found = position < table.Indexes.Count;
        var last = table.Indexes.Count > 0 ? table.Indexes[^1] : null;
        var index = found ? table.Indexes[position] : last;
        if (input.ColumnstoreBaseRule
            && index is { IsColumnstore: false }
            && (input.HasExpressionColumn || !input.ReferencedColumns.IsSubsetOf(index.CoveredColumns)))
        {
            return false;
        }

        if (index is { HasPropertyAt370: true } && input.HasExpressionColumn)
        {
            return false;
        }

        if (!found || index is null)
        {
            throw new InvalidOperationException($"Forced index id {id} is not an index of the table.");
        }

        if (!index.StorageAnswersVirtual18 && input.SamplesTable)
        {
            return false;
        }

        var unmatched = context.FeatureSwitch(0x8a)
            && (context.FlagsB6 & 2) != 0
            && input.PlanHintIntersection is { } match
            && !(ordinal < match.Marked.Count && match.Marked[ordinal]);
        var built = input.BuildIndex(new IndexStrategyIndexBuildRequest(
            position,
            input.Get.Hints?.Value30 ?? 0,
            true,
            unmatched)
        {
            Flag253 = result.Flag253,
            HasFilteredStrategy = result.FilteredStrategy is not null,
        });
        result.Candidates[position] = built.Info;
        result.FilteredStrategy = built.FilteredStrategy ?? result.FilteredStrategy;
        if (built.StopsStrategy)
        {
            return false;
        }

        if ((table.FlagsD2 & 2) != 0
            && index.IsColumnstore
            && DisallowsColumnstore(context.Flags48, input.SamplesTable))
        {
            return false;
        }

        if (index.IsNonclusteredColumnstore && context.IgnoreNonclusteredColumnstore(true, index))
        {
            return false;
        }

        if (built.Info is not null)
        {
            result.Record(position);
        }

        return true;
    }

    private static void BuildUnforced(IndexStrategyAccessPathInput input, IndexStrategyAccessPathResult result)
    {
        var anyConsidered = false;
        var coveringConsidered = false;
        var coveringNotConsidered = false;
        for (var i = 0; i < input.Table.Indexes.Count; i++)
        {
            var index = input.Table.Indexes[i];
            if (SkipsIndex(input, index))
            {
                continue;
            }

            var built = input.BuildIndex(new IndexStrategyIndexBuildRequest(i, 0, false, false)
            {
                Flag253 = result.Flag253,
                HasFilteredStrategy = result.FilteredStrategy is not null,
            });
            result.Candidates[i] = built.Info;
            result.FilteredStrategy = built.FilteredStrategy ?? result.FilteredStrategy;
            if (built.StopsStrategy)
            {
                result.Stopped = true;
            }

            if (built.Info is not { } info || !input.SamplesTable)
            {
                continue;
            }

            var considered = ConsidersIndexForSampling(index, input.Context.SamplingExcludedColumns);
            anyConsidered |= considered;
            if (input.ReferencedColumns.IsSubsetOf(info.Provides))
            {
                coveringConsidered |= considered;
                coveringNotConsidered |= !considered;
            }
        }

        if (input.SamplesTable)
        {
            PruneForSampling(input, result, anyConsidered, coveringConsidered, coveringNotConsidered);
        }

        if (input.Requirements.RequiredOrderCount != 0
            || input.HasSeekSpecification
            || input.Context.ConfigurationBit473
            || input.Context.TraceFlag(9115)
            || input.CoveringAlignedOnly)
        {
            result.IndexSetSizeLimit = NarrowSizeLimit;
        }
    }

    private static bool SkipsIndex(IndexStrategyAccessPathInput input, IndexStrategyIndexFacts index)
    {
        var context = input.Context;
        var table = input.Table;
        if (index.State == OnlineIndexState)
        {
            if ((context.Flags6A & 0x10) == 0 && !index.IsColumnstore)
            {
                return true;
            }

            if (index.IndexId != 0 && !index.IsClustered)
            {
                return true;
            }

            if (!index.Stage2OfBuildingOnline)
            {
                return true;
            }
        }

        var memoryOptimized = (table.FlagsD2 & 2) != 0;
        if (memoryOptimized && index.IsColumnstore && DisallowsColumnstore(context.Flags48, input.SamplesTable))
        {
            return true;
        }

        if (index.IndexId == 0 && memoryOptimized && !PermitsMemoryOptimizedHeap(context.CompatibilityLevel, table.FlagsD9))
        {
            return true;
        }

        if (index.HasPropertyAt370 && input.HasExpressionColumn)
        {
            return true;
        }

        if (context.OptionBit(40) && SkipsForHints(input.Get.Hints, index))
        {
            return true;
        }

        if (input.ColumnstoreBaseRule
            && !index.IsColumnstore
            && (input.HasExpressionColumn || !input.ReferencedColumns.IsSubsetOf(index.CoveredColumns)))
        {
            return true;
        }

        if (table.Repartitioning && MismatchesRepartitioning(table, index))
        {
            return true;
        }

        if (index.IsNonclusteredColumnstore && context.IgnoreNonclusteredColumnstore(false, table.BaseIndex))
        {
            return true;
        }

        return input.SamplesTable && context.SamplingRequiresAlignedPartitions && !index.PartitionsAlignedWithBase;
    }

    private static bool SkipsForHints(IndexStrategyTableHints? hints, IndexStrategyIndexFacts index)
    {
        if (hints is not null && ((hints.Flags & (1UL << 26)) != 0 || hints.Value30 != 0))
        {
            return false;
        }

        return (index.SecondTypeBits & 8) != 0;
    }

    private static bool MismatchesRepartitioning(IndexStrategyTableFacts table, IndexStrategyIndexFacts index)
    {
        if (index.IndexId == 0
            || index.IsClustered
            || table.BaseIndex is { } baseIndex && (baseIndex.TypeBits & 8) != 0
            || !index.IsRepartitioningIndex)
        {
            return false;
        }

        if (index.Repartition is not { IndexSchemeColumnOrdinals: { } scheme } repartition
            || repartition.RepartitionColumnOrdinals is not { } columns
            || columns.Count != repartition.FunctionColumnCount)
        {
            return true;
        }

        return !scheme.Take(columns.Count).SequenceEqual(columns);
    }

    private static void PruneForSampling(
        IndexStrategyAccessPathInput input,
        IndexStrategyAccessPathResult result,
        bool anyConsidered,
        bool coveringConsidered,
        bool coveringNotConsidered)
    {
        var modern = input.Context.CompatibilityLevel >= 130 || (input.Context.Flags6C & 8) != 0;
        for (var i = 0; i < result.Candidates.Length; i++)
        {
            if (result.Candidates[i] is not { } info)
            {
                continue;
            }

            var covers = input.ReferencedColumns.IsSubsetOf(info.Provides);
            var considered = ConsidersIndexForSampling(input.Table.Indexes[i], input.Context.SamplingExcludedColumns);
            bool keep;
            if (modern && coveringConsidered)
            {
                keep = covers && considered;
            }
            else if (modern && coveringNotConsidered)
            {
                keep = covers;
            }
            else
            {
                keep = considered || !anyConsidered;
            }

            if (!keep)
            {
                result.Candidates[i] = null;
            }
        }
    }
}
