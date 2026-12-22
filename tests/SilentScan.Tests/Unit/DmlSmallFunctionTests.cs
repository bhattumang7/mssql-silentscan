using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class DmlSmallFunctionTests
{
    private sealed class Errors : IDisallowedOutputErrorSink
    {
        public DisallowedOutputError Last { get; private set; }

        public void ReportDisallowedOutput(DisallowedOutputError failure) => Last = failure;
    }

    private sealed class Negating : IArithmeticBuildEnvironment
    {
        public int Negated { get; private set; }

        public ulong AvailableStackBytes => 1_000_000;

        public void NegateConstant(BoundOperator constant) => Negated++;

        public void ReportError(int errorNumber)
        {
        }

        public string ComposeName(IReadOnlyList<string> parts) => string.Empty;

        public void InitializeRemoteReference(RemoteTableValueReference copy)
        {
        }

        public void ApplyRemoteColumnType(RemoteTableValueReference copy, RemoteTableValueReference source)
        {
        }

        public void SetDerivedTableName(RemoteTableValueReference copy, string name)
        {
        }

        public bool RemoteSourceNeedsExtraStep(RemoteTableValueReference source) => false;

        public void ApplyRemoteExtraStep(RemoteTableValueReference copy)
        {
        }
    }

    [Theory]
    [InlineData(0, 0, "deleted")]
    [InlineData(0, 1, "inserted")]
    [InlineData(1, 1, null)]
    public void DisallowedOutputNamesPseudoTable(byte nameOnly, byte inserted, string? pseudo)
    {
        var errors = new Errors();
        new DisallowedOutputReference { MajorNumber = 1, MinorNumber = 2, Name = "n", NameOnlyByte = nameOnly, InsertedByte = inserted }.Raise(9, errors);
        Assert.Equal(new DisallowedOutputError(102, 16, 1, 9, pseudo, "n"), errors.Last);
    }

    [Theory]
    [InlineData(5, 0x62, 1)]
    [InlineData(5, 0x63, 0)]
    [InlineData(1, 0x62, 0)]
    public void OnlyMinusOfConstantNegates(int operation, int classNo, int negations)
    {
        var environment = new Negating();
        var result = ArithmeticGeneration.Build(new object(), operation, 0, DmlFixtures.Node(classNo), null, 3, environment);
        Assert.Equal(negations, environment.Negated);
        Assert.Equal(negations == 0 ? 0x57 : classNo, result.Operator.ClassNo);
    }

    [Theory]
    [InlineData(0, 3u)]
    [InlineData(-1, 3u)]
    [InlineData(8, 8u)]
    public void ArithmeticLineNumber(int line, uint expected) =>
        Assert.Equal(expected, ArithmeticGeneration.Build(new object(), 0, line, null, null, 3, new Negating()).Operator.LineNumber);

    [Fact]
    public void ArithmeticChildren()
    {
        var left = DmlFixtures.Node(1);
        var right = DmlFixtures.Node(1);
        Assert.Single(ArithmeticGeneration.Build(new object(), 5, 0, left, null, 0, new Negating()).Children);
        var binary = ArithmeticGeneration.Build(new object(), 0, 0, left, right, 0, new Negating());
        Assert.Equal([left, right], binary.Children);
        Assert.Equal(1, binary.Operator.State);
    }

    [Fact]
    public void ArithmeticCopyKeepsOperationAndMark()
    {
        var source = new ArithmeticOperator(new object(), 3, BoundOperator.EmptyType, 4) { CompoundAssignmentMark = 1, SuppressByte = 1 };
        var copy = (ArithmeticOperator)source.Copy(new object(), null, new Negating());
        Assert.Equal(3, copy.Operation);
        Assert.Equal(1, copy.CompoundAssignmentMark);
        Assert.Equal(4u, copy.LineNumber);
        Assert.Equal(0, copy.SuppressByte);
    }

    [Theory]
    [InlineData(1, 120, 0u, null, 100, 120)]
    [InlineData(0, 120, 0x4000u, 130, 100, 170)]
    [InlineData(0, 120, 0u, 130, 100, 130)]
    [InlineData(0, 120, 0u, 0, 100, 100)]
    [InlineData(0, 120, 0u, null, 100, 100)]
    public void CompatibilityLevelPrecedence(byte fixedByte, int fixedLevel, uint flags, int? objectLevel, int session, int expected) =>
        Assert.Equal(expected, CompatibilityLevelSource.Current(new CompatibilityContext(fixedByte, fixedLevel, flags, objectLevel, session)));

    private static TypeInfo Vector(ushort length, byte baseType) => new(TdsTypeCode.VarBinary, 0, length, 0, baseType, 0);

    [Theory]
    [InlineData(20, 0, 3)]
    [InlineData(20, 1, 6)]
    [InlineData(5, 0, 0)]
    [InlineData(2, 1, -3)]
    [InlineData(0xffff, 0, 2023)]
    public void VectorCapacity(ushort length, byte baseType, int expected) =>
        Assert.Equal(expected, VectorDimensions.Capacity(Vector(length, baseType)));

    [Fact]
    public void UnknownVectorInputsThrow()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VectorDimensions.Capacity(Vector(20, 2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => VectorDimensions.Capacity(new TypeInfo(0x02, 0, 20, 0, 0, 0)));
    }

    [Theory]
    [InlineData(TdsTypeCode.VarChar, 0x34000409, 0x3400d008)]
    [InlineData(TdsTypeCode.VarChar, 0x00012409, 0x012409)]
    [InlineData(TdsTypeCode.NVarChar, 0x34000409, 0x000409)]
    [InlineData(TdsTypeCode.NChar, 0x34000409, 0x000409)]
    [InlineData(TdsTypeCode.NText, 0x34000409, 0x000409)]
    public void WindowsCollation(byte xvt, int word, int expected) =>
        Assert.Equal(expected, WindowsCollationId.Of(new TypeInfo(xvt, 0, 10, 0, 0, word)));

    [Fact]
    public void SortOrderOutsideTableThrows() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => WindowsCollationId.Of(new TypeInfo(TdsTypeCode.VarChar, 0, 10, 0, 0, unchecked((int)0xdc000000))));
}
