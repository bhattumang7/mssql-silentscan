using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public class TableReferenceCalleeChecksTests
{
    [Theory]
    [InlineData(0x40ul, false, 0)]
    [InlineData(0x100000ul, false, 1)]
    [InlineData(0x100000ul, true, 0)]
    [InlineData(1ul, false, 1)]
    [InlineData(0x2dul, false, 4)]
    [InlineData(0x8000000000000000ul, false, 1)]
    public void MemoryOptimizedHintsRaisePerRefusedBit(ulong parsed, bool statistics, int count)
    {
        var errors = new List<TableBindError>();
        var accepted = TableReferenceCalleeChecks.CheckMemoryOptimizedHints(new TableHintState { ParsedFlags = parsed }, 0, statistics, errors);
        Assert.Equal((count == 0, count), (accepted, errors.Count));
        Assert.All(errors, error => Assert.Equal(new TableBindError(10794, 16, 82), error));
    }

    [Fact]
    public void StripModeRemovesRefusedHints()
    {
        var hints = new TableHintState { ParsedFlags = 0x41, EffectiveFlags = 0x41 };
        Assert.True(TableReferenceCalleeChecks.CheckMemoryOptimizedHints(hints, 2, false, []));
        Assert.Equal((0x40ul, 0x40ul), (hints.ParsedFlags, hints.EffectiveFlags));
        Assert.True(TableReferenceCalleeChecks.CheckMemoryOptimizedHints(null, 2, false, []));
    }

    [Theory]
    [InlineData(2, 2, false, true, new int[0])]
    [InlineData(1, 2, false, false, new[] { 313, 313 })]
    [InlineData(3, 2, false, false, new[] { 8144, 8144 })]
    [InlineData(2, 2, true, true, new[] { 4421, 4421 })]
    [InlineData(null, 2, false, false, new[] { 216, 216, 313, 313 })]
    [InlineData(null, 0, false, true, new[] { 216, 216 })]
    public void StreamingArguments(int? supplied, int declared, bool target, bool transformed, int[] numbers)
    {
        var result = TableReferenceCalleeChecks.CheckStreamingArguments(supplied, declared, target);
        Assert.Equal(transformed, result.Transformed);
        Assert.Equal(numbers, result.Errors.Select(e => e.Number));
    }
}
