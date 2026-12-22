using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TableObjectKindsTests
{
    private static TableObjectTraits Of(string type, bool hekaton = false, int history = 0, int start = 0, int end = 0, bool ledger = false) =>
        new(TableObjectKinds.Encode(type), false, hekaton, history, start, end, ledger);

    [Theory]
    [InlineData("U ", 0x2055)]
    [InlineData("V ", 0x2056)]
    [InlineData("IF", 0x4649)]
    [InlineData("TF", 0x4654)]
    [InlineData("FT", 0x5446)]
    [InlineData("ET", 0x5445)]
    [InlineData("IT", 0x5449)]
    [InlineData("S ", 0x2053)]
    [InlineData("SQ", 0x5153)]
    [InlineData("SN", 0x4e53)]
    [InlineData("TT", 0x5454)]
    public void TheTypeCodeIsTheCatalogTypeAsLittleEndianCharacters(string type, int code)
    {
        Assert.Equal((ushort)code, TableObjectKinds.Encode(type));
        Assert.Equal(type, TableObjectKinds.Decode((ushort)code));
    }

    [Fact]
    public void ShortTypeNamesArePaddedWithASpace() => Assert.Equal(TableObjectKinds.UserTable, TableObjectKinds.Encode("U"));

    [Fact]
    public void TablesAndTableFunctionsAreToldApart()
    {
        Assert.True(TableObjectKinds.IsTable(Of("U "), false));
        Assert.True(TableObjectKinds.IsTable(Of("ET"), false));
        Assert.False(TableObjectKinds.IsTable(Of("V "), false));
        Assert.True(TableObjectKinds.IsTable(Of("V "), true));
        Assert.True(TableObjectKinds.IsTableFunction(Of("TF"), false));
        Assert.False(TableObjectKinds.IsTableFunction(Of("TF"), true));
        Assert.True(TableObjectKinds.IsTableFunction(Of("FT"), true));
        Assert.True(TableObjectKinds.TakesArguments(Of("IF"), false));
        Assert.False(TableObjectKinds.TakesArguments(Of("U "), false));
    }

    [Fact]
    public void MemoryOptimizedTemporalAndLedgerChecksNeedTheirMarkers()
    {
        Assert.True(TableObjectKinds.IsMemoryOptimized(Of("U ", hekaton: true)));
        Assert.False(TableObjectKinds.IsMemoryOptimized(Of("V ", hekaton: true)));
        Assert.False(TableObjectKinds.IsMemoryOptimized(Of("U ")));
        Assert.True(TableObjectKinds.IsTemporalHistory(Of("U ", history: 5)));
        Assert.False(TableObjectKinds.IsTemporalHistory(Of("V ", history: 5)));
        Assert.True(TableObjectKinds.IsSystemTemporal(Of("U ", start: 1, end: 2) with { SystemHistoryTableId = 7 }));
        Assert.False(TableObjectKinds.IsSystemTemporal(Of("U ", start: 1)));
        Assert.True(TableObjectKinds.IsView(Of("V ")));
        Assert.False(TableObjectKinds.IsView(Of("U ")));
        Assert.True(TableObjectKinds.IsLedgerView(Of("V ", ledger: true)));
        Assert.False(TableObjectKinds.IsLedgerView(Of("U ", ledger: true)));
    }

    [Fact]
    public void ASystemTemporalTableNeedsAPeriodAndALinkedHistoryTable()
    {
        Assert.True(TableObjectKinds.IsSystemTemporal(Of("U ", start: 2, end: 3) with { SystemHistoryTableId = 9 }));
        Assert.False(TableObjectKinds.IsSystemTemporal(Of("U ", start: 2, end: 3)));
        Assert.False(TableObjectKinds.IsSystemTemporal(Of("U ", history: 5)));
        Assert.False(TableObjectKinds.IsSystemTemporal(Of("V ", start: 2, end: 3) with { SystemHistoryTableId = 9 }));
    }

    [Fact]
    public void AHistoryTableHasALinkedCurrentTableAndNoPeriodOfItsOwn()
    {
        Assert.True(TableObjectKinds.IsTemporalHistory(Of("U ", history: 5)));
        Assert.False(TableObjectKinds.IsTemporalHistory(Of("U ", history: 5, start: 2, end: 3)));
    }
}
