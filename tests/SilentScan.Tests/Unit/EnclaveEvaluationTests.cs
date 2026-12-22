using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class EnclaveEvaluationTests
{
    private static TypeInfo Encrypted(byte kind = 2, bool enclave = true, ushort key = 1, byte flags = 0x10, byte xvt = TdsTypeCode.SqlInt) =>
        new(xvt, flags, 4, 0, 0, 0)
        {
            EncryptionByte1A = (byte)((kind << 4) | (enclave ? 0x80 : 0)),
            EncryptionWord18 = key,
        };

    private static readonly TypeInfo Plain = new(TdsTypeCode.SqlInt, 0, 4, 0, 0, 0);

    private static readonly TypeInfo Marked = new(TdsTypeCode.SqlInt, 0x40, 4, 0, 0, 0);

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Pair(TypeInfo first, TypeInfo second, bool allowMarked, bool ignore, bool expected) =>
        Assert.Equal(expected, EnclaveEvaluation.RequiredForPair(first, second, allowMarked, ignore));

    public static TheoryData<TypeInfo, TypeInfo, bool, bool, bool> Pairs() => new()
    {
        { Encrypted(), Encrypted(), false, false, true },
        { Plain, Encrypted(), false, false, false },
        { Encrypted(), Plain, false, false, false },
        { Encrypted(xvt: TdsTypeCode.UserDefined), Encrypted(), false, false, false },
        { Encrypted(), Encrypted(xvt: TdsTypeCode.UserDefined), false, false, false },
        { Encrypted(1), Encrypted(), false, false, false },
        { Encrypted(), Encrypted(1), false, false, false },
        { Encrypted(enclave: false), Encrypted(), false, false, false },
        { Encrypted(), Encrypted(enclave: false), false, false, false },
        { Encrypted(enclave: false), Encrypted(enclave: false), false, true, true },
        { Encrypted(key: 1), Encrypted(key: 2), false, false, false },
        { Marked, Encrypted(), false, false, false },
        { Encrypted(), Marked, false, false, false },
        { Marked, Marked, true, false, true },
        { Marked, Encrypted(), true, false, true },
        { Encrypted(), Marked, true, false, true },
        { Marked, Plain, true, false, false },
        { Plain, Marked, true, false, false },
        { Marked, Encrypted(1), true, false, false },
        { Marked, Encrypted(enclave: false), true, false, false },
        { Marked, Encrypted(enclave: false), true, true, true },
    };

    private static EnclaveExpression Expression(int operatorClass, int kind, int intrinsic, params TypeInfo[] types) =>
        new(operatorClass, kind, intrinsic, Plain, [.. types.Select(type => new EnclaveOperand(type, false))]);

    private static bool Required(EnclaveExpression expression, bool ignore = false, EnclaveOverride? replacement = null) =>
        EnclaveEvaluation.Required(expression, false, ignore, replacement, _ => 1252);

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(0x25)]
    [InlineData(0x42)]
    public void ANullConstantEndsTheseComparisons(int kind)
    {
        var encrypted = Encrypted();
        Assert.True(Required(Expression(0x64, kind, 0, encrypted, encrypted)));
        var first = Expression(0x64, kind, 0, encrypted, encrypted) with { Operands = [new(encrypted, true), new(encrypted, false)] };
        var second = first with { Operands = [new(encrypted, false), new(encrypted, true)] };
        Assert.False(Required(first));
        Assert.False(Required(second));
    }

    [Fact]
    public void OtherKindsIgnoreNullsAndOneKindNeverNeedsIt()
    {
        var encrypted = Encrypted();
        var withNull = Expression(0x64, 1, 0, encrypted, encrypted) with { Operands = [new(encrypted, true), new(encrypted, true)] };
        Assert.True(Required(withNull));
        Assert.False(Required(Expression(0x64, 0xc0, 0, encrypted, encrypted)));
    }

    [Fact]
    public void AnOverrideReplacesKindAndOperands()
    {
        var expression = Expression(0x57, 0, 0, Plain, Plain);
        Assert.True(Required(expression, false, new EnclaveOverride(1, Encrypted(), Encrypted())));
        Assert.False(Required(expression, false, new EnclaveOverride(0xc0, Encrypted(), Encrypted())));
    }

    [Fact]
    public void ConversionsOfEnclaveColumnsNeedIt()
    {
        var source = Encrypted() with { UnencryptedXvt = TdsTypeCode.SqlInt, EncryptionWord1C = 4 };
        Assert.True(Required(Expression(0x60, 0, 0, source) with { ResultType = Plain }));
        Assert.False(Required(Expression(0x60, 0, 0, Plain) with { ResultType = Plain }));
    }

    [Fact]
    public void TupleComparisonsStopAtTheFirstPair()
    {
        var encrypted = Encrypted();
        Assert.True(Required(Expression(0x70, 0, 0, Plain, Plain, encrypted, encrypted)));
        Assert.False(Required(Expression(0x70, 0, 0, Plain, Plain)));
    }

    [Theory]
    [InlineData(0x1a)]
    [InlineData(0x21)]
    [InlineData(0x2d)]
    public void SomeIntrinsicsLookAtTheFirstArgument(int intrinsic)
    {
        Assert.True(Required(Expression(0x58, 0, intrinsic, Encrypted(), Plain)));
        Assert.False(Required(Expression(0x58, 0, intrinsic, Encrypted(enclave: false), Plain)));
        Assert.True(Required(Expression(0x58, 0, intrinsic, Encrypted(enclave: false), Plain), true));
        Assert.False(Required(Expression(0x58, 0, intrinsic, Encrypted(1), Plain), true));
        Assert.False(Required(Expression(0x58, 0, intrinsic, Plain, Plain), true));
        Assert.False(Required(Expression(0x58, 0, intrinsic, Encrypted())));
    }

    [Fact]
    public void ThePairwiseIntrinsicAndOthers()
    {
        var encrypted = Encrypted();
        Assert.True(Required(Expression(0x58, 0, 0x1ad, encrypted, encrypted)));
        Assert.False(Required(Expression(0x58, 0, 0x1ad, encrypted, Plain)));
        Assert.False(Required(Expression(0x58, 0, 0x1b, encrypted, encrypted)));
        Assert.False(Required(Expression(0x58, 0, 0x2e, encrypted, encrypted)));
    }

    [Theory]
    [InlineData(0x57, 6, true)]
    [InlineData(0x57, 5, false)]
    [InlineData(0x62, 6, false)]
    public void ModuloNeedsItForAnEnclaveColumn(int operatorClass, int kind, bool expected)
    {
        Assert.Equal(expected, Required(Expression(operatorClass, kind, 0, Encrypted(), Plain)));
        Assert.False(Required(Expression(operatorClass, kind, 0, Encrypted(enclave: false), Plain)));
        Assert.False(Required(Expression(operatorClass, kind, 0, Encrypted(1), Plain)));
        Assert.False(Required(Expression(operatorClass, kind, 0, Plain, Plain)));
    }
}
