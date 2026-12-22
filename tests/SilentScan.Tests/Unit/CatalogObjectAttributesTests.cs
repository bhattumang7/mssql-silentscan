using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class CatalogObjectAttributesTests
{
    private const ushort Ordinary = 5;

    private const ushort Resource = 0x7fff;

    [Theory]
    [InlineData(Ordinary, 0u, 0u, 0, 0x06, 0x00, 0x00)]
    [InlineData(Ordinary, 1u, 0u, 0, 0x07, 0x00, 0x00)]
    [InlineData(Resource, 0u, 0u, 0, 0x03, 0x01, 0x00)]
    [InlineData(Resource, 1u, 0u, 0, 0x01, 0x00, 0x00)]
    [InlineData(Resource, 0x20u, 0u, 0, 0x03, 0x00, 0x00)]
    [InlineData(Resource, 0u, 4u, 0, 0x07, 0x01, 0x00)]
    [InlineData(Resource, 0x80u, 0u, 0x28f, 0x07, 0x01, 0x01)]
    [InlineData(Resource, 0x80u, 0u, 0x290, 0x03, 0x01, 0x01)]
    [InlineData(Ordinary, 0u, 0x10u, 0, 0x0e, 0x00, 0x00)]
    [InlineData(Ordinary, 0u, 0x80u, 0, 0x16, 0x00, 0x00)]
    [InlineData(Ordinary, 0u, 0x400u, 0, 0x26, 0x00, 0x00)]
    [InlineData(Ordinary, 0u, 0x800u, 0, 0x46, 0x00, 0x00)]
    [InlineData(Ordinary, 0u, 0x10000u, 0, 0x86, 0x00, 0x00)]
    [InlineData(Ordinary, 0u, 0x8000u, 0, 0x06, 0x02, 0x00)]
    [InlineData(Ordinary, 0u, 0x2000000u, 0, 0x06, 0x04, 0x00)]
    [InlineData(Ordinary, 4u, 0u, 0, 0x06, 0x08, 0x00)]
    [InlineData(Ordinary, 2u, 0u, 0, 0x06, 0x10, 0x00)]
    [InlineData(Ordinary, 0x10u, 0u, 0, 0x06, 0x20, 0x00)]
    [InlineData(Ordinary, 0x40u, 0u, 0, 0x06, 0x40, 0x00)]
    [InlineData(Ordinary, 0u, 1u, 0, 0x06, 0x80, 0x00)]
    [InlineData(Ordinary, 0x80000000u, 0u, 0, 0x06, 0x00, 0x02)]
    [InlineData(Ordinary, 0u, 0x20u, 0, 0x06, 0x00, 0x04)]
    public void TheStatusWordsBecomeTheFlagBytes(ushort database, uint status, uint extended, int version, int first, int second, int third)
    {
        var row = new CatalogObjectRow(0x2056, 11, status, extended);

        var block = CatalogObjectAttributes.FromCatalogRow(row, database, (ushort)version);

        Assert.Equal(new ObjectAttributeBlock(11, 0x2056, (byte)first, (byte)second, (byte)third), block);
    }

    [Fact]
    public void TheThirdByteKeepsItsUpperBits() =>
        Assert.Equal(0xf8, CatalogObjectAttributes.FromCatalogRow(default, Ordinary, 0, 0xff).ThirdFlags);

    [Fact]
    public void ABatchTableDefinitionIsAUserTableWithTheSecondBit() =>
        Assert.Equal(new ObjectAttributeBlock(0, TableObjectKinds.UserTable, 2, 0, 0), CatalogObjectAttributes.ForBatchTableDefinition());
}
