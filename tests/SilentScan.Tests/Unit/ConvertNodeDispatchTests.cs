using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ConvertNodeDispatchTests
{
    private static BoundExpression Node(byte target, int childClass, byte childType) =>
        new(new FakeConvert(new TypeInfo { Xvt = target }), new BoundExpression(new FakeOperator(childClass, new TypeInfo { Xvt = childType })));

    private static List<string> Run(FakeConvertEnvironment environment, byte target, int childClass, byte childType, bool errors = false)
    {
        var query = new QueryBindState { StatementErrors = new StatementErrorState { Failed = errors } };
        ConvertNodeDispatch.Transform(Node(target, childClass, childType), query, 0, environment);
        return environment.Calls;
    }

    [Fact]
    public void AStatementWithErrorsIsLeftAlone() =>
        Assert.Empty(Run(new FakeConvertEnvironment(), TdsTypeCode.Xml, ScalarClassNo.Identifier, TdsTypeCode.VarChar, true));

    [Fact]
    public void APlainTargetOverAPlainChildTakesThePlainPath() =>
        Assert.Equal(["plain"], Run(new FakeConvertEnvironment(), TdsTypeCode.SqlInt, ScalarClassNo.Identifier, TdsTypeCode.VarChar));

    [Fact]
    public void AnXmlTargetTakesTheXmlPathUnlessAUserTypeIsInvolved()
    {
        Assert.DoesNotContain("plain", Run(new FakeConvertEnvironment(), TdsTypeCode.Xml, ScalarClassNo.Identifier, TdsTypeCode.VarChar));
        Assert.Equal(["plain"], Run(new FakeConvertEnvironment(), TdsTypeCode.Xml, ScalarClassNo.Identifier, TdsTypeCode.UserDefined));
    }

    [Fact]
    public void AnXmlChildTakesTheXmlPath()
    {
        Assert.DoesNotContain("plain", Run(new FakeConvertEnvironment(), TdsTypeCode.SqlInt, BoundClassCode.Xml, TdsTypeCode.Xml));
        Assert.Equal(["plain"], Run(new FakeConvertEnvironment(), TdsTypeCode.UserDefined, BoundClassCode.Xml, TdsTypeCode.Xml));
    }

    [Fact]
    public void AFinalizedChildThatStopsBeingXmlFallsBackToTheTargetType()
    {
        var environment = new FakeConvertEnvironment { SourceKind = 2, FinalizedClass = ScalarClassNo.Identifier };
        Assert.Equal(["finalize", "plain"], Run(environment, TdsTypeCode.SqlInt, BoundClassCode.Xml, TdsTypeCode.Xml));
    }

    [Fact]
    public void AFinalizedChildThatStaysXmlTakesTheXmlPath()
    {
        var environment = new FakeConvertEnvironment { SourceKind = 2 };
        Assert.DoesNotContain("plain", Run(environment, TdsTypeCode.SqlInt, BoundClassCode.Xml, TdsTypeCode.Xml));
        Assert.Contains("finalize", environment.Calls);
    }

    [Theory]
    [InlineData(0, 0x77, false, true)]
    [InlineData(0x10a, 0x77, false, true)]
    [InlineData(0x10b, 0x77, false, false)]
    [InlineData(0x10c, 0x77, false, false)]
    [InlineData(0x10d, 0x77, false, true)]
    [InlineData(0, 0x63, false, false)]
    [InlineData(0, 0x77, true, false)]
    public void FinalizationDependsOnErrorsClassAndMode(int mode, int classCode, bool errors, bool finalizes)
    {
        var environment = new FakeConvertEnvironment();
        var query = new QueryBindState { StatementErrors = new StatementErrorState { LinkedFailed = errors } };
        XmlScalarFinalization.Finalize(new BoundExpression(new FakeOperator(classCode)), query, mode, environment);
        Assert.Equal(finalizes, environment.Calls.Contains("finalize"));
    }

    [Fact]
    public void IgnoredErrorsDoNotCount()
    {
        var query = new QueryBindState { IgnoresStatementErrors = true, StatementErrors = new StatementErrorState { Failed = true } };
        Assert.False(query.HasErrors);
    }
}
