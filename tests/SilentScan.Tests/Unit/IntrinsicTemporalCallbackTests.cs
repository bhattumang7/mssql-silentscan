using SilentScan.Core.Optimizer.Ir;
using static SilentScan.Tests.Unit.IntrinsicCallbackFixture;

namespace SilentScan.Tests.Unit;

public sealed class IntrinsicTemporalCallbackTests
{
    private static TypeInfo Time(byte xvt, int scale) => T(xvt, 8, 27, scale);

    [Fact]
    public void ScaleComesFromTheNamedArgument()
    {
        var parsed = State(
            Time(TdsTypeCode.DateTime2, 7),
            [Argument(Max(TdsTypeCode.NVarChar)), Argument(Nvarchar(4)), Argument(Int()), Constant(Int(), 3)],
            [Max(TdsTypeCode.NVarChar), Nvarchar(4), Int(), Int()]);
        Run(IntrinsicCallbackKind.ParseWithTimeScaleTarget, parsed);
        Assert.Equal((byte)3, parsed.ResultType.Scale);
        var first = State(Time(TdsTypeCode.Time, 7), Time(TdsTypeCode.Time, 2));
        Run(IntrinsicCallbackKind.TimeScaleFromFirstArgument, first);
        Assert.Equal((byte)2, first.ResultType.Scale);
        var added = State(Int(), Int(), Int(), Time(TdsTypeCode.DateTime2, 4));
        Run(IntrinsicCallbackKind.DateAddTimeScale, added);
        Assert.Equal((TdsTypeCode.DateTime2, (byte)4), (added.ResultType.Xvt, added.ResultType.Scale));
        var truncated = State(Int(), Int(), Time(TdsTypeCode.DateTimeOffset, 5));
        Run(IntrinsicCallbackKind.DateTruncateTimeScale, truncated);
        Assert.Equal((TdsTypeCode.DateTimeOffset, (byte)5), (truncated.ResultType.Xvt, truncated.ResultType.Scale));
    }

    [Theory]
    [InlineData(TdsTypeCode.DateTime2, 6, 6)]
    [InlineData(TdsTypeCode.DateTime2, 1, 3)]
    [InlineData(TdsTypeCode.SqlInt, 7, 3)]
    public void BucketScaleTakesTheWiderOrigin(byte originType, int originScale, int expected)
    {
        var origin = Constant(T(originType, scale: originScale), tag: 0xff);
        var state = State(Int(), [Argument(Int()), Argument(Int()), Argument(Time(TdsTypeCode.DateTime2, 3)), origin]);
        Run(IntrinsicCallbackKind.DateBucketTimeScale, state);
        Assert.Equal((byte)expected, state.ResultType.Scale);
        Assert.Equal(3, origin.Constant!.Value.Tag);
    }

    [Fact]
    public void BucketOriginKeepsOtherConstants()
    {
        var origin = Constant(Int(), tag: 1);
        Run(IntrinsicCallbackKind.DateBucketOrigin, State(Int(), [Argument(Int()), Argument(Int()), Argument(Int()), origin]));
        Assert.Equal(1, origin.Constant!.Value.Tag);
    }

    [Theory]
    [InlineData(7, 0, TdsTypeCode.SqlInt, 0)]
    [InlineData(8, 0, TdsTypeCode.SqlInt, 1002)]
    [InlineData(-1, 0, TdsTypeCode.SqlInt, 1002)]
    [InlineData(3, 3, TdsTypeCode.SqlInt, 10760)]
    [InlineData(3, 0, TdsTypeCode.BigInt, 10760)]
    public void TheLastArgumentIsTheScale(int value, byte tag, byte xvt, int number)
    {
        var state = State(Time(TdsTypeCode.Time, 7), [Argument(Int()), Constant(T(xvt), value, tag)], [Int(), Int()]);
        Assert.Equal(number == 0, Run(IntrinsicCallbackKind.TimeScaleFromLastArgument, state));
        Assert.Equal(number == 0 ? [] : new[] { number }, Numbers(state));
    }

    [Theory]
    [InlineData(true, false, TdsTypeCode.DateTime2)]
    [InlineData(true, true, TdsTypeCode.DateTimeOffset)]
    [InlineData(false, false, TdsTypeCode.DateTimeOffset)]
    public void DatePartConvertsStrings(bool native, bool foldable, byte expected)
    {
        var state = State(Int(), Int(), Varchar(30));
        Run(IntrinsicCallbackKind.DatePartDateTime2, state, new RuleSettings { IsNativeCompiledModule = native, ExpressionIsFoldable = foldable });
        Assert.Equal(expected, state.Operands[1].Type.Xvt);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, false, true)]
    public void OldDateDifferenceConverts(bool native, bool foldable, bool keeps, bool converts)
    {
        var state = State(Int(), Int(), Varchar(30), Varchar(30));
        var environment = new RuleSettings { IsNativeCompiledModule = native, ExpressionIsFoldable = foldable, QueryKeepsDateDifferenceConversion = keeps };
        Run(IntrinsicCallbackKind.DateDifferenceDateTime, state, environment);
        Assert.Equal(converts ? TdsTypeCode.DateTime : TdsTypeCode.VarChar, state.Operands[1].Type.Xvt);
        Assert.Equal(converts ? TdsTypeCode.DateTime : TdsTypeCode.VarChar, state.Operands[2].Type.Xvt);
    }

    [Theory]
    [InlineData(1, false, TdsTypeCode.DateTimeOffset)]
    [InlineData(9, false, TdsTypeCode.DateTimeOffset)]
    [InlineData(9, true, TdsTypeCode.DateTime)]
    [InlineData(12, true, TdsTypeCode.DateTime)]
    [InlineData(13, true, TdsTypeCode.DateTime)]
    [InlineData(1, true, TdsTypeCode.DateTimeOffset)]
    public void NewDateDifferenceKeepsDateTimeForSubSecondParts(int part, bool correct, byte expected)
    {
        var dateTime = T(TdsTypeCode.DateTime, 8, 23, 3);
        var state = State(Int(), [Constant(Int(), part), Argument(dateTime), Argument(dateTime)], [Int(), dateTime, dateTime]);
        Run(IntrinsicCallbackKind.DateDifferenceDateTime2, state, new RuleSettings { UsesCorrectConversionSemantics = correct });
        Assert.Equal(expected, state.Operands[1].Type.Xvt);
        Assert.Equal(expected, state.Operands[2].Type.Xvt);
    }

    [Fact]
    public void NativeDateDifferenceConvertsOnlyNonDates()
    {
        var state = State(Int(), [Constant(Int(), 1), Argument(Int()), Argument(Int())], [Int(), Varchar(30), T(TdsTypeCode.Date, 3)]);
        Run(IntrinsicCallbackKind.DateDifferenceDateTime2, state, new RuleSettings { IsNativeCompiledModule = true });
        Assert.Equal(TdsTypeCode.DateTime2, state.Operands[1].Type.Xvt);
        Assert.Equal(TdsTypeCode.Date, state.Operands[2].Type.Xvt);
    }
}
