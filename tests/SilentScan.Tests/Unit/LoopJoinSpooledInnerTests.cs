using SilentScan.Core.Optimizer.Engine.Rules;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class LoopJoinSpooledInnerTests
{
    [Theory]
    [InlineData(false, 2, 10.0, 20L, true)]
    [InlineData(true, 2, 10.0, 20L, false)]
    [InlineData(false, 1, 10.0, 20L, false)]
    [InlineData(false, 2, 1.0, 20L, false)]
    [InlineData(false, 2, 10.0, 8060L, true)]
    [InlineData(false, 2, 10.0, 8061L, false)]
    public void JoinInnerIsSpooledWithoutAPlainAlternative(bool isApply, int innerTables, double outerRows, long recordBytes, bool expected) =>
        Assert.Equal(expected, JoinToNestedLoopsRule.SpoolsInnerOnly(isApply, innerTables, outerRows, recordBytes));
}
