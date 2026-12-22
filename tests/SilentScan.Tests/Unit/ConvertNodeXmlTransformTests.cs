using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ConvertNodeXmlTransformTests
{
    private static readonly TypeInfo Xml = new(TdsTypeCode.Xml, 0, 0, 0, 0, 0);

    private static readonly TypeInfo Schema = new(TdsTypeCode.Xml, 0, 5, 0, 0, 0) { Word2 = 3, Qword8 = 9 };

    private static BoundExpression Node(TypeInfo target, int childClass, TypeInfo childType) =>
        new(new FakeConvert(target), new BoundExpression(new FakeOperator(childClass, childType)));

    [Fact]
    public void AnEqualXmlChildIsReturnedAsItIs()
    {
        var node = Node(Xml, BoundClassCode.Xml, Xml);
        Assert.Same(node.Children[0]!, ConvertNodeXmlTransform.Transform(node, new QueryBindState(), new FakeConvertEnvironment()));
    }

    [Fact]
    public void AnEqualNonXmlChildIsWrapped()
    {
        var environment = new FakeConvertEnvironment();
        var node = Node(Xml, ScalarClassNo.Identifier, Xml);
        Assert.Same(node.Children[0]!, ConvertNodeXmlTransform.Transform(node, new QueryBindState(), environment).Children[0]);
        Assert.Equal(["wrap"], environment.Calls);
    }

    [Fact]
    public void ADifferentNonXmlChildIsFoldedThenWrapped()
    {
        var environment = new FakeConvertEnvironment { ExternalEvaluation = false };
        var query = new QueryBindState();
        var node = Node(Schema, ScalarClassNo.Identifier, new TypeInfo { Xvt = TdsTypeCode.VarChar });
        var result = ConvertNodeXmlTransform.Transform(node, query, environment);
        Assert.Same(node, result.Children[0]!);
        Assert.Equal(XmlSchemaUsage.CollectionUsedBit, query.UsageFlags);
        Assert.Single(environment.Schemas);
    }

    [Theory]
    [InlineData(TdsTypeCode.VarChar, false)]
    [InlineData(TdsTypeCode.NVarChar, false)]
    [InlineData(TdsTypeCode.VarBinary, false)]
    [InlineData(TdsTypeCode.Binary, false)]
    [InlineData(TdsTypeCode.SqlChar, false)]
    [InlineData(TdsTypeCode.NChar, false)]
    [InlineData(TdsTypeCode.SqlInt, true)]
    public void AnXmlChildIsFinalizedAndWrappedOnlyForOtherTargets(byte target, bool wraps)
    {
        var environment = new FakeConvertEnvironment();
        var node = Node(new TypeInfo { Xvt = target }, BoundClassCode.Xml, Xml);
        var result = ConvertNodeXmlTransform.Transform(node, new QueryBindState(), environment);
        Assert.Contains("finalize", environment.Calls);
        Assert.Equal(wraps, !ReferenceEquals(node, result));
    }

    [Fact]
    public void SchemaUsageIsRecordedOnceAndOnlyForCollections()
    {
        var environment = new FakeConvertEnvironment();
        var query = new QueryBindState();
        XmlSchemaUsage.Add(query, Xml, 0, null, 0, false, environment);
        Assert.Equal(0, query.UsageFlags);
        Assert.Empty(environment.Schemas);

        XmlSchemaUsage.Add(query, Schema, 1, null, 2, false, environment);
        Assert.Equal(new XmlSchemaEntry(new XmlSchemaKey(9, 3, 5), 1, null, 2, false), environment.Schemas[0]);

        environment.KnownSchema = true;
        XmlSchemaUsage.Add(query, Schema, 1, null, 2, false, environment);
        Assert.Single(environment.Schemas);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void EitherTheCallerOrTheOptionTypesTheSchema(bool typed, bool option)
    {
        var environment = new FakeConvertEnvironment { OptionTypesXmlSchemas = option };
        XmlSchemaUsage.Add(new QueryBindState(), Schema, 0, null, 0, typed, environment);
        Assert.True(environment.Schemas[0].Typed);
    }
}
