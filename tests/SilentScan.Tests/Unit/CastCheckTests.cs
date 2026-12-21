using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;

namespace SilentScan.Tests.Unit;

public sealed class CastCheckTests
{
    private sealed class Environment : ICastCheckEnvironment
    {
        public bool UdtsEquivalent { get; init; }

        public int DimensionCapacity { get; init; } = 100;

        public bool AreUdtsEquivalent(TypeInfo source, TypeInfo target) => UdtsEquivalent;

        public int VectorDimensionCapacity(TypeInfo vector) => vector.Word2 == 0 ? DimensionCapacity : vector.Word2;

        public int CodePageOfCollation(int collationWord) => collationWord & 0xff;
    }

    private static readonly Environment Default = new();

    private static TypeInfo Of(byte xvt, ushort length = 0) => new(xvt, 0, length, 0, 0, 0);

    private static TypeInfo Vector(byte baseScale, ushort dimensions = 0) =>
        new(TdsTypeCode.VarBinary, 0, 0, 0, baseScale, 0) { Dword4 = 0xff, Word2 = dimensions };

    private static int Verdict(TypeInfo from, TypeInfo to, ICastCheckEnvironment? environment = null) =>
        CastCheck.Check(from, to, false, environment ?? Default).Verdict;

    [Fact]
    public void Check_ImplicitCellsMatchTheConversionTablesForEveryOrdinalPair()
    {
        var byOrdinal = new Dictionary<int, byte>();
        foreach (var xvt in Enumerable.Range(0, 256))
        {
            if (new TypeInfo((byte)xvt, 0, 0, 0, 0, 0).Ordinal is { } ordinal && ordinal != 0 && !byOrdinal.ContainsKey(ordinal))
            {
                byOrdinal[ordinal] = (byte)xvt;
            }
        }

        var mismatches = new List<string>();
        foreach (var (fromOrdinal, fromXvt) in byOrdinal)
        {
            foreach (var (toOrdinal, toXvt) in byOrdinal)
            {
                if (fromXvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml || toXvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml || fromXvt == TdsTypeCode.VarBinary || toXvt == TdsTypeCode.VarBinary)
                {
                    continue;
                }

                var engine = Verdict(Of(fromXvt), Of(toXvt)) == CastCheck.ImplicitAllowed;
                if (engine != ConversionTables.IsImplicitConversion(fromOrdinal, toOrdinal))
                {
                    mismatches.Add($"{fromOrdinal}->{toOrdinal}");
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(", ", mismatches));
    }

    [Theory]
    [InlineData(TdsTypeCode.SmallInt, TdsTypeCode.SqlInt, 2)]
    [InlineData(TdsTypeCode.SqlInt, TdsTypeCode.SmallInt, 2)]
    [InlineData(TdsTypeCode.UniqueIdentifier, TdsTypeCode.SqlInt, 0)]
    public void Check_UsesTheMatrixForPlainTypes(byte from, byte to, int expected) =>
        Assert.Equal(expected, Verdict(Of(from), Of(to)));

    [Fact]
    public void Check_RefusesALargeObjectCastToSqlVariant()
    {
        Assert.Equal(0, Verdict(Of(TdsTypeCode.VarChar, TypeInfo.UnlimitedLength), Of(TdsTypeCode.SqlVariant)));
        Assert.Equal(0, Verdict(Of(TdsTypeCode.Text), Of(TdsTypeCode.SqlVariant)));
        Assert.True(CastCheck.IsLargeObject(Of(TdsTypeCode.Json)));
        Assert.False(CastCheck.IsLargeObject(Of(TdsTypeCode.SqlInt)));
    }

    [Fact]
    public void Check_SendsAnEncryptedSideToTheEncryptedCheckAndKeepsItsReason()
    {
        var plain = Of(TdsTypeCode.SqlInt, 4);
        var encrypted = new TypeInfo(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, 0) { UnencryptedXvt = TdsTypeCode.SqlInt, EncryptionWord1C = 4 };
        var result = CastCheck.Check(plain, encrypted, true, Default);
        Assert.Equal(0, result.Verdict);
        Assert.Equal(EncryptedCastRaise.EncryptionStateMismatch, result.EncryptionReason);
    }

    [Fact]
    public void Check_TreatsAUserDefinedTypeWithTheEncryptedFlagAsNotEncrypted()
    {
        var udt = new TypeInfo(TdsTypeCode.UserDefined, 0x10, 0, 0, 0, 0) { Dword4 = 0x200 };
        Assert.Equal(2, Verdict(udt, udt, new Environment { UdtsEquivalent = true }));
        Assert.Equal(0, Verdict(udt, udt, new Environment { UdtsEquivalent = false }));
    }

    [Fact]
    public void Check_ComparesCollectionsOnlyWhenBothCarryAnIdentity()
    {
        var withId = new TypeInfo(TdsTypeCode.Xml, 0, 5, 0, 0, 0) { Word2 = 1, Qword8 = 2 };
        Assert.Equal(1, Verdict(withId, withId with { Qword8 = 3 }));
        Assert.Equal(Verdict(Of(TdsTypeCode.Xml), Of(TdsTypeCode.Xml)), Verdict(Of(TdsTypeCode.Xml), withId));
        Assert.Equal(Verdict(Of(TdsTypeCode.Xml), Of(TdsTypeCode.Xml)), Verdict(withId, withId));
    }

    [Fact]
    public void Check_RefusesACollectionWithAnIdentityToAUserDefinedType()
    {
        var withId = new TypeInfo(TdsTypeCode.Xml, 0, 5, 0, 0, 0);
        var udt = new TypeInfo(TdsTypeCode.UserDefined, 0, 0, 0, 0, 0) { Dword4 = 0x200 };
        Assert.Equal(0, Verdict(withId, udt));
    }

    [Fact]
    public void Check_RefusesAUserDefinedTypeWhoseSizeIsAtMostTheThreshold()
    {
        var small = new TypeInfo(TdsTypeCode.UserDefined, 0, 0, 0, 0, 0) { Dword4 = 0x100 };
        Assert.Equal(0, Verdict(small, Of(TdsTypeCode.Xml)));
        Assert.Equal(0, Verdict(Of(TdsTypeCode.Xml), small));
    }

    [Fact]
    public void Check_CastsAVectorToAStringOrJsonButNotToAnInteger()
    {
        Assert.Equal(2, Verdict(Vector(1), Of(TdsTypeCode.VarChar)));
        Assert.Equal(2, Verdict(Vector(1), Of(TdsTypeCode.NVarChar)));
        Assert.Equal(2, Verdict(Vector(1), Of(TdsTypeCode.Json)));
        Assert.Equal(0, Verdict(Vector(1), Of(TdsTypeCode.SqlInt)));
    }

    [Fact]
    public void Check_CastsOnlyNullStringsAndJsonToAVector()
    {
        Assert.Equal(2, Verdict(Of(0x00), Vector(1)));
        Assert.Equal(2, Verdict(Of(0x1f), Vector(1)));
        Assert.Equal(2, Verdict(Of(TdsTypeCode.VarChar), Vector(1)));
        Assert.Equal(2, Verdict(Of(TdsTypeCode.Json), Vector(1)));
        Assert.Equal(0, Verdict(Of(TdsTypeCode.SqlInt), Vector(1)));
    }

    [Fact]
    public void Check_ReportsAVectorBaseTypeMismatchAndADimensionMismatchWithoutRefusing()
    {
        var baseMismatch = CastCheck.Check(Vector(1), Vector(2), false, Default);
        Assert.Equal(2, baseMismatch.Verdict);
        Assert.Equal(CastCheckError.VectorBaseTypeMismatch, baseMismatch.Error);
        var dimensionMismatch = CastCheck.Check(Vector(1, 3), Vector(1, 4), false, Default);
        Assert.Equal(2, dimensionMismatch.Verdict);
        Assert.Equal(CastCheckError.VectorDimensionMismatch, dimensionMismatch.Error);
        var same = CastCheck.Check(Vector(1, 3), Vector(1, 3), false, Default);
        Assert.Equal(2, same.Verdict);
        Assert.Equal(CastCheckError.None, same.Error);
    }
}
