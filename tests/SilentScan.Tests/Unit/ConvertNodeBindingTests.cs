using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ConvertNodeBindingTests
{
    private static readonly TypeInfo Text = new(TdsTypeCode.VarChar, 2, 10, 0, 0, 1033);

    private static BoundExpression Leaf() => new(new FakeOperator(ScalarClassNo.Identifier));

    private static ConvertOperator Generate(FakeConvertEnvironment environment, TypeInfo target, uint flags = 0x10, ValueReference? column = null) =>
        (ConvertOperator)ConvertNodeBinding.Generate(new ConvertRequest(Fake.Arena, target, Leaf(), 3, flags, 9, column ?? Column()), environment).Operator;

    private static FakeColumnValue Column(bool source = true, bool describes = true) =>
        new() { Source = source ? new ColumnSourceId(4, 5) : null, Describes = describes };

    [Fact]
    public void FlagBitsAreSplitIntoOptions()
    {
        var convert = Generate(new FakeConvertEnvironment(), Text, 0x3f);
        Assert.True(convert is { Option41: true, RecordsColumnSource: true, Option43: true, Option44: true, Option45: true, Option46: true });
        var none = Generate(new FakeConvertEnvironment(), Text, 0);
        Assert.True(none is { Option41: false, RecordsColumnSource: false, Option43: false, Option44: false, Option45: false, Option46: false });
        Assert.Equal(3, none.Coercibility);
        Assert.Equal(9, none.Style);
        Assert.Equal(-1, none.SourceColumnId);
    }

    [Fact]
    public void AMatchingColumnTypeIsMarked()
    {
        var convert = Generate(new FakeConvertEnvironment { ColumnType = Text }, Text);
        Assert.True(convert.KeepsColumnType);
        Assert.Equal((4, 5, 7), (convert.SourceDatabaseId, convert.SourceObjectId, convert.SourceColumnId));
    }

    [Fact]
    public void WithoutAColumnSourceNothingIsRecorded()
    {
        foreach (var value in new ValueReference[] { Column(source: false), new VariableValueReference("v", 0) })
        {
            var convert = Generate(new FakeConvertEnvironment { ColumnType = Text }, Text, column: value);
            Assert.Equal(-1, convert.SourceColumnId);
            Assert.False(convert.KeepsColumnType);
        }
    }

    [Fact]
    public void AValueThatDescribesNoColumnOnlyRecordsTheIds()
    {
        var convert = Generate(new FakeConvertEnvironment { ColumnType = Text }, Text, column: Column(describes: false));
        Assert.Equal(7, convert.SourceColumnId);
        Assert.False(convert.KeepsColumnType);
    }

    [Fact]
    public void TheMarkNeedsAStringTargetThatIsNotEncryptedAFoundColumnAndAnEqualType()
    {
        var number = new TypeInfo(TdsTypeCode.SqlInt, 0, 4, 0, 0, 0);
        Assert.False(Generate(new FakeConvertEnvironment { ColumnType = number }, number).KeepsColumnType);
        var encrypted = Text with { Flags = 0x12 };
        Assert.False(Generate(new FakeConvertEnvironment { ColumnType = encrypted }, encrypted).KeepsColumnType);
        Assert.False(Generate(new FakeConvertEnvironment { ColumnType = Text, ColumnExists = false }, Text).KeepsColumnType);
        Assert.False(Generate(new FakeConvertEnvironment { ColumnType = Text with { Length = 11 } }, Text).KeepsColumnType);
    }

    [Fact]
    public void TheConvertCarriesTheCurrentLine()
    {
        var environment = new FakeConvertEnvironment { LineContext = new LineNumberContext(true, 1, 2, 2, 12) };
        Assert.Equal(12u, Generate(environment, Text).LineNumber);
    }
}
