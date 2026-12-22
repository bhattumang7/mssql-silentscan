using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class CastCollationDerivationTests
{
    private static AlgTypeInfo Element(byte label, int collation, byte xvt = TdsTypeCode.NVarChar, byte flags = 0) =>
        new(new TypeInfo(xvt, 0, 10, 0, 0, collation), flags, label);

    private static readonly AlgTypeInfo Unicode = Element(0, 0, TdsTypeCode.NVarChar, 7);

    private static readonly AlgTypeInfo Narrow = Element(0, 0, TdsTypeCode.VarChar);

    private static CastCollationResult Derive(AlgTypeInfo current, bool reject, bool raise, params AlgTypeInfo[] operands) =>
        CastCollationDerivation.Derive(current, operands, reject, raise, 9);

    [Fact]
    public void WithoutCharacterOperandsTheDefaultTypeComesBack()
    {
        var result = Derive(Unicode, true, true, Element(4, 1, TdsTypeCode.SqlInt));
        Assert.True(result.Succeeded);
        Assert.Equal(0, result.Type.Type.Xvt);
        Assert.Equal(ulong.MaxValue, result.Type.Type.Qword8);
        Assert.Equal(0, result.Type.CharacterFlag);
        Assert.Equal(0, result.Type.ConversionFlags);
    }

    [Theory]
    [InlineData(1, 2, 2)]
    [InlineData(2, 1, 1)]
    [InlineData(4, 2, 1)]
    public void TheHigherLabelWins(byte first, byte second, int winnerCollation)
    {
        var result = Derive(Unicode, true, true, Element(first, 1), Element(second, 2));
        Assert.Equal(winnerCollation, result.Type.Type.CollationWord);
        Assert.Equal(Math.Max(first, second), result.Type.CharacterFlag);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void EqualCollationsDoNotConflict(byte label)
    {
        var result = Derive(Unicode, true, true, Element(label, 5), Element(label, 5));
        Assert.True(result.Succeeded);
        Assert.Null(result.Deferred);
        Assert.Equal(label, result.Type.CharacterFlag);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void WeakConflictsAreDeferredForUnicodeResults(byte label)
    {
        var result = Derive(Unicode, false, true, Element(label, 5), Element(label, 6));
        Assert.True(result.Succeeded);
        Assert.Equal(new DeferredCollationConflict(6, 5, 9), result.Deferred);
        Assert.Equal(3, result.Type.CharacterFlag);
        Assert.Equal(-1, result.Type.Type.CollationWord);
    }

    [Theory]
    [InlineData(1, true, false, true, 468)]
    [InlineData(2, false, true, true, 468)]
    [InlineData(2, false, true, false, 0)]
    [InlineData(4, false, false, true, 468)]
    [InlineData(4, false, false, false, 0)]
    public void StrongOrRejectedConflictsFail(byte label, bool reject, bool narrow, bool raise, int error)
    {
        var result = Derive(narrow ? Narrow : Unicode, reject, raise, Element(label, 5), Element(label, 6));
        Assert.False(result.Succeeded);
        Assert.Equal(error, result.ErrorNumber);
        Assert.Equal(new DeferredCollationConflict(6, 5, 9), result.Deferred);
    }

    [Theory]
    [InlineData(true, false, true, false, 4191)]
    [InlineData(false, true, true, false, 4191)]
    [InlineData(false, true, false, false, 0)]
    [InlineData(false, false, true, true, 0)]
    public void NoCollationOperands(bool reject, bool narrow, bool raise, bool succeeded, int error)
    {
        var result = Derive(narrow ? Narrow : Unicode, reject, raise, Element(3, 5));
        Assert.Equal(succeeded, result.Succeeded);
        Assert.Equal(error, result.ErrorNumber);
        if (succeeded)
        {
            Assert.Null(result.Deferred);
            Assert.Equal(-1, result.Type.Type.CollationWord);
        }
        else
        {
            Assert.Equal(new DeferredCollationConflict(-1, -1, 9), result.Deferred);
        }
    }

    [Fact]
    public void AnUnknownLabelFailsWithoutAnError()
    {
        var result = Derive(Unicode, false, true, Element(5, 5));
        Assert.False(result.Succeeded);
        Assert.Equal(0, result.ErrorNumber);
    }

    [Fact]
    public void ALabelOfZeroOnACharacterOperandIsRefused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Derive(Unicode, false, true, Element(0, 5)));
}
