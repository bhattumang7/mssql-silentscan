using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TypeOrderComparisonTests
{
    private static TypeInfo Of(byte xvt) => new(xvt, 0, 0, 0, 0, 0);

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.BigInt, -1)]
    [InlineData(TdsTypeCode.BigInt, TdsTypeCode.SqlInt, 1)]
    [InlineData(TdsTypeCode.SqlDecimal, TdsTypeCode.Numeric, 0)]
    [InlineData(TdsTypeCode.SqlChar, TdsTypeCode.SqlChar, 0)]
    [InlineData(TdsTypeCode.SqlChar, TdsTypeCode.VarChar, 0)]
    [InlineData(TdsTypeCode.NChar, TdsTypeCode.NVarChar, 0)]
    [InlineData(TdsTypeCode.Binary, TdsTypeCode.VarBinary, 0)]
    [InlineData(TdsTypeCode.VarChar, TdsTypeCode.NChar, -1)]
    [InlineData(TdsTypeCode.NChar, TdsTypeCode.VarChar, 1)]
    [InlineData(TdsTypeCode.SqlChar, TdsTypeCode.VarBinary, 1)]
    [InlineData(TdsTypeCode.VarBinary, TdsTypeCode.SqlChar, -1)]
    [InlineData(TdsTypeCode.Binary, TdsTypeCode.SqlChar, -1)]
    [InlineData(TdsTypeCode.VarChar, TdsTypeCode.SqlInt, -1)]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.VarChar, 1)]
    public void OrdersByPrecedenceWithClassExceptions(byte first, byte second, int expected) =>
        Assert.Equal(expected, TypeOrderComparison.Compare(Of(first), Of(second)));

    [Fact]
    public void ATypeWithoutAnOrdinalIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TypeOrderComparison.Compare(Of(0x02), Of(TdsTypeCode.SqlInt)));
        Assert.Throws<ArgumentOutOfRangeException>(() => TypeOrderComparison.Compare(Of(TdsTypeCode.SqlInt), Of(0x02)));
    }
}
