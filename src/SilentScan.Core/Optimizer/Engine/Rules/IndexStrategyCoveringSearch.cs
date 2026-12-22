using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyCoveringCandidate(byte Flags, long Cost, ColRefSet Provides)
{
    public bool IsUsable => (Flags & 5) == 5;

    public int Kind { get; init; }

    public double TableRows { get; init; }

    public int PrefixLength { get; init; }

    public IReadOnlySet<int>? SeekConjuncts { get; init; }

    public IReadOnlySet<int>? CoveredConjuncts { get; init; }

    public IReadOnlySet<int>? ResidualConjuncts { get; init; }

    public double SeekCardinality { get; init; }

    public bool HasFilter { get; init; }

    public double MultipleSeekCardinality { get; init; }

    public double PagesTouchedRatio { get; init; }

    public int FirstPartitionValue { get; init; }

    public int SecondPartitionValue { get; init; }

    public double PartitionFraction { get; init; }

    public double SelectivityFraction { get; init; }
}

public sealed class IndexStrategyCoveringResult(int[] order)
{
    public long BestCost { get; set; } = long.MaxValue;

    public int Depth { get; set; }

    public IReadOnlyList<int> Order => order;

    internal int[] OrderBuffer => order;
}

public static class IndexStrategyCoveringSearch
{
    public static void Search(
        IReadOnlyList<IndexStrategyCoveringCandidate?> candidates,
        int[] permutation,
        int targetSize,
        ColRefSet remaining,
        int maxDepth,
        IndexStrategyCoveringResult result)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(permutation);
        ArgumentNullException.ThrowIfNull(result);

        Search(candidates, permutation, targetSize, 0, 0, remaining.Count, remaining, permutation.Length, maxDepth, result);
    }

    public static void Search(
        IReadOnlyList<IndexStrategyCoveringCandidate?> candidates,
        int[] permutation,
        int targetSize,
        int position,
        long cost,
        int remainingCount,
        ColRefSet remaining,
        int count,
        int maxDepth,
        IndexStrategyCoveringResult result)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(permutation);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Depth > maxDepth)
        {
            result.Depth = maxDepth;
        }

        if (remainingCount == 0 && position > 0)
        {
            if (cost >= result.BestCost)
            {
                return;
            }

            if ((uint)position > (uint)maxDepth || position > count)
            {
                throw new InvalidOperationException("Index covering search position is out of range.");
            }

            result.Depth = position;
            for (var i = 0; i < position; i++)
            {
                result.OrderBuffer[i] = permutation[i];
            }

            result.BestCost = cost;
            return;
        }

        if (position == count)
        {
            result.BestCost = 0;
            return;
        }

        if (position == targetSize)
        {
            return;
        }

        var span = targetSize - position;
        var minGain = remainingCount / span;
        if (remainingCount % span > 0)
        {
            minGain++;
        }

        for (var i = position; i < count; i++)
        {
            var candidate = candidates[permutation[i]];
            if (candidate is not { IsUsable: true })
            {
                continue;
            }

            var candidateCost = candidate.Cost == 0 ? 1 : candidate.Cost;
            var total = cost + (position > 0 ? candidateCost + 2 : candidateCost);
            if (total > result.BestCost)
            {
                continue;
            }

            var next = remaining.Except(candidate.Provides);
            var nextCount = next.Count;
            if (remainingCount - nextCount < minGain)
            {
                continue;
            }

            (permutation[position], permutation[i]) = (permutation[i], permutation[position]);
            Search(candidates, permutation, targetSize, position + 1, total, nextCount, next, count, maxDepth, result);
            (permutation[position], permutation[i]) = (permutation[i], permutation[position]);

            if (result.BestCost < cost)
            {
                break;
            }
        }

        if (result.Depth > maxDepth)
        {
            result.Depth = maxDepth;
        }
    }
}
