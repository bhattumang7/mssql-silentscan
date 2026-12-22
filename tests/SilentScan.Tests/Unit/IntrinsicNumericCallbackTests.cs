using SilentScan.Core.Optimizer.Ir;
using static SilentScan.Tests.Unit.IntrinsicCallbackFixture;

namespace SilentScan.Tests.Unit;

public sealed class IntrinsicNumericCallbackTests
{
    [Theory]
    [InlineData(10, 2, 12, 4, 13, 4)]
    [InlineData(12, 4, 10, 2, 13, 4)]
    [InlineData(38, 10, 38, 2, 38, 2)]
    public void AdditionShape(byte p1, byte s1, byte p2, byte s2, byte precision, byte scale) =>
        Assert.Equal((precision, scale), NumericResultShape.Add(p1, s1, p2, s2));

    [Theory]
    [InlineData(10, 2, 12, 4, 23, 6)]
    [InlineData(5, 1, 5, 1, 11, 2)]
    [InlineData(38, 10, 38, 10, 38, 6)]
    [InlineData(20, 2, 20, 2, 38, 4)]
    [InlineData(38, 30, 38, 30, 38, 21)]
    public void MultiplicationShape(byte p1, byte s1, byte p2, byte s2, byte precision, byte scale) =>
        Assert.Equal((precision, scale), NumericResultShape.Multiply(p1, s1, p2, s2));

    [Theory]
    [InlineData(10, 2, 5, 0, 16, 8)]
    [InlineData(1, 0, 3, 0, 7, 6)]
    [InlineData(38, 10, 38, 10, 38, 6)]
    [InlineData(12, 3, 19, 0, 32, 23)]
    public void DivisionShape(byte p1, byte s1, byte p2, byte s2, byte precision, byte scale) =>
        Assert.Equal((precision, scale), NumericResultShape.Divide(p1, s1, p2, s2));

    [Theory]
    [InlineData(10, 2, 12, 4, 12, 4)]
    [InlineData(12, 4, 10, 2, 12, 4)]
    [InlineData(20, 2, 6, 1, 7, 2)]
    public void ModuloShape(byte p1, byte s1, byte p2, byte s2, byte precision, byte scale) =>
        Assert.Equal((precision, scale), NumericResultShape.Modulo(p1, s1, p2, s2));

    [Theory]
    [InlineData(IntrinsicCallbackKind.NumericAddSubtract, 13)]
    [InlineData(IntrinsicCallbackKind.NumericMultiply, 23)]
    [InlineData(IntrinsicCallbackKind.NumericDivide, 27)]
    [InlineData(IntrinsicCallbackKind.NumericModulo, 12)]
    public void BinaryNumericCallbacksUseTheirShape(IntrinsicCallbackKind kind, byte precision)
    {
        var state = State(T(TdsTypeCode.SqlDecimal, flags: 1), Decimal(10, 2), Decimal(12, 4));
        Run(kind, state);
        Assert.Equal((precision, (byte)1), (state.ResultType.Precision, state.ResultType.Flags));
    }

    [Fact]
    public void ADefaultedOperandTakesTheOtherShape()
    {
        var state = State(T(TdsTypeCode.SqlDecimal), Decimal(18, 0), Decimal(12, 4));
        state.Operands[0] = state.Operands[0] with { ConversionFlags = 1 };
        Run(IntrinsicCallbackKind.NumericAddSubtract, state);
        Assert.Equal(((byte)12, (byte)4), (state.Operands[0].Type.Precision, state.Operands[0].Type.Scale));
    }

    [Fact]
    public void UnaryAndMaximumShapes()
    {
        var unary = State(T(TdsTypeCode.SqlDecimal), Decimal(12, 4));
        Run(IntrinsicCallbackKind.NumericUnary, unary);
        Assert.Equal(((byte)12, (byte)4), (unary.ResultType.Precision, unary.ResultType.Scale));
        var numeric = State(T(TdsTypeCode.SqlDecimal, flags: 1), Int());
        Run(IntrinsicCallbackKind.NumericMaximumScaleZero, numeric);
        Assert.Equal((TdsTypeCode.Numeric, (byte)38, (byte)1), (numeric.ResultType.Xvt, numeric.ResultType.Precision, numeric.ResultType.Flags));
        var kept = State(T(TdsTypeCode.SqlDecimal), Int());
        Run(IntrinsicCallbackKind.NumericMaximumScaleZeroKeepType, kept);
        Assert.Equal(TdsTypeCode.SqlDecimal, kept.ResultType.Xvt);
    }

    [Theory]
    [InlineData(0x96, 10, 2, 38, 18)]
    [InlineData(0x11e, 30, 20, 38, 20)]
    [InlineData(0xbd, 10, 2, 10, 0)]
    [InlineData(0x13d, 10, 2, 10, 0)]
    [InlineData(0xf1, 10, 2, 10, 2)]
    [InlineData(0xf1, 10, 10, 11, 10)]
    [InlineData(0xf1, 38, 2, 38, 2)]
    [InlineData(0xf1, 38, 38, 38, 37)]
    [InlineData(1, 10, 2, 10, 2)]
    public void NumericFunctionsAdjustByIdentifier(int intrinsic, byte p, byte s, byte precision, byte scale)
    {
        var state = State(T(TdsTypeCode.SqlDecimal, flags: 1), [Argument(Decimal(p, s))], [Decimal(p, s)], true, intrinsic);
        Run(IntrinsicCallbackKind.NumericFunction, state);
        Assert.Equal((precision, scale), (state.ResultType.Precision, state.ResultType.Scale));
    }

    [Fact]
    public void FullScaleRoundingDependsOnConversionSemantics()
    {
        var old = State(T(TdsTypeCode.SqlDecimal, flags: 1), [Argument(Decimal(38, 38))], [Decimal(38, 38)], true, 0xf1);
        Run(IntrinsicCallbackKind.NumericFunction, old);
        Assert.Equal(((byte)37, (byte)0), (old.Operands[0].Type.Scale, old.ResultType.Flags));
        var correct = State(T(TdsTypeCode.SqlDecimal, flags: 1), [Argument(Decimal(38, 38))], [Decimal(38, 38)], true, 0xf1);
        Run(IntrinsicCallbackKind.NumericFunction, correct, new RuleSettings { UsesCorrectConversionSemantics = true });
        Assert.Equal(((byte)38, (byte)1), (correct.Operands[0].Type.Scale, correct.ResultType.Flags));
        var converted = State(T(TdsTypeCode.SqlDecimal), [Argument(Int())], [Int()], true, 0x191);
        Run(IntrinsicCallbackKind.NumericFunction, converted);
        Assert.Equal((TdsTypeCode.SqlFloat, (byte)38), (converted.Operands[0].Type.Xvt, converted.ResultType.Precision));
    }

    [Fact]
    public void BigIntegerOnlyForUnlimitedInput()
    {
        var unlimited = State(Int(1), Max());
        Run(IntrinsicCallbackKind.BigIntForLargeObjectLength, unlimited);
        Assert.Equal((TdsTypeCode.BigInt, (byte)1), (unlimited.ResultType.Xvt, unlimited.ResultType.Flags));
        var limited = State(Int(), Varchar(10));
        Run(IntrinsicCallbackKind.BigIntForLargeObjectLength, limited);
        Assert.Equal(TdsTypeCode.SqlInt, limited.ResultType.Xvt);
    }

    [Fact]
    public void ParsedNumericTakesItsShapeFromConstants()
    {
        var state = State(
            T(TdsTypeCode.SqlDecimal),
            [Argument(Max(TdsTypeCode.NVarChar)), Argument(Nvarchar(10)), Argument(Int()), Constant(Int(), 12), Constant(Int(), 3)],
            [Max(TdsTypeCode.NVarChar), Nvarchar(10), Int(), Int(), Int()]);
        Run(IntrinsicCallbackKind.ParseNumericTarget, state);
        Assert.Equal(((byte)12, (byte)3, (ushort)0x1f40), (state.ResultType.Precision, state.ResultType.Scale, state.Operands[0].Type.Length));
    }
}
