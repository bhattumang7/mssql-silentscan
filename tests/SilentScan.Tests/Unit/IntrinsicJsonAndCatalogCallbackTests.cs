using SilentScan.Core.Optimizer.Ir;
using static SilentScan.Tests.Unit.IntrinsicCallbackFixture;

namespace SilentScan.Tests.Unit;

public sealed class IntrinsicJsonAndCatalogCallbackTests
{
    private const int Utf8 = 0x40888;

    private static readonly TypeInfo Json = T(TdsTypeCode.Json, 0xffff);

    [Fact]
    public void IsJsonWidensALimitedDocument()
    {
        var state = State(Int(), Varchar(10));
        Run(IntrinsicCallbackKind.IsJson, state);
        Assert.Equal((ushort)0xffff, state.Operands[0].Type.Length);
    }

    [Fact]
    public void QueryOverAJsonDocumentTargetsUtf8()
    {
        var state = State(Nvarchar(2), Json, Nvarchar(20));
        Run(IntrinsicCallbackKind.JsonQuery, state);
        Assert.Equal(((ushort)0x1f40, Utf8, (byte)6), (state.Operands[1].Type.Length, state.Operands[1].Type.CollationWord, state.Operands[1].ConversionFlags));
        var already = State(Nvarchar(2), Json, Varchar(20, Utf8));
        Run(IntrinsicCallbackKind.JsonQuery, already);
        Assert.Equal((byte)0, already.Operands[1].ConversionFlags);
        var text = State(Nvarchar(2), Max(TdsTypeCode.NVarChar, 0x77), Max(TdsTypeCode.NVarChar));
        Run(IntrinsicCallbackKind.JsonQuery, text);
        Assert.Equal(((ushort)0xffff, 0x77, (byte)0x20), (text.ResultType.Length, text.ResultType.CollationWord, text.ResultType.Flags));
    }

    [Fact]
    public void ModifyWidensTheDocumentAndValue()
    {
        var json = State(Nvarchar(2), Json, Varchar(20), Varchar(5));
        Run(IntrinsicCallbackKind.JsonModify, json);
        Assert.Equal(((ushort)0xffff, Utf8), (json.Operands[2].Type.Length, json.Operands[2].Type.CollationWord));
        var text = State(Nvarchar(2), Nvarchar(10, 0x77), Max(TdsTypeCode.NVarChar), Int());
        Run(IntrinsicCallbackKind.JsonModify, text);
        Assert.Equal(((ushort)0xffff, (ushort)0xffff, 0x77, (byte)0x20), (text.Operands[0].Type.Length, text.ResultType.Length, text.ResultType.CollationWord, text.ResultType.Flags));
    }

    [Fact]
    public void PathExistsConvertsAnUnlimitedNarrowDocument()
    {
        var state = State(Int(), Max(), Varchar(9));
        Run(IntrinsicCallbackKind.JsonPathExists, state);
        Assert.Equal(TdsTypeCode.NVarChar, state.Operands[0].Type.Xvt);
        var json = State(Int(), Json, Varchar(9));
        Run(IntrinsicCallbackKind.JsonPathExists, json);
        Assert.Equal(Utf8, json.Operands[1].Type.CollationWord);
        var limited = State(Int(), Varchar(9), Varchar(9));
        Run(IntrinsicCallbackKind.JsonPathExists, limited);
        Assert.Equal(TdsTypeCode.VarChar, limited.Operands[0].Type.Xvt);
    }

    [Theory]
    [InlineData(TdsTypeCode.NVarChar, 0xffff, true, 1, false, 1)]
    [InlineData(TdsTypeCode.NVarChar, 100, true, 1, false, 0)]
    [InlineData(TdsTypeCode.NVarChar, 0xffff, true, 0, false, 0)]
    [InlineData(TdsTypeCode.VarChar, 5000, true, 1, true, 1)]
    [InlineData(TdsTypeCode.VarChar, 100, true, 1, true, 0)]
    [InlineData(TdsTypeCode.VarChar, 0xffff, true, 1, false, 1)]
    [InlineData(TdsTypeCode.VarChar, 0xffff, false, 1, true, 0)]
    public void ContainsRefusesAnOversizedPattern(byte xvt, int length, bool constant, int mode, bool switched, int errors)
    {
        var type = T(xvt, length);
        var pattern = constant ? Constant(type, bytes: length) : Argument(type);
        var state = State(Int(), [Argument(Json), pattern, Argument(Varchar(3)), Constant(Int(), mode)]);
        Run(IntrinsicCallbackKind.JsonContains, state, new RuleSettings { JsonContainsPatternToNationalEnabled = switched });
        Assert.Equal(errors, state.Errors.Count);
        Assert.Equal(Utf8, state.Operands[2].Type.CollationWord);
    }

    private static RuleDerivationFake Returning(byte code, int length, int scale, TypeInfo? document = null, bool raise = true)
    {
        var source = document ?? Json;
        var option = (code << 24) | ((length & 0xffff) << 8) | scale;
        return State(Nvarchar(8000), [Argument(source), Argument(Varchar(5)), Constant(Int(), option)], [source, Varchar(5), Int()], raise);
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, 0, 0xff, TdsTypeCode.SqlInt, 4, 10, 0)]
    [InlineData(TdsTypeCode.VarChar, 50, 0xff, TdsTypeCode.VarChar, 50, 0, 0)]
    [InlineData(TdsTypeCode.NVarChar, 50, 0xff, TdsTypeCode.NVarChar, 100, 0, 0)]
    [InlineData(TdsTypeCode.NVarChar, -1, 0xff, TdsTypeCode.NVarChar, 0xffff, 0, 0)]
    [InlineData(TdsTypeCode.SqlFloat, 24, 0xff, TdsTypeCode.Real, 4, 24, 0)]
    [InlineData(TdsTypeCode.SqlFloat, 0, 0xff, TdsTypeCode.SqlFloat, 8, 53, 0)]
    [InlineData(TdsTypeCode.SqlFloat, 25, 0xff, TdsTypeCode.SqlFloat, 8, 53, 0)]
    [InlineData(TdsTypeCode.DateTime2, 0, 3, TdsTypeCode.DateTime2, 7, 23, 3)]
    [InlineData(TdsTypeCode.DateTime2, 0, 0xff, TdsTypeCode.DateTime2, 8, 27, 7)]
    [InlineData(TdsTypeCode.SqlDecimal, 0, 0xff, TdsTypeCode.SqlDecimal, 9, 18, 0)]
    [InlineData(TdsTypeCode.SqlDecimal, 0, 2, TdsTypeCode.SqlDecimal, 9, 18, 2)]
    [InlineData(TdsTypeCode.SqlDecimal, 50, 0xff, TdsTypeCode.SqlDecimal, 17, 38, 0)]
    [InlineData(TdsTypeCode.SqlDecimal, 10, 2, TdsTypeCode.SqlDecimal, 9, 10, 2)]
    public void ReturningTypes(byte code, int length, int scale, byte xvt, int held, int precision, int resultScale)
    {
        var state = Returning(code, length, scale);
        Assert.True(Run(IntrinsicCallbackKind.JsonValue, state, new RuleSettings { JsonValueReturningEnabled = true }));
        Assert.Equal((xvt, (ushort)held, (byte)precision, (byte)resultScale), (state.ResultType.Xvt, state.ResultType.Length, state.ResultType.Precision, state.ResultType.Scale));
        Assert.Empty(state.Errors);
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, 4, 0xff)]
    [InlineData(TdsTypeCode.SqlInt, 0, 1)]
    [InlineData(TdsTypeCode.VarChar, 0, 0xff)]
    [InlineData(TdsTypeCode.SqlFloat, 10, 1)]
    [InlineData(TdsTypeCode.Time, 2, 0xff)]
    [InlineData(TdsTypeCode.Xml, 0, 0xff)]
    public void ReturningRefusals(byte code, int length, int scale)
    {
        var state = Returning(code, length, scale);
        Assert.False(Run(IntrinsicCallbackKind.JsonValue, state, new RuleSettings { JsonValueReturningEnabled = true }));
        Assert.Equal([102], Numbers(state));
    }

    [Fact]
    public void ReturningNeedsAJsonDocumentAndAValidLength()
    {
        var environment = new RuleSettings { JsonValueReturningEnabled = true };
        Assert.False(Run(IntrinsicCallbackKind.JsonValue, Returning(TdsTypeCode.SqlInt, 0, 0xff, Varchar(10)), environment));
        var oversized = Returning(TdsTypeCode.VarChar, 9000, 0xff);
        Run(IntrinsicCallbackKind.JsonValue, oversized, environment);
        Assert.Equal([131], Numbers(oversized));
        var wideFloat = Returning(TdsTypeCode.SqlFloat, 60, 0xff);
        Assert.True(Run(IntrinsicCallbackKind.JsonValue, wideFloat, environment));
        Assert.Equal([102], Numbers(wideFloat));
        Assert.False(Run(IntrinsicCallbackKind.JsonValue, Returning(TdsTypeCode.SqlFloat, 60, 0xff, raise: false), environment));
    }

    [Fact]
    public void ValueWithoutReturningSetsCollations()
    {
        var text = State(Nvarchar(8000), Max(TdsTypeCode.VarChar, 0x77), Max(TdsTypeCode.NVarChar));
        var values = new TypeInfo[] { text.Operands[0].Type, text.Operands[1].Type, Int() };
        var state = State(Nvarchar(8000), [Argument(values[0]), Argument(values[1]), Constant(Int())], values);
        Run(IntrinsicCallbackKind.JsonValue, state);
        Assert.Equal((0x77, TdsTypeCode.NVarChar, (ushort)0x1f40), (state.ResultType.CollationWord, state.Operands[0].Type.Xvt, state.Operands[1].Type.Length));
        var json = State(Nvarchar(8000), [Argument(Json), Argument(Varchar(4)), Constant(Int())], [Json, Varchar(4), Int()]);
        Run(IntrinsicCallbackKind.JsonValue, json);
        Assert.Equal(0x3400d009, json.ResultType.CollationWord);
    }

    [Fact]
    public void JsonAggregatesMarkTheResult()
    {
        var constructed = State(Nvarchar(2), Int());
        Run(IntrinsicCallbackKind.JsonConstructorAggregate, constructed);
        Assert.Equal(((ushort)0xffff, (byte)0x22), (constructed.ResultType.Length, constructed.ResultType.Flags));
        var feedback = State(Nvarchar(2), Int());
        Run(IntrinsicCallbackKind.FeedbackDataJson, feedback);
        Assert.Equal(((ushort)0xffff, (byte)0x20), (feedback.ResultType.Length, feedback.ResultType.Flags));
    }

    private static RuleDerivationFake Regex(params TypeInfo[] operands) => State(Varchar(1), operands);

    [Theory]
    [InlineData(IntrinsicCallbackKind.RegularExpressionCount, 1, 3)]
    [InlineData(IntrinsicCallbackKind.RegularExpressionPosition, 1, 5)]
    [InlineData(IntrinsicCallbackKind.RegularExpressionLike, 1, 2)]
    [InlineData(IntrinsicCallbackKind.RegularExpressionReplace, 1, 5)]
    [InlineData(IntrinsicCallbackKind.RegularExpressionSubstring, 1, 4)]
    public void RegularExpressionsRefuseUnlimitedPatternAndFlags(IntrinsicCallbackKind kind, int pattern, int flags)
    {
        foreach (var index in new[] { pattern, flags })
        {
            var operands = Enumerable.Repeat(Varchar(5), 6).ToArray();
            operands[index] = Max();
            var state = Regex(operands);
            Assert.True(Run(kind, state));
            Assert.Equal([8116], Numbers(state));
            Assert.False(Run(kind, State(Varchar(1), [.. operands.Select(Argument)], operands, false)));
        }

        Assert.True(Run(kind, Regex([.. Enumerable.Repeat(Varchar(5), 6)])));
    }

    [Theory]
    [InlineData(0x3400c008, false, 0x40888)]
    [InlineData(Latin, false, 0x41188)]
    [InlineData(Latin | 0x80, false, Latin | 0x80)]
    [InlineData(Latin | 0x80, true, Latin | 0x80)]
    public void AnUnlimitedSourceIsRetyped(int collation, bool rewrite, int expected)
    {
        var state = Regex(Max(TdsTypeCode.NVarChar, collation), Varchar(5), Varchar(1));
        var environment = new RuleSettings { RegexpUtf8CollationRewriteEnabled = rewrite };
        Run(IntrinsicCallbackKind.RegularExpressionLike, state, environment);
        var kept = (collation & 0x80) != 0 && !rewrite;
        Assert.Equal(kept ? TdsTypeCode.NVarChar : TdsTypeCode.VarChar, state.Operands[0].Type.Xvt);
        Assert.Equal(kept ? collation : expected, state.Operands[0].Type.CollationWord);
        Assert.Equal(state.Operands[0].Type.CollationWord, state.Operands[1].Type.CollationWord);
    }

    [Fact]
    public void ReplacementLengths()
    {
        var limited = Regex(Varchar(5), Varchar(5), Varchar(5), Int(), Int(), Varchar(1));
        Run(IntrinsicCallbackKind.RegularExpressionReplace, limited);
        Assert.Equal((ushort)8000, limited.ResultType.Length);
        var large = Regex(Varchar(5), Varchar(5), Max(), Int(), Int(), Varchar(1));
        Assert.True(Run(IntrinsicCallbackKind.RegularExpressionReplace, large));
        Assert.Equal([8116], Numbers(large));
        var allowed = Regex(Varchar(5), Varchar(5), Max(), Int(), Int(), Varchar(1));
        Run(IntrinsicCallbackKind.RegularExpressionReplace, allowed, new RuleSettings { RegexpMaxReplacementEnabled = true });
        Assert.Equal((ushort)0xffff, allowed.ResultType.Length);
        var operands = new[] { Varchar(5), Varchar(5), Max() };
        Assert.False(Run(IntrinsicCallbackKind.RegularExpressionReplace, State(Varchar(1), [.. operands.Select(Argument)], operands, false)));
        var sub = Regex(Varchar(7), Varchar(5), Int(), Int(), Varchar(1));
        Run(IntrinsicCallbackKind.RegularExpressionSubstring, sub);
        Assert.Equal((ushort)7, sub.ResultType.Length);
    }

    [Fact]
    public void NamesWithFixedCollations()
    {
        var xml = State(Nvarchar(2), Int());
        Run(IntrinsicCallbackKind.XmlQualifiedName, xml);
        Assert.Equal(((ushort)2000, 0x10008), (xml.ResultType.Length, xml.ResultType.CollationWord));
        var keyword = State(Nvarchar(2), Int());
        Run(IntrinsicCallbackKind.KeywordName, keyword);
        Assert.Equal(((ushort)0x100, 0x1008), (keyword.ResultType.Length, keyword.ResultType.CollationWord));
    }

    [Theory]
    [InlineData(1, false, false, true, true)]
    [InlineData(0, false, false, false, false)]
    [InlineData(0, true, false, false, true)]
    [InlineData(0, false, true, false, true)]
    [InlineData(0, true, false, true, false)]
    public void CatalogCollationApplies(int setting, bool forced, bool fabric, bool matches, bool applied)
    {
        var environment = new RuleSettings
        {
            CatalogCollationSetting = setting,
            CatalogCollationCompareForced = forced,
            IsFabricDatabase = fabric,
            DatabaseCollationMatchesServer = matches,
        };
        var state = State(Nvarchar(2), [Argument(Int())], [Int()], true, 0x55);
        Run(IntrinsicCallbackKind.SystemNameCatalogCollation, state, environment);
        Assert.Equal(applied ? (byte)2 : (byte)0, state.ResultCoercibility);
        Assert.Equal(applied ? 0x1111 : Latin, state.ResultType.CollationWord);
        Assert.Equal(0x55, environment.CatalogCollationBuiltin);
    }

    [Fact]
    public void GraphIdentifiersAreJsonAndKeepAnEarlierBuiltin()
    {
        var environment = new RuleSettings { CatalogCollationBuiltin = 3 };
        var state = State(Nvarchar(2), Int());
        Run(IntrinsicCallbackKind.GraphIdentifierFromParts, state, environment);
        Assert.Equal(((ushort)2000, (byte)0x20, 3), (state.ResultType.Length, state.ResultType.Flags, environment.CatalogCollationBuiltin));
    }

    [Theory]
    [InlineData(false, false, 0u, 4000)]
    [InlineData(true, false, 100u, 4000)]
    [InlineData(true, true, 0u, 0xffff)]
    [InlineData(true, false, 32001u, 8000)]
    [InlineData(true, false, 64001u, 0xffff)]
    public void UpdatedColumnsLength(bool trigger, bool marker, uint count, int expected)
    {
        var environment = new RuleSettings { TriggerTarget = trigger ? (marker, count) : default((bool, uint)?) };
        var state = State(T(TdsTypeCode.VarBinary, 1), Int());
        Run(IntrinsicCallbackKind.UpdatedColumns, state, environment);
        Assert.Equal((ushort)expected, state.ResultType.Length);
    }

    [Theory]
    [InlineData(IntrinsicCallbackKind.SpatialGeography, 0x82)]
    [InlineData(IntrinsicCallbackKind.SpatialGeometry, 0x81)]
    [InlineData(IntrinsicCallbackKind.PathLocator, 0x80)]
    public void SystemTypesAreNullable(IntrinsicCallbackKind kind, int id)
    {
        var state = State(Int(), T(TdsTypeCode.VarBinary, 8));
        Run(kind, state);
        Assert.Equal(((ushort)id, (byte)0), (state.ResultType.Length, state.ResultType.Flags));
        Assert.Equal(kind == IntrinsicCallbackKind.PathLocator ? (ushort)0xffff : (ushort)8, state.Operands[0].Type.Length);
    }

    private static RuleDerivationFake File(bool isFile, bool raise = true) =>
        State(Varchar(1), [Column(Max(TdsTypeCode.VarBinary), false, isFile)], raise);

    [Theory]
    [InlineData(IntrinsicCallbackKind.NewFileStreamValue, false, false, 5537)]
    [InlineData(IntrinsicCallbackKind.PathName, true, false, 5592)]
    [InlineData(IntrinsicCallbackKind.PathName, true, true, 0)]
    [InlineData(IntrinsicCallbackKind.PhysicalPathName, true, false, 5595)]
    [InlineData(IntrinsicCallbackKind.PhysicalPathName, true, true, 0)]
    [InlineData(IntrinsicCallbackKind.ContainerIdentifier, true, false, 5599)]
    [InlineData(IntrinsicCallbackKind.ContainerIdentifier, true, true, 0)]
    public void FileFunctionsCheckTheirPreconditions(IntrinsicCallbackKind kind, bool isFile, bool enabled, int number)
    {
        var environment = new RuleSettings { FileStreamAvailable = enabled, FileStreamAgentMode = kind == IntrinsicCallbackKind.PhysicalPathName && enabled, TaskContextFlagSet = kind == IntrinsicCallbackKind.ContainerIdentifier && enabled };
        var state = File(isFile);
        Assert.Equal(number == 0, Run(kind, state, environment));
        Assert.Equal(number == 0 ? [] : new[] { number }, Numbers(state));
    }

    [Fact]
    public void FileColumnsAreRequired()
    {
        var environment = new RuleSettings { FileStreamAvailable = true, PhysicalPathTraceEnabled = true, TaskContextFlagSet = true };
        foreach (var kind in new[] { IntrinsicCallbackKind.PathName, IntrinsicCallbackKind.PhysicalPathName, IntrinsicCallbackKind.ContainerIdentifier })
        {
            var state = File(false);
            Assert.False(Run(kind, state, environment));
            Assert.Equal([5537], Numbers(state));
        }

        var value = File(true);
        Assert.True(Run(IntrinsicCallbackKind.NewFileStreamValue, value));
        Assert.Equal(value.Operands[0].Type, value.ResultType);
        var path = File(true);
        Assert.True(Run(IntrinsicCallbackKind.NamespacePath, path));
        Assert.Equal((ushort)0xffff, path.ResultType.Length);
        var refused = File(false);
        Assert.False(Run(IntrinsicCallbackKind.NamespacePath, refused));
        Assert.Equal([33419], Numbers(refused));
    }
}
