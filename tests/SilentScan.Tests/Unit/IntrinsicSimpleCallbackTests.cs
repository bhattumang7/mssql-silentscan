using SilentScan.Core.Optimizer.Ir;
using static SilentScan.Tests.Unit.IntrinsicCallbackFixture;

namespace SilentScan.Tests.Unit;

public sealed class IntrinsicSimpleCallbackTests
{
    [Theory]
    [InlineData(IntrinsicCallbackKind.OrderingPath, 0x6a4)]
    [InlineData(IntrinsicCallbackKind.DatePartNameLength, 0x3c)]
    [InlineData(IntrinsicCallbackKind.ApproximateDistinctCompress, 0xc00)]
    [InlineData(IntrinsicCallbackKind.SystemName, 0x100)]
    [InlineData(IntrinsicCallbackKind.ContextInformation, 0x80)]
    [InlineData(IntrinsicCallbackKind.ReplicationColumnVector, 0x800)]
    [InlineData(IntrinsicCallbackKind.ClientName, 0x204)]
    [InlineData(IntrinsicCallbackKind.ReplicationLineageDowngrade, 0xf9)]
    [InlineData(IntrinsicCallbackKind.ReplicationLineageUpgrade, 0x137)]
    [InlineData(IntrinsicCallbackKind.ThirtyByteString, 0x1e)]
    [InlineData(IntrinsicCallbackKind.ReplicationNicknameDowngrade, 0x3e8)]
    [InlineData(IntrinsicCallbackKind.ReplicationNicknameUpgrade, 0x3e9)]
    [InlineData(IntrinsicCallbackKind.SecurityIdentifierLookup, 0x56)]
    [InlineData(IntrinsicCallbackKind.SingleCharacter, 1)]
    [InlineData(IntrinsicCallbackKind.MostBytesString, 0x1f40)]
    [InlineData(IntrinsicCallbackKind.Soundex, 5)]
    [InlineData(IntrinsicCallbackKind.SecurityIdentifier, 0x55)]
    [InlineData(IntrinsicCallbackKind.ReplicationColumnUpdate, 0xb89)]
    [InlineData(IntrinsicCallbackKind.HostIdentifier, 0xa)]
    [InlineData(IntrinsicCallbackKind.Compression, 0xffff)]
    public void FixedLengthCallbacksSetTheHeldLength(IntrinsicCallbackKind kind, int length)
    {
        var state = State(Varchar(1), Int());
        Assert.True(Run(kind, state));
        Assert.Equal((ushort)length, state.ResultType.Length);
    }

    [Fact]
    public void FixedTemplatesReplaceTheResult()
    {
        var sequence = State(Int(), Int());
        Run(IntrinsicCallbackKind.LogSequenceNumber, sequence);
        Assert.Equal((TdsTypeCode.Numeric, (ushort)13, (byte)25, (byte)0), (sequence.ResultType.Xvt, sequence.ResultType.Length, sequence.ResultType.Precision, sequence.ResultType.Scale));
        var stamp = State(Int(), Int());
        Run(IntrinsicCallbackKind.DatabaseTimestamp, stamp);
        Assert.Equal((TdsTypeCode.VarBinary, (ushort)8, (byte)1), (stamp.ResultType.Xvt, stamp.ResultType.Length, stamp.ResultType.Flags));
        var pointer = State(Int(), Int());
        Run(IntrinsicCallbackKind.TextPointer, pointer);
        Assert.Equal(((ushort)16, (byte)0), (pointer.ResultType.Length, pointer.ResultType.Flags));
        Assert.True(Run(IntrinsicCallbackKind.ConstantTrue, pointer));
    }

    [Fact]
    public void TheSixtyFourByteCallbackSetsTheLength()
    {
        var held = State(Int(), Int());
        Run(IntrinsicCallbackKind.SixtyFourByteString, held);
        Assert.Equal((ushort)64, held.ResultType.Length);
    }

    [Fact]
    public void AnUnknownCallbackThrows() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Run((IntrinsicCallbackKind)99, State(Int(), Int())));

    [Fact]
    public void CopyingKeepsOrClearsNotNull()
    {
        var kept = State(Int(), Int(1));
        Run(IntrinsicCallbackKind.CopyFirstArgument, kept);
        Assert.Equal(1, kept.ResultType.Flags);
        var cleared = State(Int(), Int(1));
        Run(IntrinsicCallbackKind.CopyFirstArgumentNullable, cleared);
        Assert.Equal(0, cleared.ResultType.Flags);
        var average = State(Int(), Int(1));
        Run(IntrinsicCallbackKind.VectorAverage, average);
        Assert.Equal(0, average.ResultType.Flags);
    }

    [Fact]
    public void PositionalCopiesAlsoTakeTheLabel()
    {
        var discrete = State(Int(), Int(), Decimal(9, 2, 1));
        Run(IntrinsicCallbackKind.PercentileDiscrete, discrete);
        Assert.Equal((Decimal(9, 2, 1), (byte)2), (discrete.ResultType, discrete.ResultCoercibility));
        var first = State(Int(), Decimal(9, 2, 1));
        Run(IntrinsicCallbackKind.FirstLastValue, first);
        Assert.Equal((0, (byte)2), (first.ResultType.Flags, first.ResultCoercibility));
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, 1, true, 5308)]
    [InlineData(TdsTypeCode.SqlInt, 0, true, 5309)]
    [InlineData(TdsTypeCode.SqlFloat, 1, true, 5309)]
    [InlineData(TdsTypeCode.SqlFloat, 1, false, 0)]
    public void AConstantOrderingIsRefused(byte xvt, int value, bool raise, int number)
    {
        var state = State(Int(), [Argument(Int()), Constant(T(xvt), value)], [Int(), Int()], raise);
        Assert.Equal(raise, Run(IntrinsicCallbackKind.ApproximatePercentileContinuous, state));
        Assert.Equal(number == 0 ? [] : new[] { number }, Numbers(state));
    }

    [Fact]
    public void ApproximatePercentileDiscreteCopiesEvenWhenRefused()
    {
        var plain = State(Int(), [Argument(Int()), Argument(Int(1))]);
        Assert.True(Run(IntrinsicCallbackKind.ApproximatePercentileDiscrete, plain));
        Assert.Equal(0, plain.ResultType.Flags);
        Assert.Empty(plain.Errors);
        var constant = State(Int(), [Argument(Int()), Constant(Int(1), 1)], false);
        Assert.True(Run(IntrinsicCallbackKind.ApproximatePercentileDiscrete, constant));
    }

    [Fact]
    public void LagLeadCastsTheDefaultToTheFirstArgument()
    {
        var state = State(Int(), [Argument(Int(1)), Argument(Int()), Argument(Int())], [Int(1), Int(), Int()]);
        Assert.True(Run(IntrinsicCallbackKind.LagLeadDefault, state));
        Assert.Equal((Int(1), (byte)2), (state.Operands[2].Type, state.Operands[2].ConversionFlags));
        Assert.Equal(0, state.ResultType.Flags);
        var refused = State(Int(), Int(), Int(), Int());
        Assert.False(Run(IntrinsicCallbackKind.LagLeadDefault, refused, new RuleSettings { DominantTypeExists = false }));
        var noCast = State(Int(), Int(), Int(), T(TdsTypeCode.Xml, 0xffff));
        Assert.False(Run(IntrinsicCallbackKind.LagLeadDefault, noCast));
    }

    [Fact]
    public void AggregatesShapeNumericResults()
    {
        var minimum = State(T(TdsTypeCode.Numeric), Decimal(12, 3));
        Run(IntrinsicCallbackKind.MinMaxNumeric, minimum);
        Assert.Equal(((byte)12, (byte)3), (minimum.ResultType.Precision, minimum.ResultType.Scale));
        var sum = State(T(TdsTypeCode.SqlDecimal), Decimal(12, 3));
        Run(IntrinsicCallbackKind.SumAverageNumeric, sum);
        Assert.Equal(((byte)38, (byte)3, (ushort)17), (sum.ResultType.Precision, sum.ResultType.Scale, sum.ResultType.Length));
        var average = State(T(TdsTypeCode.SqlDecimal), Decimal(12, 3));
        Run(IntrinsicCallbackKind.SumAverageNumeric, average, new RuleSettings { AggregateKindCode = 10 });
        Assert.Equal(((byte)38, (byte)6), (average.ResultType.Precision, average.ResultType.Scale));
        var product = State(T(TdsTypeCode.SqlDecimal), Decimal(12, 3));
        Run(IntrinsicCallbackKind.ProductNumeric, product);
        Assert.Equal((byte)6, product.ResultType.Scale);
        var whole = State(T(TdsTypeCode.SqlDecimal), Decimal(12, 0));
        Run(IntrinsicCallbackKind.ProductNumeric, whole);
        Assert.Equal((byte)0, whole.ResultType.Scale);
    }

    [Fact]
    public void MinimumOfStringsCarriesLengthAndTrimming()
    {
        var forced = State(Varchar(1), T(TdsTypeCode.Binary, 20, 0, 0, 1 | 4));
        Run(IntrinsicCallbackKind.MinMaxString, forced);
        Assert.Equal((ushort)20, forced.ResultType.Length);
        Assert.Equal(4, forced.ResultType.Flags & 4);
        var unlimited = State(T(TdsTypeCode.SqlChar, 1), Max());
        Run(IntrinsicCallbackKind.MinMaxString, unlimited);
        Assert.Equal((ushort)0xffff, unlimited.ResultType.Length);
        Assert.Equal(0, unlimited.ResultType.Flags & 6);
        var kept = State(Varchar(1), Varchar(5, flags: 2));
        Run(IntrinsicCallbackKind.MinMaxString, kept);
        Assert.Equal(2, kept.ResultType.Flags & 2);
        var notNull = State(T(TdsTypeCode.SqlChar, 1), Varchar(5, flags: 1));
        Run(IntrinsicCallbackKind.MinMaxString, notNull);
        Assert.Equal(2, notNull.ResultType.Flags & 2);
    }

    [Fact]
    public void StringAggregationRefusesAColumnSeparator()
    {
        var literal = State(Varchar(1), [Argument(Varchar(9)), Constant(Varchar(1))], [Varchar(9), Varchar(1)]);
        Run(IntrinsicCallbackKind.StringAggregate, literal);
        Assert.Empty(literal.Errors);
        Assert.Equal((ushort)0x1f40, literal.ResultType.Length);
        var variable = State(Varchar(1), [Argument(Max()), Column(Varchar(1), true)], [Max(), Varchar(1)]);
        Run(IntrinsicCallbackKind.StringAggregate, variable);
        Assert.Empty(variable.Errors);
        Assert.Equal((ushort)0xffff, variable.ResultType.Length);
        var column = State(Varchar(1), [Argument(Varchar(9)), Column(Max())], [Varchar(9), Max()]);
        Run(IntrinsicCallbackKind.StringAggregate, column);
        Assert.Equal([8733, 8734], Numbers(column));
    }

    [Theory]
    [InlineData(IntrinsicCallbackKind.ApproximateDistinctAccumulate, 0xc00, 1)]
    [InlineData(IntrinsicCallbackKind.HeavyHitterMerge, 8, 1)]
    [InlineData(IntrinsicCallbackKind.ApproximatePercentileMerge, 0x1f40, 1)]
    [InlineData(IntrinsicCallbackKind.HeavyHitterAccumulate, 8, 0)]
    [InlineData(IntrinsicCallbackKind.RandomSampleAccumulate, 0xffff, 0)]
    [InlineData(IntrinsicCallbackKind.ApproximateDistinctSketches, 0xc00, 0)]
    [InlineData(IntrinsicCallbackKind.VectorCombine, 0x1f40, 0)]
    [InlineData(IntrinsicCallbackKind.UnlimitedResult, 0xffff, 0)]
    public void BinaryStatesAreNotTrimmed(IntrinsicCallbackKind kind, int length, int flags)
    {
        var state = State(T(TdsTypeCode.VarBinary, 1), Int());
        Run(kind, state);
        Assert.Equal((ushort)length, state.ResultType.Length);
        Assert.Equal((byte)(flags | 2), state.ResultType.Flags);
    }

    [Fact]
    public void VectorResultsAndProperties()
    {
        var normalize = State(T(TdsTypeCode.VarBinary, 1), T(TdsTypeCode.VarBinary, 16, dword4: 0xff));
        Run(IntrinsicCallbackKind.VectorNormalize, normalize);
        Assert.Equal((0xffu, (ushort)16, (byte)0), (normalize.ResultType.Dword4, normalize.ResultType.Length, normalize.ResultType.Flags));
        var converted = State(T(TdsTypeCode.VarBinary, 1), T(TdsTypeCode.VarBinary, 16));
        Run(IntrinsicCallbackKind.VectorConvertAverage, converted);
        Assert.Equal((byte)2, converted.ResultType.Flags);
        var histogram = State(T(TdsTypeCode.VarBinary, 1), Int());
        Run(IntrinsicCallbackKind.HistogramBuild, histogram);
        Assert.Equal((byte)2, histogram.ResultType.Flags);
        Assert.True(Run(IntrinsicCallbackKind.VectorProperty, State(Int(), T(TdsTypeCode.VarBinary, 16, dword4: 0xff))));
        var other = State(Int(), T(TdsTypeCode.VarBinary, 16));
        Assert.True(Run(IntrinsicCallbackKind.VectorProperty, other));
        Assert.Equal([8116], Numbers(other));
        Assert.False(Run(IntrinsicCallbackKind.VectorProperty, State(Int(), [Argument(Int())], [Int()], false)));
    }

    [Fact]
    public void BitmapProbeConvertsItsOperandToBigInteger()
    {
        var state = State(Int(), [Argument(Int())], [Varchar(10)]);
        Run(IntrinsicCallbackKind.BitmapProbe, state);
        Assert.Equal(TdsTypeCode.BigInt, state.Operands[0].Type.Xvt);
        Assert.Equal((byte)0, state.Operands[0].CharacterFlag);
    }

    [Theory]
    [InlineData(IntrinsicCallbackKind.LedgerTreeAggregate, 32, false, 0)]
    [InlineData(IntrinsicCallbackKind.LedgerTreeAggregate, 16, true, 536)]
    [InlineData(IntrinsicCallbackKind.LedgerTreeAggregate, 0xffff, true, 536)]
    [InlineData(IntrinsicCallbackKind.LedgerTreeFinalize, 16, false, 0)]
    [InlineData(IntrinsicCallbackKind.LedgerTreeFinalize, 0xffff, true, 536)]
    [InlineData(IntrinsicCallbackKind.LedgerObjectHash, 0xffff, false, 0)]
    [InlineData(IntrinsicCallbackKind.LedgerObjectHash, 16, true, 536)]
    public void LedgerHashesCheckTheirInput(IntrinsicCallbackKind kind, int length, bool refused, int number)
    {
        var source = T(TdsTypeCode.VarBinary, length);
        var raised = State(T(TdsTypeCode.VarBinary, 1), source);
        Assert.True(Run(kind, raised));
        Assert.Equal(number == 0 ? [] : new[] { number }, Numbers(raised));
        Assert.Equal((ushort)32, raised.ResultType.Length);
        Assert.Equal(!refused, Run(kind, State(T(TdsTypeCode.VarBinary, 1), [Argument(source)], [source], false)));
    }
}
