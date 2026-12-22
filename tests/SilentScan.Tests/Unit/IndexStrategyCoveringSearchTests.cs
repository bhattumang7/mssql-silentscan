using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyCoveringSearchTests
{
    private static ColRefSet Columns(params int[] ids) => ColRefSet.From(ids.Select(id => new ColRefId(id)));

    private static IndexStrategyCoveringCandidate Candidate(long cost, params int[] ids) => new(5, cost, Columns(ids));

    private static IndexStrategyCoveringResult Run(
        IReadOnlyList<IndexStrategyCoveringCandidate?> candidates,
        ColRefSet needed,
        int targetSize,
        int maxDepth = 8)
    {
        var permutation = Enumerable.Range(0, candidates.Count).ToArray();
        var result = new IndexStrategyCoveringResult(new int[candidates.Count]);
        IndexStrategyCoveringSearch.Search(candidates, permutation, targetSize, needed, maxDepth, result);
        Assert.Equal(Enumerable.Range(0, candidates.Count), permutation);
        return result;
    }

    [Fact]
    public void PicksTheCheapestCoverAndAddsTwoAfterTheFirstMember()
    {
        var result = Run([Candidate(100, 1, 2), Candidate(10, 1), Candidate(10, 2)], Columns(1, 2), 2);

        Assert.Equal(22, result.BestCost);
        Assert.Equal(2, result.Depth);
        Assert.Equal([1, 2], result.Order.Take(2));
    }

    [Fact]
    public void ZeroCostCountsAsOne()
    {
        var result = Run([Candidate(0, 1)], Columns(1), 1);

        Assert.Equal(1, result.BestCost);
        Assert.Equal(1, result.Depth);
    }

    [Fact]
    public void CandidateNeedsBothUsableBits()
    {
        var result = Run(
            [new IndexStrategyCoveringCandidate(1, 1, Columns(1)), null, new IndexStrategyCoveringCandidate(4, 1, Columns(1))],
            Columns(1),
            2);

        Assert.Equal(long.MaxValue, result.BestCost);
        Assert.Equal(0, result.Depth);
    }

    [Fact]
    public void GainBelowTheCeilingShareIsSkipped()
    {
        var result = Run([Candidate(1, 1), Candidate(1, 2), Candidate(1, 3)], Columns(1, 2, 3), 2);

        Assert.Equal(long.MaxValue, result.BestCost);
    }

    [Fact]
    public void ExhaustingTheCandidatesSetsBestToZero()
    {
        var result = Run([Candidate(5, 1)], Columns(1, 2), 1);

        Assert.Equal(long.MaxValue, result.BestCost);

        var exhausted = Run([Candidate(5, 1)], Columns(1, 2), 2);

        Assert.Equal(0, exhausted.BestCost);
    }

    [Fact]
    public void RecordedDepthIsClampedToTheMaximum()
    {
        var candidates = new[] { Candidate(1, 1) };
        var result = new IndexStrategyCoveringResult(new int[1]) { Depth = 7 };
        IndexStrategyCoveringSearch.Search(candidates, [0], 0, Columns(1), 3, result);

        Assert.Equal(3, result.Depth);
    }

    [Fact]
    public void PositionBeyondMaximumDepthIsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => Run([Candidate(1, 1)], Columns(1), 1, maxDepth: 0));
    }
}
