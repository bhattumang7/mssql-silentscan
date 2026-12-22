using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class CompileErrorDeferralTests
{
    private static ExecutionLevelFacts Facts(
        byte optionFlags = 0,
        byte contextFlags20 = 0,
        uint contextFlags90 = 0,
        bool hasStatementSource = false,
        bool hasParser = false,
        StatementSequenceHead head = default,
        uint? directFlags = null,
        byte deferFlags = 0,
        int deferredId = 0) =>
        new(optionFlags, contextFlags20, contextFlags90, hasStatementSource, hasParser, head, directFlags, deferFlags, deferredId);

    [Fact]
    public void AStatementOtherThanTheDeferredOneDefers() =>
        Assert.True(CompileErrorDeferral.Defers(Facts(deferredId: 3), 4));

    [Fact]
    public void TheDeferredStatementItselfDoesNotDefer() =>
        Assert.False(CompileErrorDeferral.Defers(Facts(deferredId: 3), 3));

    [Fact]
    public void TheOptionBitStopsDeferral() =>
        Assert.False(CompileErrorDeferral.Defers(Facts(optionFlags: 2, deferredId: 3), 4));

    [Fact]
    public void ATrackedSequenceAnswersWithItsResultBit()
    {
        Assert.True(CompileErrorDeferral.Defers(Facts(deferFlags: 3, deferredId: 3), 3));
        Assert.False(CompileErrorDeferral.Defers(Facts(deferFlags: 2, deferredId: 3), 4));
    }

    [Fact]
    public void ASchemaBoundContextStopsDeferral() =>
        Assert.False(CompileErrorDeferral.Defers(Facts(contextFlags20: 8, contextFlags90: 0x4000000, deferredId: 3), 4));

    [Fact]
    public void TheContextFlagNeedsTheContextBit() =>
        Assert.True(CompileErrorDeferral.Defers(Facts(contextFlags20: 0, contextFlags90: 0x4000000, deferredId: 3), 4));

    [Fact]
    public void ASchemaBoundFirstStatementStopsDeferral()
    {
        Assert.True(CompileErrorDeferral.IsSchemaBound(Facts(hasStatementSource: true, directFlags: 0x100)));
        Assert.False(CompileErrorDeferral.IsSchemaBound(Facts(hasStatementSource: true, directFlags: 0xff)));
        Assert.False(CompileErrorDeferral.IsSchemaBound(Facts(hasStatementSource: false, directFlags: 0x100)));
    }

    [Fact]
    public void TheParserHeadIsTheDirectStatementOrAFallbackOfKindTwo()
    {
        var direct = new StatementSequenceHead(0x100, null, 0);
        var fallback = new StatementSequenceHead(null, 0x100, 2);
        var wrongKind = new StatementSequenceHead(null, 0x100, 1);
        Assert.True(CompileErrorDeferral.IsSchemaBound(Facts(hasStatementSource: true, hasParser: true, head: direct)));
        Assert.True(CompileErrorDeferral.IsSchemaBound(Facts(hasStatementSource: true, hasParser: true, head: fallback)));
        Assert.False(CompileErrorDeferral.IsSchemaBound(Facts(hasStatementSource: true, hasParser: true, head: wrongKind)));
    }

    [Fact]
    public void OnlyTheValueTwoBitsCount()
    {
        Assert.True(CompileErrorDeferral.Defers(Facts(optionFlags: 4, deferredId: 3), 4));
        Assert.True(CompileErrorDeferral.DefersForStatement(Facts(deferFlags: 5, deferredId: 3), 4));
    }
}
