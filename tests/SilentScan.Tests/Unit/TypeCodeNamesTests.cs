using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TypeCodeNamesTests
{
    [Theory]
    [InlineData(0x00, "void type")]
    [InlineData(0x01, "table")]
    [InlineData(0x1f, "NULL")]
    [InlineData(0x22, "image")]
    [InlineData(0x23, "text")]
    [InlineData(0x24, "uniqueidentifier")]
    [InlineData(0x28, "date")]
    [InlineData(0x29, "time")]
    [InlineData(0x2a, "datetime2")]
    [InlineData(0x2b, "datetimeoffset")]
    [InlineData(0x30, "tinyint")]
    [InlineData(0x34, "smallint")]
    [InlineData(0x38, "int")]
    [InlineData(0x3a, "smalldatetime")]
    [InlineData(0x3b, "real")]
    [InlineData(0x3c, "money")]
    [InlineData(0x3d, "datetime")]
    [InlineData(0x3e, "float")]
    [InlineData(0x62, "sql_variant")]
    [InlineData(0x63, "ntext")]
    [InlineData(0x68, "bit")]
    [InlineData(0x6a, "decimal")]
    [InlineData(0x6c, "numeric")]
    [InlineData(0x7a, "smallmoney")]
    [InlineData(0x7f, "bigint")]
    [InlineData(0xa5, "varbinary")]
    [InlineData(0xa7, "varchar")]
    [InlineData(0xad, "binary")]
    [InlineData(0xaf, "char")]
    [InlineData(0xbd, "timestamp")]
    [InlineData(0xe7, "nvarchar")]
    [InlineData(0xef, "nchar")]
    [InlineData(0xf0, "udt")]
    [InlineData(0xf1, "xml")]
    [InlineData(0xf2, "xml")]
    [InlineData(0xf3, "table type")]
    [InlineData(0xf4, "json")]
    [InlineData(0xfa, "cursor")]
    public void EachListedCodeHasItsName(byte code, string name) => Assert.Equal(name, TypeCodeNames.Of(code));

    [Fact]
    public void EveryOtherCodeIsUnknown()
    {
        var unknown = Enumerable.Range(0, 256).Count(code => TypeCodeNames.Of((byte)code) == "unknown");
        Assert.Equal(218, unknown);
    }

    [Fact]
    public void VectorElementsAreSingleOrHalf()
    {
        Assert.Equal("float32", TypeCodeNames.VectorElement(0));
        Assert.Equal("float16", TypeCodeNames.VectorElement(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => TypeCodeNames.VectorElement(2));
    }
}
