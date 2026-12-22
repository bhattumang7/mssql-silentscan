using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyOrderMatch(bool Matches, bool RequiresReverseScan);

public sealed record IndexStrategySortFacts
{
    public required IReadOnlyDictionary<int, int> OrderPreservingPremap { get; init; }

    public required Func<int, IReadOnlySet<int>, IndexStrategyOrderMatch> MatchRequiredOrder { get; init; }

    public required Func<int, bool> SupportsReverseScan { get; init; }
}

public sealed record IndexStrategySortQuery(
    IndexStrategyContext Context,
    IndexStrategyIndexFacts Index,
    int Position,
    int RequiredOrderCount,
    double TableRows,
    bool PartitionColumnUnconstrained,
    int Kind,
    ColRefSet EqualityColumns);

public static class IndexStrategySortProvided
{
    private const int PartitionColumnKindFirst = 4;
    private const int PartitionColumnKindLast = 5;
    private const int LevelWithPartitionConstant = 140;
    private const byte PartitionConstantFlag = 8;
    private const double OneRow = 1.0;

    public static bool Provided(IndexStrategySortQuery query, IndexStrategySortFacts facts)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(facts);

        var index = query.Index;
        if (query.RequiredOrderCount == 0 || !(query.TableRows > OneRow))
        {
            return true;
        }

        if (query.PartitionColumnUnconstrained
            && query.Kind is PartitionColumnKindFirst or PartitionColumnKindLast
            || index.HasPartitionScheme && !index.StorageAnswersVirtual8)
        {
            return false;
        }

        var match = facts.MatchRequiredOrder(query.Position, ConstantColumns(query, facts));
        return (!match.RequiresReverseScan || facts.SupportsReverseScan(query.Position)) && match.Matches;
    }

    private static SortedSet<int> ConstantColumns(IndexStrategySortQuery query, IndexStrategySortFacts facts)
    {
        var constants = new SortedSet<int>();
        foreach (var column in query.EqualityColumns.ToList())
        {
            if (facts.OrderPreservingPremap.TryGetValue(column.Value, out var source))
            {
                constants.Add(source);
            }
        }

        var index = query.Index;
        if ((query.Context.CompatibilityLevel >= LevelWithPartitionConstant
                || (query.Context.Flags6C & PartitionConstantFlag) != 0)
            && index.HasPartitionScheme
            && index.PartitionSchemeArgument == 1
            && index.PartitionIdColumn is { } partitionId)
        {
            constants.Add(partitionId.Value);
        }

        return constants;
    }
}
