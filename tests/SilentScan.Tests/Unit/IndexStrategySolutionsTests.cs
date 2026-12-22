using SilentScan.Core.Optimizer.Engine.Rules;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategySolutionsTests
{
    private sealed class Source : IIndexStrategySolutionSource<string>
    {
        private readonly Queue<string> _filtered = new();

        public bool HasForcedSet { get; init; }

        public int IndexCount { get; init; }

        public int MinimumJoinSize { get; init; }

        public string? PrebuiltPlan { get; init; }

        public bool HasFilteredStrategy { get; init; }

        public bool RequiresSort { get; init; }

        public bool FirstIndexProvidesOrder { get; init; }

        public bool HasOutputRemap { get; init; }

        public void AddFiltered(string plan) => _filtered.Enqueue(plan);

        public IndexStrategySolution<string> AssembleForcedSet() => new("forced", 4);

        public IndexStrategySolution<string> AssembleIndexJoin(int indexCount) => new($"join{indexCount}");

        public string? NextFilteredSolution() => _filtered.TryDequeue(out var plan) ? plan : null;

        public string AddSort(string plan) => $"sort({plan})";

        public string AddRemap(string plan) => $"remap({plan})";
    }

    private static List<string> All(Source source)
    {
        var solutions = new IndexStrategySolutions<string>(source);
        var plans = new List<string>();
        while (solutions.BuildNext(false, out var plan, out _))
        {
            plans.Add(plan!);
        }

        Assert.Equal(4, solutions.State);
        return plans;
    }

    [Fact]
    public void WalksForcedThenJoinsThenPrebuiltThenFiltered()
    {
        var source = new Source { HasForcedSet = true, IndexCount = 3, MinimumJoinSize = 1, PrebuiltPlan = "prebuilt", HasFilteredStrategy = true };
        source.AddFiltered("filtered");

        Assert.Equal(["forced", "join1", "join3", "prebuilt", "filtered"], All(source));
    }

    [Fact]
    public void JoinSizesUpToTheMinimumAreNotSkipped()
    {
        var source = new Source { IndexCount = 3, MinimumJoinSize = 3 };

        Assert.Equal(["join1", "join2", "join3"], All(source));
    }

    [Fact]
    public void ForcedSetReportsItsOrdinal()
    {
        var solutions = new IndexStrategySolutions<string>(new Source { HasForcedSet = true });

        Assert.True(solutions.BuildNext(false, out var plan, out var ordinal));
        Assert.Equal("forced", plan);
        Assert.Equal(4, ordinal);
    }

    [Fact]
    public void FinishedStateReturnsNothing()
    {
        var solutions = new IndexStrategySolutions<string>(new Source { IndexCount = 2 }, initialState: 4);

        Assert.False(solutions.BuildNext(false, out var plan, out var ordinal));
        Assert.Null(plan);
        Assert.Equal(-1, ordinal);
    }

    [Theory]
    [InlineData(true, false, false, "remap(sort(join1))")]
    [InlineData(true, true, false, "remap(join1)")]
    [InlineData(false, false, false, "remap(join1)")]
    [InlineData(true, false, true, "sort(join1)")]
    public void AppliesSortAndRemap(bool requiresSort, bool providesOrder, bool callerHandlesRemap, string expected)
    {
        var source = new Source
        {
            IndexCount = 1,
            RequiresSort = requiresSort,
            FirstIndexProvidesOrder = providesOrder,
            HasOutputRemap = true,
        };

        Assert.True(new IndexStrategySolutions<string>(source).BuildNext(callerHandlesRemap, out var plan, out _));
        Assert.Equal(expected, plan);
    }
}
