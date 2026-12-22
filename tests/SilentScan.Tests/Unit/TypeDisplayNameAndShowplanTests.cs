using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TypeDisplayNameAndShowplanTests
{
    private sealed class Names : TypeDisplayName
    {
        protected override string NameOfFlaggedType(TypeInfo type, int capacity) => "flagged";

        protected override string NameFromTypeProvider(ushort word2, uint dword4, int capacity, bool appendSize, bool fourth, bool fifth) =>
            $"provided {word2} {dword4} {appendSize} {fourth} {fifth}";
    }

    private sealed class Showplan(bool renderStyle) : ConversionShowplan(new Names())
    {
        public List<int> Rendered { get; } = [];

        protected override object? RenderArgument(int index)
        {
            Rendered.Add(index);
            return index == 1 && !renderStyle ? null : $"argument {index}";
        }
    }

    private static readonly Names Default = new();

    private static TypeInfo Of(byte xvt, ushort length = 0, byte precision = 0, byte scale = 0, byte flags = 0, uint dword4 = 0) =>
        new(xvt, flags, length, precision, scale, 0) { Dword4 = dword4 };

    private static string Name(TypeInfo type, bool size, int capacity = 100) => Default.Format(type, capacity, size, false, false, false, false);

    [Theory]
    [InlineData(TdsTypeCode.VarChar, 20, "varchar(20)")]
    [InlineData(TdsTypeCode.NVarChar, 40, "nvarchar(20)")]
    [InlineData(TdsTypeCode.NChar, 4, "nchar(2)")]
    [InlineData(TdsTypeCode.Binary, 8, "binary(8)")]
    [InlineData(TdsTypeCode.SqlInt, 4, "int")]
    [InlineData(TdsTypeCode.Text, 16, "text")]
    public void SizeIsAppendedOnRequest(byte xvt, int length, string expected) =>
        Assert.Equal(expected, Name(Of(xvt, (ushort)length), true));

    [Fact]
    public void UnlimitedStringShowsMaxWithoutARequestAndOthersDoNot()
    {
        Assert.Equal("varchar(max)", Name(Of(TdsTypeCode.VarChar, 0xffff), false));
        Assert.Equal("varchar", Name(Of(TdsTypeCode.VarChar, 20), false));
        Assert.Equal("xml", Name(Of(TdsTypeCode.Xml, 0xffff), false));
    }

    [Fact]
    public void NumericAndTimeSuffixes()
    {
        Assert.Equal("decimal(18,2)", Name(Of(TdsTypeCode.SqlDecimal, 9, 18, 2), true));
        Assert.Equal("numeric(9,0)", Name(Of(TdsTypeCode.Numeric, 5, 9), true));
        Assert.Equal("time(7)", Name(Of(TdsTypeCode.Time, 5, 16, 7), true));
        Assert.Equal("datetime2(3)", Name(Of(TdsTypeCode.DateTime2, 7, 23, 3), true));
    }

    [Theory]
    [InlineData(TdsTypeCode.VarChar, 7, "")]
    [InlineData(TdsTypeCode.VarChar, 14, "varchar(20)")]
    [InlineData(TdsTypeCode.VarChar, 13, "")]
    public void StringSuffixNeedsSevenCharactersOfRoom(byte xvt, int capacity, string expected) =>
        Assert.Equal(expected, Name(Of(xvt, 20), true, capacity));

    [Fact]
    public void NumericAndTimeRoomLimits()
    {
        Assert.Equal("", Name(Of(TdsTypeCode.SqlDecimal, 9, 18, 2), true, 14));
        Assert.Equal("decimal(18,2)", Name(Of(TdsTypeCode.SqlDecimal, 9, 18, 2), true, 15));
        Assert.Equal("", Name(Of(TdsTypeCode.Time, 5, 16, 7), true, 7));
        Assert.Equal("time(7)", Name(Of(TdsTypeCode.Time, 5, 16, 7), true, 8));
    }

    [Fact]
    public void SuffixLongerThanTheRoomThrows() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Name(new TypeInfo(TdsTypeCode.VarBinary, 0, 8000, 0, 1, 0) { Dword4 = 0xff }, true, 16));

    [Theory]
    [InlineData(0, 20, "vector(3)")]
    [InlineData(1, 14, "vector(3,float16)")]
    public void VectorSuffixNamesTheDimensionCount(byte element, int length, string expected) =>
        Assert.Equal(expected, Name(Of(TdsTypeCode.VarBinary, (ushort)length, scale: element, dword4: 0xff), true));

    [Fact]
    public void ProviderNamesUserAndTableTypes()
    {
        var udt = Of(TdsTypeCode.UserDefined, dword4: 300) with { Word2 = 5 };
        Assert.Equal("provided 5 300 True False True", Default.Format(udt, 100, true, false, true, false, false));
        Assert.StartsWith("provided", Name(Of(TdsTypeCode.Table), false));
    }

    [Fact]
    public void FlaggedTypeIsDeferredKeptOrReplacedByItsUnderlyingType()
    {
        var flagged = Of(TdsTypeCode.VarBinary, 64, flags: 0x10) with
        {
            UnencryptedXvt = TdsTypeCode.SqlDecimal,
            EncryptionWord1C = 9,
            EncryptionByte1E = 10,
            EncryptionByte1F = 3,
        };
        Assert.Equal("flagged", Default.Format(flagged, 100, true, false, false, true, true));
        Assert.Equal("varbinary(64)", Default.Format(flagged, 100, true, false, false, false, true));
        Assert.Equal("decimal(10,3)", Default.Format(flagged, 100, true, false, false, false, false));
        var udt = Of(TdsTypeCode.UserDefined, flags: 0x10, dword4: 300);
        Assert.StartsWith("provided", Default.Format(udt, 100, false, false, false, true, false));
    }

    [Fact]
    public void AliasTypesGoToTheProvider()
    {
        Assert.StartsWith("provided", Default.FormatAlias(Of(TdsTypeCode.SqlInt, dword4: 0x100), 100, false, false, false));
        Assert.Equal("int", Default.FormatAlias(Of(TdsTypeCode.SqlInt, dword4: 0xff), 100, false, false, false));
        Assert.StartsWith("provided", Default.FormatAlias(Of(TdsTypeCode.Table, dword4: 0x200), 100, false, false, false));
        Assert.Equal("flagged", Default.FormatAlias(Of(TdsTypeCode.VarBinary, flags: 0x10, dword4: 0xa5), 100, false, false, false));
    }

    [Theory]
    [InlineData(TdsTypeCode.VarChar, 20, "Length=20")]
    [InlineData(TdsTypeCode.VarChar, 0xffff, "Length=2147483647")]
    [InlineData(TdsTypeCode.SqlDecimal, 9, "Precision=18,Scale=2")]
    [InlineData(TdsTypeCode.SqlFloat, 8, "Precision=18")]
    [InlineData(TdsTypeCode.Real, 4, "Precision=18")]
    [InlineData(TdsTypeCode.Time, 5, "Scale=2")]
    [InlineData(TdsTypeCode.SqlInt, 4, "")]
    public void ShowplanSizeAttributesDependOnTheType(byte xvt, int length, string expected)
    {
        var convert = new Showplan(false).Build(Of(xvt, (ushort)length, 18, 2), 0, 0, 1);
        var sizes = convert.Attributes
            .Where(a => a.Kind is ConversionShowplanFieldKind.Length or ConversionShowplanFieldKind.Precision or ConversionShowplanFieldKind.Scale)
            .Select(a => $"{a.Kind}={a.Number}");
        Assert.Equal(expected, string.Join(',', sizes));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void ShowplanWithoutStyleArgumentCarriesTheStyleNumber(byte marker, int implicitValue)
    {
        var plan = new Showplan(true);
        var convert = plan.Build(Of(TdsTypeCode.SqlInt), 121, marker, 1);
        Assert.Equal(121, convert.Attributes.Single(a => a.Kind == ConversionShowplanFieldKind.Style).Number);
        Assert.Equal(implicitValue, convert.Attributes.Single(a => a.Kind == ConversionShowplanFieldKind.Implicit).Number);
        Assert.Equal([0], plan.Rendered);
        Assert.Equal(["argument 0"], convert.Elements);
        var data = convert.Attributes[0];
        Assert.Equal(("int", 6, true), (data.Text, data.Number, data.SingleByteText));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void ShowplanWithStyleArgumentNestsItAndZeroesTheNumber(bool renders, int children)
    {
        var plan = new Showplan(renders);
        var convert = plan.Build(Of(TdsTypeCode.SqlInt), 121, 0, 2);
        Assert.Equal(0, convert.Attributes.Single(a => a.Kind == ConversionShowplanFieldKind.Style).Number);
        Assert.Equal([1, 0], plan.Rendered);
        var style = Assert.IsType<ConversionShowplanElement>(convert.Elements[0]);
        Assert.Equal(ConversionShowplanElementKind.Style, style.Kind);
        Assert.Equal(children, style.Elements.Count);
        Assert.Equal("argument 0", convert.Elements[1]);
    }
}
