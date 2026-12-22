using SilentScan.Core.Optimizer.Ir;
using static SilentScan.Tests.Unit.IntrinsicCallbackFixture;

namespace SilentScan.Tests.Unit;

public sealed class IntrinsicTextCallbackTests
{
    private static ushort Length(IntrinsicCallbackKind kind, RuleDerivationFake state, RuleSettings? environment = null)
    {
        Run(kind, state, environment);
        return state.ResultType.Length;
    }

    [Theory]
    [InlineData(IntrinsicCallbackKind.ParseStrings, 0, 2)]
    [InlineData(IntrinsicCallbackKind.ReplicaState, 0, 3)]
    [InlineData(IntrinsicCallbackKind.FormatStrings, 1, 3)]
    public void UnlimitedArgumentsAreLimited(IntrinsicCallbackKind kind, int first, int end)
    {
        var max = Max(TdsTypeCode.NVarChar);
        var state = State(Nvarchar(2), max, max, max);
        Run(kind, state);
        for (var index = 0; index < 3; index++)
        {
            Assert.Equal(index >= first && index < end ? (ushort)0x1f40 : (ushort)0xffff, state.Operands[index].Type.Length);
        }
    }

    [Fact]
    public void LengthsFollowTheFirstArgument()
    {
        Assert.Equal(10, Length(IntrinsicCallbackKind.TrimOneArgumentLength, State(Varchar(1), Varchar(10))));
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.TrimOneArgumentLength, State(Varchar(1), Max())));
    }

    [Fact]
    public void TrimmingLengthsRefuseUnlimitedCharacterSets()
    {
        var good = State(Varchar(1), Varchar(4), Varchar(10));
        Assert.True(Run(IntrinsicCallbackKind.TrimLength, good));
        Assert.Equal((ushort)10, good.ResultType.Length);
        var bad = State(Varchar(1), Max(), Max());
        Assert.True(Run(IntrinsicCallbackKind.TrimLength, bad));
        Assert.Equal([536], Numbers(bad));
        Assert.False(Run(IntrinsicCallbackKind.TrimLength, State(Varchar(1), [Argument(Max()), Argument(Max())], false)));
        var outer = State(Varchar(1), Varchar(9), Max());
        Assert.True(Run(IntrinsicCallbackKind.OuterTrimLength, outer));
        Assert.Equal((ushort)9, outer.ResultType.Length);
        Assert.Equal([536], Numbers(outer));
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.OuterTrimLength, State(Varchar(1), Max(), Varchar(1))));
    }

    [Fact]
    public void TextValidResizesAPointer()
    {
        var other = State(Int(), Int(), T(TdsTypeCode.VarBinary, 8));
        Run(IntrinsicCallbackKind.TextValid, other);
        Assert.Equal(((ushort)16, (byte)2), (other.Operands[1].Type.Length, other.Operands[1].ConversionFlags));
        var exact = State(Int(), Int(), T(TdsTypeCode.VarBinary, 16));
        Run(IntrinsicCallbackKind.TextValid, exact);
        Assert.Equal((byte)0, exact.Operands[1].ConversionFlags);
    }

    [Fact]
    public void Utf8ConversionsRefuseUnlimitedInput()
    {
        var length = State(Int(), Max());
        Run(IntrinsicCallbackKind.Utf8Length, length);
        Assert.Equal([8736], Numbers(length));
        var sub = State(Varchar(1), Max());
        Run(IntrinsicCallbackKind.Utf8Substring, sub);
        Assert.Equal([8736], Numbers(sub));
        Assert.Equal(12, Length(IntrinsicCallbackKind.Utf8Substring, State(Varchar(1), Varchar(12))));
        var wide = State(Varchar(1), Max(TdsTypeCode.NVarChar));
        Run(IntrinsicCallbackKind.NationalStringToUtf8, wide);
        Assert.Equal([8736], Numbers(wide));
        Assert.Equal(15, Length(IntrinsicCallbackKind.NationalStringToUtf8, State(Varchar(1), Nvarchar(10))));
        Assert.Equal(0x1f40, Length(IntrinsicCallbackKind.NationalStringToUtf8, State(Varchar(1), Nvarchar(8000))));
        Assert.Empty(State(Int(), Varchar(1)).Errors);
    }

    [Theory]
    [InlineData(IntrinsicCallbackKind.Utf8ToNationalString, 10, 20)]
    [InlineData(IntrinsicCallbackKind.Utf8ToNationalString, 4000, 8000)]
    [InlineData(IntrinsicCallbackKind.Utf8ToNationalString, 4001, 8000)]
    [InlineData(IntrinsicCallbackKind.Utf8ToNationalString, 0xffff, 0xffff)]
    [InlineData(IntrinsicCallbackKind.TertiaryWeights, 10, 20)]
    [InlineData(IntrinsicCallbackKind.TertiaryWeights, 4000, 8000)]
    [InlineData(IntrinsicCallbackKind.TertiaryWeights, 0xffff, 0xffff)]
    public void DoubledLengths(IntrinsicCallbackKind kind, int length, int expected)
    {
        var source = kind == IntrinsicCallbackKind.TertiaryWeights ? Varchar(length) : T(TdsTypeCode.VarBinary, length);
        Assert.Equal((ushort)expected, Length(kind, State(T(TdsTypeCode.VarBinary, 1), source)));
    }

    [Fact]
    public void ConcatenationBuildsFromBothLengths()
    {
        var state = State(T(TdsTypeCode.SqlChar, 1, collation: Latin), T(TdsTypeCode.SqlChar, 5, flags: 1, collation: Latin), Varchar(7, flags: 1));
        Run(IntrinsicCallbackKind.Concatenation, state);
        Assert.Equal((TdsTypeCode.VarChar, (ushort)12, Latin, 1), (state.ResultType.Xvt, state.ResultType.Length, state.ResultType.CollationWord, state.ResultType.Flags & 1));
        var fixedOnes = State(T(TdsTypeCode.SqlChar, 1), T(TdsTypeCode.SqlChar, 5000), T(TdsTypeCode.SqlChar, 4000));
        Run(IntrinsicCallbackKind.Concatenation, fixedOnes);
        Assert.Equal((TdsTypeCode.SqlChar, (ushort)8000, 0), (fixedOnes.ResultType.Xvt, fixedOnes.ResultType.Length, fixedOnes.ResultType.Flags & 1));
        var large = State(T(TdsTypeCode.SqlChar, 1), T(TdsTypeCode.SqlChar, 5), Max());
        Run(IntrinsicCallbackKind.Concatenation, large);
        Assert.Equal((TdsTypeCode.VarChar, (ushort)0xffff), (large.ResultType.Xvt, large.ResultType.Length));
        var vector = State(T(TdsTypeCode.VarBinary, 1, flags: 2, dword4: 0xff), Int(), Int());
        Run(IntrinsicCallbackKind.Concatenation, vector);
        Assert.Equal((0xffu, 2), (vector.ResultType.Dword4, vector.ResultType.Flags & 2));
    }

    [Fact]
    public void CaseConversionExpandsByBytesPerCharacter()
    {
        Assert.Equal(20, Length(IntrinsicCallbackKind.UpperLower, State(Varchar(1), Varchar(10)), new RuleSettings { BytesPerCharacter = 2 }));
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.UpperLower, State(Varchar(1), Max())));
    }

    [Theory]
    [InlineData(10, 0, 10)]
    [InlineData(-3, 0, 1)]
    [InlineData(9000, 0, 8000)]
    [InlineData(10, 2, 8000)]
    public void SpaceUsesAConstantCount(int count, int flags, int expected)
    {
        var state = State(Varchar(1), [Constant(Int(), count)], [Int()]);
        state.Operands[0] = state.Operands[0] with { ConversionFlags = (byte)flags };
        Assert.Equal((ushort)expected, Length(IntrinsicCallbackKind.Space, state));
        Assert.Equal(2, state.ResultType.Flags & 2);
    }

    [Fact]
    public void SpaceAndNumberToStringWithoutAConstant()
    {
        Assert.Equal(8000, Length(IntrinsicCallbackKind.Space, State(Varchar(1), Int())));
        Assert.Equal(8000, Length(IntrinsicCallbackKind.NumberToString, State(Varchar(1), Int(), Int())));
    }

    [Theory]
    [InlineData(25, 0, 0, 25)]
    [InlineData(25, 0xff, 0, 10)]
    [InlineData(25, 0, 2, 8000)]
    [InlineData(9000, 0, 0, 8000)]
    public void NumberToStringLength(int value, byte tag, int flags, int expected)
    {
        var state = State(Varchar(1), [Argument(Int()), Constant(Int(), value, tag)], [Int(), Int()]);
        state.Operands[1] = state.Operands[1] with { ConversionFlags = (byte)flags };
        Assert.Equal((ushort)expected, Length(IntrinsicCallbackKind.NumberToString, state));
    }

    [Theory]
    [InlineData(10, 3, 30)]
    [InlineData(10, 0, 2)]
    [InlineData(10, -1, 2)]
    [InlineData(10, 800, 8000)]
    [InlineData(10, 801, 8000)]
    public void ReplicationMultipliesAConstantCount(int width, int count, int expected)
    {
        var state = State(Varchar(1), [Argument(Varchar(width)), Constant(Int(), count)], [Varchar(width), Int()]);
        Assert.Equal((ushort)expected, Length(IntrinsicCallbackKind.Replicate, state));
    }

    [Fact]
    public void ReplicationOfAnUnlimitedValueWidensTheCount()
    {
        var state = State(Varchar(1), Max(), Int(1));
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.Replicate, state));
        Assert.Equal((TdsTypeCode.BigInt, (byte)1, (byte)2), (state.Operands[1].Type.Xvt, state.Operands[1].Type.Flags, state.Operands[1].ConversionFlags));
        Assert.Equal(8000, Length(IntrinsicCallbackKind.Replicate, State(Varchar(1), Varchar(4), Int())));
    }

    private static RuleDerivationFake Stuffing(TypeInfo source, int start, int delete, TypeInfo inserted) =>
        State(Varchar(1), [Argument(source), Constant(Int(), start), Constant(Int(), delete), Argument(inserted)], [source, Int(), Int(), inserted]);

    [Theory]
    [InlineData(1, 2, 11)]
    [InlineData(1, 99, 3)]
    [InlineData(11, 2, 8000)]
    public void StuffingLength(int start, int delete, int expected) =>
        Assert.Equal((ushort)expected, Length(IntrinsicCallbackKind.Stuff, Stuffing(Varchar(10), start, delete, Varchar(3))));

    [Theory]
    [InlineData(Latin, 2, 22)]
    [InlineData(Surrogate, 2, 22)]
    [InlineData(VariationSelector, 2, 22)]
    [InlineData(VariationSelector, 8, 26)]
    public void StuffingNationalText(int collation, int start, int expected) =>
        Assert.Equal((ushort)expected, Length(IntrinsicCallbackKind.Stuff, Stuffing(Nvarchar(20, collation), start, 2, Nvarchar(6))));

    [Fact]
    public void StuffingFallsBackToTheMaximum()
    {
        Assert.Equal(8000, Length(IntrinsicCallbackKind.Stuff, State(Varchar(1), Varchar(10), Int(), Int(), Varchar(3))));
        Assert.Equal(8000, Length(IntrinsicCallbackKind.Stuff, Stuffing(Varchar(8000), 1, 0, Varchar(10))));
        var binary = Stuffing(T(TdsTypeCode.VarBinary, 10), 1, 1, T(TdsTypeCode.VarBinary, 2));
        Assert.Equal(11, Length(IntrinsicCallbackKind.Stuff, binary));
        var large = State(Varchar(1), Varchar(10), Int(1), Int(), Max());
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.Stuff, large));
        Assert.Equal((TdsTypeCode.BigInt, TdsTypeCode.BigInt, (ushort)0xffff), (large.Operands[1].Type.Xvt, large.Operands[2].Type.Xvt, large.Operands[0].Type.Length));
        var both = State(Varchar(1), Max(), Int(), Int(), Varchar(1));
        Run(IntrinsicCallbackKind.Stuff, both);
        Assert.Equal((byte)0, both.Operands[0].ConversionFlags);
    }

    private static RuleDerivationFake Slicing(TypeInfo source, int count, params TypeInfo[] extra)
    {
        TypeInfo[] operands = [source, .. extra, Int()];
        RuleOperand[] arguments = [Argument(source), .. extra.Select(Argument), Constant(Int(), count)];
        return State(source, arguments, operands);
    }

    [Theory]
    [InlineData(TdsTypeCode.VarChar, Latin, 3, 1, 3)]
    [InlineData(TdsTypeCode.VarChar, Latin, 3, 2, 6)]
    [InlineData(TdsTypeCode.VarChar, Latin, 9, 2, 10)]
    [InlineData(TdsTypeCode.VarChar, Latin, 20, 1, 10)]
    [InlineData(TdsTypeCode.VarBinary, 0, 3, 2, 3)]
    [InlineData(TdsTypeCode.NVarChar, Latin, 3, 1, 6)]
    [InlineData(TdsTypeCode.NVarChar, Surrogate, 2, 1, 8)]
    [InlineData(TdsTypeCode.NVarChar, VariationSelector, 1, 1, 8)]
    [InlineData(TdsTypeCode.NVarChar, VariationSelector, 2, 1, 10)]
    [InlineData(TdsTypeCode.NVarChar, Latin, 7, 1, 10)]
    [InlineData(TdsTypeCode.NVarChar, Latin, 12, 1, 10)]
    public void LeftAndSubstringLengths(byte xvt, int collation, int count, int bytes, int expected)
    {
        var source = T(xvt, 10, collation: collation);
        var environment = new RuleSettings { BytesPerCharacter = bytes };
        Assert.Equal((ushort)expected, Length(IntrinsicCallbackKind.LeftRight, Slicing(source, count), environment));
        Assert.Equal((ushort)expected, Length(IntrinsicCallbackKind.Substring, Slicing(source, count, Int()), environment));
    }

    [Theory]
    [InlineData(IntrinsicCallbackKind.LeftRight)]
    [InlineData(IntrinsicCallbackKind.Substring)]
    public void ANegativeSliceIsRefused(IntrinsicCallbackKind kind)
    {
        var state = kind == IntrinsicCallbackKind.LeftRight ? Slicing(Varchar(10), -1) : Slicing(Varchar(10), -1, Int());
        Assert.False(Run(kind, state));
        Assert.Equal([536], Numbers(state));
    }

    [Fact]
    public void SlicingUnlimitedOrNonConstant()
    {
        var left = Slicing(Max(), 1);
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.LeftRight, left));
        Assert.Equal(TdsTypeCode.BigInt, left.Operands[1].Type.Xvt);
        var sub = Slicing(Max(), 1, Int());
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.Substring, sub));
        Assert.Equal((TdsTypeCode.BigInt, TdsTypeCode.BigInt), (sub.Operands[1].Type.Xvt, sub.Operands[2].Type.Xvt));
        Assert.Equal(10, Length(IntrinsicCallbackKind.LeftRight, State(Varchar(1), Varchar(10), Int())));
        Assert.Equal(10, Length(IntrinsicCallbackKind.Substring, State(Varchar(1), Varchar(10), Int(), Int())));
        Assert.Equal(8000, Length(IntrinsicCallbackKind.Substring, State(Varchar(1), T(TdsTypeCode.Text, 16), Int(), Int())));
    }

    private static RuleDerivationFake Matching(TypeInfo source, TypeInfo pattern, RuleOperand escape, bool raise = true) =>
        State(Int(), [Argument(source), Argument(pattern), escape], [source, pattern, escape.Type], raise);

    [Fact]
    public void LikeAgainstImageRefusesAnEscape()
    {
        var image = T(TdsTypeCode.Image, 16);
        Assert.False(Run(IntrinsicCallbackKind.Like, Matching(image, Max(), Constant(Varchar(1)))));
        var none = Matching(image, Max(), Constant(Varchar(1), tag: 0xff));
        Assert.True(Run(IntrinsicCallbackKind.Like, none));
        Assert.Equal((ushort)0xffff, none.Operands[1].Type.Length);
    }

    [Theory]
    [InlineData(TdsTypeCode.VarChar, 1, TdsTypeCode.VarChar, Latin, 1, 0)]
    [InlineData(TdsTypeCode.VarBinary, 100, TdsTypeCode.VarChar, Latin, 1, 2)]
    [InlineData(TdsTypeCode.VarChar, 0xffff, TdsTypeCode.VarChar, Latin, 2, 4)]
    [InlineData(TdsTypeCode.VarChar, 0xffff, TdsTypeCode.NVarChar, Latin, 1, 4)]
    [InlineData(TdsTypeCode.VarChar, 0xffff, TdsTypeCode.NVarChar, Surrogate, 1, 8)]
    [InlineData(TdsTypeCode.VarChar, 0xffff, TdsTypeCode.NVarChar, VariationSelector, 1, 16)]
    [InlineData(TdsTypeCode.SqlInt, 4, TdsTypeCode.VarChar, Latin, 1, 1)]
    [InlineData(TdsTypeCode.SqlInt, 4, TdsTypeCode.NVarChar, Latin, 1, 2)]
    public void LikeSizesAnUnusualEscape(byte escape, int escapeLength, byte target, int collation, int bytes, int expected)
    {
        var pattern = T(target, 30, collation: collation);
        var argument = Argument(T(escape, escapeLength));
        var state = State(Int(), [Argument(pattern), Argument(pattern), argument], [pattern, pattern, T(target, 99, collation: collation)]);
        Assert.True(Run(IntrinsicCallbackKind.Like, state, new RuleSettings { BytesPerCharacter = bytes }));
        Assert.Equal(expected == 0 ? (ushort)99 : (ushort)expected, state.Operands[2].Type.Length);
    }

    [Fact]
    public void PatternPositionWidensForUnlimitedExpressions()
    {
        var state = State(Int(), Max(TdsTypeCode.NVarChar), Max(), Int(1));
        Run(IntrinsicCallbackKind.PatternPosition, state);
        Assert.Equal((TdsTypeCode.BigInt, (ushort)0x1f40, TdsTypeCode.BigInt), (state.ResultType.Xvt, state.Operands[0].Type.Length, state.Operands[2].Type.Xvt));
        var two = State(Int(), Varchar(3), Max());
        Run(IntrinsicCallbackKind.PatternPosition, two);
        Assert.Equal(TdsTypeCode.BigInt, two.ResultType.Xvt);
        var limited = State(Int(), Varchar(3), Varchar(9));
        Run(IntrinsicCallbackKind.PatternPosition, limited);
        Assert.Equal(TdsTypeCode.SqlInt, limited.ResultType.Xvt);
    }

    [Fact]
    public void ReplaceFollowsTheSearchedExpression()
    {
        var limited = State(Varchar(1), Varchar(10), Max(), Max());
        Assert.Equal(8000, Length(IntrinsicCallbackKind.Replace, limited));
        Assert.Equal(((ushort)0x1f40, (ushort)0x1f40), (limited.Operands[1].Type.Length, limited.Operands[2].Type.Length));
        var large = State(Varchar(1), Max(), Varchar(2), T(TdsTypeCode.SqlChar, 3));
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.Replace, large));
        Assert.Equal((TdsTypeCode.VarChar, (ushort)0xffff, (byte)2), (large.Operands[2].Type.Xvt, large.Operands[2].Type.Length, large.Operands[2].ConversionFlags));
    }

    [Fact]
    public void TranslationLimitsTheMappings()
    {
        var state = State(Varchar(1), Max(), Max(), Max());
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.Translate, state));
        Assert.Equal(((byte)2, (byte)6), (state.Operands[1].ConversionFlags, state.Operands[2].ConversionFlags));
        Assert.Equal(8000, Length(IntrinsicCallbackKind.Translate, State(Varchar(1), Varchar(5), Varchar(1), Varchar(1))));
    }

    [Fact]
    public void EscapingProducesAnUnlimitedValueWithTheSourceCollation()
    {
        var state = State(Nvarchar(2), Nvarchar(10, 0x1234), Max(TdsTypeCode.NVarChar));
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.Escape, state));
        Assert.Equal((0x1234, (ushort)0xffff, (ushort)0x1f40), (state.ResultType.CollationWord, state.Operands[0].Type.Length, state.Operands[1].Type.Length));
    }

    private static RuleDerivationFake Unicoding(TypeInfo source, RuleOperand escape, bool raise = true) =>
        State(Nvarchar(2), [Argument(source), escape], [source, escape.Type], raise);

    [Theory]
    [InlineData(true, "\\", 0)]
    [InlineData(true, "\u0001", 9845)]
    [InlineData(true, "ab", 9845)]
    [InlineData(false, "ab", 0)]
    public void UnistrChecksTheEscape(bool checks, string escape, int number)
    {
        var state = Unicoding(Nvarchar(10), Constant(Nvarchar(2), text: escape));
        Assert.True(Run(IntrinsicCallbackKind.Unistr, state, new RuleSettings { UnistrCodePageCheckEnabled = checks }));
        Assert.Equal(number == 0 ? [] : new[] { number }, Numbers(state));
    }

    [Fact]
    public void UnistrRefusesANonUtf8NarrowSource()
    {
        var environment = new RuleSettings { UnistrCodePageCheckEnabled = true };
        var state = Unicoding(Varchar(10), Argument(Max()));
        Assert.True(Run(IntrinsicCallbackKind.Unistr, state, environment));
        Assert.Equal([9844], Numbers(state));
        Assert.Equal((ushort)0x1f40, state.Operands[1].Type.Length);
        Assert.False(Run(IntrinsicCallbackKind.Unistr, Unicoding(Varchar(10), Argument(Max()), false), environment));
        environment.CodePage = 65001;
        Assert.True(Run(IntrinsicCallbackKind.Unistr, Unicoding(Max(), Constant(Nvarchar(2), tag: 3)), environment));
    }

    [Theory]
    [InlineData(Latin, TdsTypeCode.NChar, 2)]
    [InlineData(Surrogate, TdsTypeCode.NVarChar, 4)]
    public void NationalCharacterWidth(int collation, byte xvt, int length)
    {
        var state = State(T(TdsTypeCode.NChar, 2, flags: 1, collation: collation), Int());
        Run(IntrinsicCallbackKind.NationalCharacter, state);
        Assert.Equal((xvt, (ushort)length, collation, (byte)1), (state.ResultType.Xvt, state.ResultType.Length, state.ResultType.CollationWord, state.ResultType.Flags));
    }

    [Fact]
    public void ServerVersionIsSixHundredBytes()
    {
        var state = State(Nvarchar(2, 0x55), Int());
        Run(IntrinsicCallbackKind.ServerVersion, state);
        Assert.Equal((TdsTypeCode.NVarChar, (ushort)600, 0x55), (state.ResultType.Xvt, state.ResultType.Length, state.ResultType.CollationWord));
    }

    [Fact]
    public void PartialUpdateWidensAnUnsafeValue()
    {
        var safe = State(Varchar(1), Max(), Max());
        Run(IntrinsicCallbackKind.PartialUpdate, safe);
        Assert.Equal((byte)0, safe.Operands[1].ConversionFlags);
        var unsafeValue = State(Varchar(1), [Argument(Max()), Argument(Nvarchar(10, 7))], [Max(), Varchar(5, 9)]);
        Run(IntrinsicCallbackKind.PartialUpdate, unsafeValue);
        Assert.Equal(((ushort)0xffff, Latin, (byte)2), (unsafeValue.Operands[1].Type.Length, unsafeValue.Operands[1].Type.CollationWord, unsafeValue.Operands[1].ConversionFlags));
    }

    [Theory]
    [InlineData(10, 10, 0)]
    [InlineData(0xffff, 10, 1)]
    [InlineData(10, 0xffff, 1)]
    public void FuzzyMatchingNeedsLimitedStrings(int first, int second, int errors)
    {
        var state = State(Int(), Varchar(first), Varchar(second));
        Assert.True(Run(IntrinsicCallbackKind.FuzzyStringMatching, state));
        Assert.Equal(errors, state.Errors.Count);
        Assert.Equal(errors == 0, Run(IntrinsicCallbackKind.FuzzyStringMatching, State(Int(), [Argument(Varchar(first)), Argument(Varchar(second))], false)));
    }

    [Fact]
    public void PartFromGraphIdentifierRefusesUnlimited()
    {
        var state = State(Int(), Max(TdsTypeCode.NVarChar));
        Assert.True(Run(IntrinsicCallbackKind.PartFromGraphIdentifier, state));
        Assert.Equal([536], Numbers(state));
        Assert.True(Run(IntrinsicCallbackKind.PartFromGraphIdentifier, State(Int(), Nvarchar(10))));
    }

    [Theory]
    [InlineData(100, 8000, 0)]
    [InlineData(6000, 8000, 0)]
    [InlineData(6001, 0xffff, 2)]
    [InlineData(0xffff, 0xffff, 0)]
    public void Base64EncodingLength(int length, int expected, int flags)
    {
        var option = Constant(Int(), 0x101, 0xff);
        var state = State(Varchar(1), [Argument(T(TdsTypeCode.VarBinary, length)), option]);
        Assert.Equal((ushort)expected, Length(IntrinsicCallbackKind.Base64Encode, state));
        Assert.Equal((byte)flags, state.Operands[0].ConversionFlags);
        Assert.Equal((0, 0x100), (option.Constant!.Value.Tag, option.Constant!.Value.Value));
    }

    [Fact]
    public void Base64Options()
    {
        var kept = Constant(Int(), 1, 1);
        Run(IntrinsicCallbackKind.Base64Encode, State(Varchar(1), [Argument(Max()), kept]));
        Assert.Equal(1, kept.Constant!.Value.Value);
        Assert.Equal(0xffff, Length(IntrinsicCallbackKind.Base64Decode, State(Varchar(1), Max())));
        Assert.Equal(8000, Length(IntrinsicCallbackKind.Base64Decode, State(Varchar(1), Varchar(10))));
    }
}
