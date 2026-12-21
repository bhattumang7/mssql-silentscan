using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ConvertNodeTransformTests
{
    private sealed class Environment : IConvertTransformEnvironment
    {
        public bool Equal { get; init; } = true;

        public bool CorrectConversionSemantics { get; init; }

        public bool ChildColumnBlocksDrop { get; init; }

        public bool IsEqualForConversion(TypeInfo child, TypeInfo target) => Equal;
    }

    private static TypeInfo Of(byte xvt) => new(xvt, 0, 4, 0, 0, 0);

    private static ConvertTransform Decide(byte child, byte target, Environment? environment = null, uint mode = 0, bool names = false, bool substitutes = false) =>
        ConvertNodeTransform.Decide(new ConvertNode(Of(target), Of(child), mode, names, substitutes), environment ?? new Environment());

    [Fact]
    public void EqualTypesDropTheConvert() =>
        Assert.Equal(ConvertTransformKind.Dropped, Decide(TdsTypeCode.SqlInt, TdsTypeCode.SqlInt).Kind);

    [Fact]
    public void DifferentTypesKeepTheConvert() =>
        Assert.Equal(ConvertTransformKind.Kept, Decide(TdsTypeCode.SmallInt, TdsTypeCode.SqlInt, new Environment { Equal = false }).Kind);

    [Fact]
    public void ANullChildTypeKeepsTheNode() =>
        Assert.Equal(ConvertTransformKind.Kept, Decide(0, TdsTypeCode.SqlInt).Kind);

    [Fact]
    public void CompatibilityModeWithCorrectSemanticsKeepsTheConvert()
    {
        Assert.Equal(ConvertTransformKind.Kept, Decide(TdsTypeCode.SqlInt, TdsTypeCode.SqlInt, new Environment { CorrectConversionSemantics = true }, ConvertNodeTransform.CompatibilityMode).Kind);
        Assert.Equal(ConvertTransformKind.Dropped, Decide(TdsTypeCode.SqlInt, TdsTypeCode.SqlInt, new Environment { CorrectConversionSemantics = true }, 1).Kind);
    }

    [Fact]
    public void ANamedColumnChildCanBlockTheDrop()
    {
        var blocked = new Environment { ChildColumnBlocksDrop = true };
        Assert.Equal(ConvertTransformKind.Kept, Decide(TdsTypeCode.SqlInt, TdsTypeCode.SqlInt, blocked, names: true, substitutes: true).Kind);
        Assert.Equal(ConvertTransformKind.Dropped, Decide(TdsTypeCode.SqlInt, TdsTypeCode.SqlInt, blocked, names: false, substitutes: true).Kind);
    }

    [Fact]
    public void ConvertingToAUdtUsesTheCodeOfTheChildType()
    {
        var unequal = new Environment { Equal = false };
        Assert.Equal(ConvertNodeTransform.BinaryToUdtCode, Decide(TdsTypeCode.VarBinary, TdsTypeCode.UserDefined, unequal).ConversionCode);
        Assert.Equal(ConvertNodeTransform.BinaryToUdtCode, Decide(TdsTypeCode.Binary, TdsTypeCode.UserDefined, unequal).ConversionCode);
        Assert.Equal(ConvertNodeTransform.UdtFromXmlCode, Decide(TdsTypeCode.Xml, TdsTypeCode.UserDefined, unequal).ConversionCode);
        var parse = Decide(TdsTypeCode.VarChar, TdsTypeCode.UserDefined, unequal);
        Assert.Equal(ConvertNodeTransform.ParseUdtCode, parse.ConversionCode);
        Assert.Equal("Parse", parse.MethodName);
        Assert.True(parse.MarksQueryUdt);
    }

    [Fact]
    public void ConvertingFromAUdtUsesToStringForCharactersAndTheXmlCodeForXml()
    {
        var unequal = new Environment { Equal = false };
        var text = Decide(TdsTypeCode.UserDefined, TdsTypeCode.NVarChar, unequal);
        Assert.Equal(ConvertNodeTransform.StringFromUdtCode, text.ConversionCode);
        Assert.Equal("ToString", text.MethodName);
        Assert.Equal(ConvertNodeTransform.XmlFromUdtCode, Decide(TdsTypeCode.UserDefined, TdsTypeCode.Xml, unequal).ConversionCode);
        Assert.Equal(ConvertTransformKind.Kept, Decide(TdsTypeCode.UserDefined, TdsTypeCode.VarBinary, unequal).Kind);
    }

    [Fact]
    public void UdtToUdtIsKeptButStillMarksTheQuery()
    {
        var result = Decide(TdsTypeCode.UserDefined, TdsTypeCode.UserDefined, new Environment { Equal = false });
        Assert.Equal(ConvertTransformKind.Kept, result.Kind);
        Assert.True(result.MarksQueryUdt);
    }
}
