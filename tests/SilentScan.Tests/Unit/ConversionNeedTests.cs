using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ConversionNeedTests
{
    private sealed class Environment : IConversionNeedEnvironment
    {
        public bool UdtsEquivalent { get; init; }

        public bool CollectionEqual { get; init; } = true;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => UdtsEquivalent;

        public int VectorDimensionCapacity(TypeInfo vector) => 0;

        public int CodePageOfCollation(int collationWord) => CollationClassification.CodePageOfCollation(collationWord);

        public bool CollectionsEqual(TypeInfo first, TypeInfo second) => CollectionEqual;
    }

    private static readonly Environment Default = new();

    private static int Word(string name)
    {
        Assert.True(CollationWords.TryGet(name, out var word));
        return word;
    }

    private static TypeInfo Of(byte xvt, ushort length = 4, byte flags = 0, int collation = 0x0409) => new(xvt, flags, length, 10, 2, collation);

    private static bool Needed(TypeInfo a, TypeInfo b, bool exact = true, uint category = 0, Environment? env = null) =>
        ConversionNeed.Needed(a, b, exact, category, env ?? Default);

    [Fact]
    public void SameFixedTypeNeedsNothingAndDifferentFixedTypesNeedAConversion()
    {
        Assert.False(Needed(Of(TdsTypeCode.SqlInt), Of(TdsTypeCode.SqlInt)));
        Assert.True(Needed(Of(TdsTypeCode.SmallInt, 2), Of(TdsTypeCode.SqlInt)));
    }

    [Fact]
    public void NumericTypesCompareAcrossBothNumericKindsByPrecisionAndScale()
    {
        Assert.False(Needed(Of(0x6a, 9), Of(0x6c, 9)));
        Assert.True(Needed(Of(0x6a, 9) with { Precision = 12 }, Of(0x6c, 9)));
        Assert.True(Needed(Of(TdsTypeCode.SqlInt), Of(0x6a, 9)));
    }

    [Fact]
    public void StringsCompareByLengthFlagsAndCollation()
    {
        Assert.False(Needed(Of(TdsTypeCode.VarChar, 20), Of(TdsTypeCode.VarChar, 20)));
        Assert.True(Needed(Of(TdsTypeCode.VarChar, 40), Of(TdsTypeCode.VarChar, 20)));
        Assert.True(Needed(Of(TdsTypeCode.NVarChar, 40), Of(TdsTypeCode.NVarChar, 20)));
        Assert.False(Needed(Of(TdsTypeCode.NVarChar, 20), Of(TdsTypeCode.NVarChar, 40)));
        Assert.True(Needed(Of(TdsTypeCode.NVarChar, 20), Of(TdsTypeCode.NVarChar, ushort.MaxValue)));
    }

    [Fact]
    public void ShorterVarcharIntoLongerNeedsNothingOnlyWhenTrimmingIsOff()
    {
        Assert.True(Needed(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarChar, 20)));
        Assert.False(Needed(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarChar, 20, 2)));
        Assert.True(Needed(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarChar, ushort.MaxValue)));
    }

    [Fact]
    public void FixedCharNeverMatchesFixedVarcharInExactMode()
    {
        Assert.True(Needed(Of(TdsTypeCode.SqlChar, 10), Of(TdsTypeCode.VarChar, 10), exact: false));
        Assert.True(Needed(Of(TdsTypeCode.Binary, 10), Of(TdsTypeCode.VarBinary, 10), exact: false));
    }

    [Fact]
    public void CollationCategoryAsksForAConversionWhenTheCollationsDiffer()
    {
        var a = Of(TdsTypeCode.NVarChar, 20);
        var b = Of(TdsTypeCode.NVarChar, 20, 0, 0x0809);
        Assert.False(Needed(a, b, category: 0));
        Assert.True(Needed(a, b, category: 1));
        Assert.False(Needed(a, a, category: 1));
        Assert.False(Needed(Of(TdsTypeCode.SqlInt), Of(TdsTypeCode.SqlInt), category: 1));
    }

    [Fact]
    public void NarrowStringsWithTheSameCodePageNeedNothing()
    {
        Assert.False(Needed(Of(TdsTypeCode.SqlChar, 10, 0, Word("Latin1_General_CI_AS")), Of(TdsTypeCode.SqlChar, 10, 0, Word("Latin1_General_CS_AS"))));
        Assert.True(Needed(Of(TdsTypeCode.SqlChar, 10, 0, Word("Latin1_General_CI_AS")), Of(TdsTypeCode.SqlChar, 10, 0, Word("Czech_CI_AS"))));
    }

    [Fact]
    public void LongVarbinaryRequiresTheSameMarkerScaleAndMaxLength()
    {
        var marked = Of(TdsTypeCode.VarBinary, ushort.MaxValue) with { Dword4 = 0xff };
        Assert.False(Needed(marked, marked));
        Assert.True(Needed(marked, Of(TdsTypeCode.VarBinary, ushort.MaxValue)));
        Assert.True(Needed(Of(TdsTypeCode.VarBinary, 10), marked));
    }

    [Fact]
    public void DateTimeTypesCompareScale()
    {
        Assert.False(Needed(Of(0x2a, 8), Of(0x2a, 8)));
        Assert.True(Needed(Of(0x2a, 8), Of(0x2a, 8) with { Scale = 5 }));
        Assert.True(Needed(Of(0x2a, 8), Of(0x2b, 10)));
    }

    [Fact]
    public void UserDefinedTypesNeedTheSameIdentityOrAnEquivalence()
    {
        var udt = Of(TdsTypeCode.UserDefined, 0x200) with { Word2 = 7, Dword4 = 11 };
        Assert.False(Needed(udt, udt));
        Assert.True(Needed(udt, udt with { Dword4 = 12 }));
        Assert.True(Needed(udt, udt with { Word2 = 8 }));
        Assert.False(Needed(udt, udt with { Word2 = 8 }, env: new Environment { UdtsEquivalent = true }));
    }

    [Fact]
    public void EncryptedAndPlainTypesAlwaysNeedAConversion() =>
        Assert.True(Needed(Of(TdsTypeCode.SqlInt) with { Flags = 0x10 }, Of(TdsTypeCode.SqlInt)));

    [Fact]
    public void TextAndOtherLegacyTypesNeedTheSameTypeAndCollation()
    {
        Assert.False(Needed(Of(TdsTypeCode.Text, 16), Of(TdsTypeCode.Text, 16)));
        Assert.True(Needed(Of(TdsTypeCode.Text, 16, 0, Word("Latin1_General_CI_AS")), Of(TdsTypeCode.Text, 16, 0, Word("Czech_CI_AS"))));
        Assert.True(Needed(Of(0x01, 0), Of(0x01, 0)));
    }
}
