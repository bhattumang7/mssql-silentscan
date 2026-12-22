using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class OperatorTypeCallbacksTests
{
    private const byte Encrypted = 0x10;

    [Theory]
    [InlineData(2, true, true, false, 306)]
    [InlineData(5, true, true, false, 306)]
    [InlineData(5, true, false, false, 0)]
    [InlineData(2, false, true, true, 0)]
    [InlineData(5, false, true, true, 0)]
    [InlineData(1, true, true, true, 0)]
    [InlineData(0x25, true, true, true, 0)]
    public void LargeObjectComparisonRefusesEqualityUnderAnsiNulls(int kind, bool ansiNulls, bool raise, bool succeeded, int error)
    {
        var type = TypeInfoConstruction.Create(TdsTypeCode.Bit, false) with { Flags = Encrypted | 1 };
        var result = OperatorTypeCallbacks.LargeObjectComparison(kind, ansiNulls, raise, ref type);
        Assert.Equal(new OperatorCallbackResult(succeeded, error), result);
        Assert.Equal(succeeded ? (byte)1 : (byte)(Encrypted | 1), type.Flags);
    }

    [Fact]
    public void LargeObjectComparisonKeepsANullableResultNullable()
    {
        var type = TypeInfoConstruction.Create(TdsTypeCode.Bit, true) with { CollationWord = 7 };
        OperatorTypeCallbacks.LargeObjectComparison(1, false, false, ref type);
        Assert.Equal(TypeInfoConstruction.Create(TdsTypeCode.Bit, true), type);
    }

    [Theory]
    [InlineData(0x58, 0x11c, 1, true, true, 0)]
    [InlineData(0x58, 0x11d, 1, true, true, 305)]
    [InlineData(0x64, 0x11c, 1, true, true, 305)]
    [InlineData(0x64, 0, 0x42, true, true, 0)]
    [InlineData(0x64, 0, 0x25, false, true, 0)]
    [InlineData(0x64, 0, 2, false, false, 0)]
    public void XmlComparisonAcceptsOnlyNullTests(int operatorClass, int intrinsic, int kind, bool raise, bool succeeded, int error) =>
        Assert.Equal(new OperatorCallbackResult(succeeded, error), OperatorTypeCallbacks.XmlComparison(operatorClass, intrinsic, kind, raise));

    [Theory]
    [InlineData(0x42, true, true, 0)]
    [InlineData(0x25, false, true, 0)]
    [InlineData(2, true, true, 13636)]
    [InlineData(2, false, false, 0)]
    public void JsonComparisonAcceptsOnlyNullTests(int kind, bool raise, bool succeeded, int error) =>
        Assert.Equal(new OperatorCallbackResult(succeeded, error), OperatorTypeCallbacks.JsonComparison(kind, raise));

    private static AlgTypeInfo Numeric(byte xvt, byte precision, byte scale, byte flags = 0) =>
        new(TypeInfoConstruction.CreateWithPrecision(xvt, true, precision, scale), flags, 0);

    [Theory]
    [InlineData(10, 2, 8, 4, 12, 4)]
    [InlineData(8, 4, 10, 2, 12, 4)]
    [InlineData(38, 0, 38, 10, 38, 0)]
    [InlineData(30, 0, 30, 10, 38, 8)]
    public void NumericComparisonWidensTheNonNumericChild(byte p1, byte s1, byte p2, byte s2, byte precision, byte scale)
    {
        AlgTypeInfo[] operands = [Numeric(TdsTypeCode.Numeric, p1, s1), Numeric(TdsTypeCode.Numeric, p2, s2)];
        var other = TypeInfoConstruction.Init(TdsTypeCode.SqlInt);
        OperatorTypeCallbacks.NumericComparison(operands, other, other);
        foreach (var operand in operands)
        {
            Assert.Equal((precision, scale, (byte)2), (operand.Type.Precision, operand.Type.Scale, operand.ConversionFlags));
        }
    }

    [Fact]
    public void NumericComparisonLeavesNumericChildrenAlone()
    {
        AlgTypeInfo[] operands = [Numeric(TdsTypeCode.Numeric, 10, 2), Numeric(TdsTypeCode.SqlDecimal, 8, 4)];
        var before = operands.ToArray();
        OperatorTypeCallbacks.NumericComparison(operands, operands[0].Type, operands[1].Type);
        Assert.Equal(before, operands);
    }

    [Fact]
    public void NumericComparisonFirstBorrowsPrecisionForDefaultedElements()
    {
        AlgTypeInfo[] operands = [Numeric(TdsTypeCode.Numeric, 18, 0, 1), Numeric(TdsTypeCode.Numeric, 7, 3)];
        OperatorTypeCallbacks.NumericComparison(operands, operands[0].Type, operands[1].Type);
        Assert.Equal((7, 3, 3), (operands[0].Type.Precision, operands[0].Type.Scale, operands[0].ConversionFlags));
        operands = [Numeric(TdsTypeCode.Numeric, 7, 3), Numeric(TdsTypeCode.Numeric, 18, 0, 1)];
        OperatorTypeCallbacks.NumericComparison(operands, operands[0].Type, operands[1].Type);
        Assert.Equal((7, 3), (operands[1].Type.Precision, operands[1].Type.Scale));
    }

    [Fact]
    public void SettingPrecisionKeepsTheNotNullBitAndRefusesZero()
    {
        var element = new AlgTypeInfo(TypeInfoConstruction.Create(TdsTypeCode.Numeric, false), 0, 0);
        Assert.Equal(1, OperatorTypeCallbacks.SetNumericPrecisionAndScale(element, 20, 1).Type.Flags);
        Assert.Throws<ArgumentOutOfRangeException>(() => OperatorTypeCallbacks.SetNumericPrecisionAndScale(element, 0, 0));
    }

    [Theory]
    [InlineData(TdsTypeCode.TinyInt, ScalarClassNo.Constant, false, TdsTypeCode.VarChar, true)]
    [InlineData(TdsTypeCode.SmallInt, ScalarClassNo.Identifier, true, TdsTypeCode.NChar, true)]
    [InlineData(TdsTypeCode.SmallInt, ScalarClassNo.Identifier, false, TdsTypeCode.NChar, false)]
    [InlineData(TdsTypeCode.SmallInt, ScalarClassNo.Constant, false, TdsTypeCode.VarBinary, true)]
    [InlineData(TdsTypeCode.SmallInt, ScalarClassNo.Constant, false, TdsTypeCode.SqlInt, false)]
    public void SmallIntegerComparisonWidensConstantsAndVariables(byte small, int operatorClass, bool variable, byte other, bool expected)
    {
        var first = new RuleOperand(TypeInfoConstruction.Init(small), 0, operatorClass, variable);
        var second = new RuleOperand(TypeInfoConstruction.Init(other), 0, 0x57);
        Assert.Equal(expected, OperatorTypeCallbacks.SmallIntegerComparisonWidens(first, second));
        Assert.Equal(expected, OperatorTypeCallbacks.SmallIntegerComparisonWidens(second, first));
    }

    private static TypeInfo Text(byte xvt, ushort length) => new(xvt, 0, length, 0, 0, 0);

    [Theory]
    [InlineData(0xffff, 100, 2, TdsTypeCode.VarChar, 5000, TdsTypeCode.NVarChar, 0xffff)]
    [InlineData(100, 100, 2, TdsTypeCode.VarChar, 5000, TdsTypeCode.NVarChar, 100)]
    [InlineData(0xffff, 0xffff, 2, TdsTypeCode.VarChar, 5000, TdsTypeCode.NVarChar, 0xffff)]
    [InlineData(0xffff, 100, 0, TdsTypeCode.VarChar, 5000, TdsTypeCode.NVarChar, 100)]
    [InlineData(0xffff, 100, 2, TdsTypeCode.NVarChar, 5000, TdsTypeCode.NVarChar, 100)]
    [InlineData(0xffff, 100, 2, TdsTypeCode.VarChar, 5000, TdsTypeCode.VarChar, 100)]
    [InlineData(0xffff, 100, 2, TdsTypeCode.VarChar, 4000, TdsTypeCode.NVarChar, 100)]
    [InlineData(0xffff, 100, 2, TdsTypeCode.VarChar, 4001, TdsTypeCode.NVarChar, 0xffff)]
    public void UnicodeStringComparisonMakesTheConvertedSideUnlimited(int largeLength, int convertedLength, byte flags, byte otherType, int otherLength, byte convertedType, int expected)
    {
        var large = new AlgTypeInfo(Text(TdsTypeCode.NVarChar, (ushort)largeLength), 0, 0);
        var converted = new AlgTypeInfo(Text(convertedType, (ushort)convertedLength), flags, 0);
        var result = OperatorTypeCallbacks.WidenToUnlimited(large, converted, Text(otherType, (ushort)otherLength));
        Assert.Equal(expected, result.Type.Length);
    }

    [Fact]
    public void UnicodeStringComparisonChecksBothSidesInOrder()
    {
        AlgTypeInfo[] operands = [new(Text(TdsTypeCode.NVarChar, 0xffff), 0, 0), new(Text(TdsTypeCode.NVarChar, 100), 2, 0)];
        OperatorTypeCallbacks.UnicodeStringComparison(operands, operands[0].Type, Text(TdsTypeCode.VarChar, 8000));
        Assert.Equal(0xffff, operands[1].Type.Length);
        Assert.Equal(0xffff, operands[0].Type.Length);
    }
}
