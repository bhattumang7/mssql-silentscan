using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;
using System.Buffers.Binary;
using System.Text;

namespace SilentScan.Tests.Optimizer;

public sealed class LikeEstimationTests
{
    private const double NullFraction = 0.2;
    private const double Equality = 0.25;
    private const double Guess = (double)0.09f;

    private static readonly SqlType Insensitive = Varchar("SQL_Latin1_General_CP1_CI_AS");
    private static readonly SqlType Binary = Varchar("Latin1_General_100_BIN2");
    private static readonly SqlType WideBinary = new(SqlTypeCategory.NVarChar, Length: 20, Collation: new Collation("Latin1_General_100_BIN2"));

    private static SqlType Varchar(string collation) => new(SqlTypeCategory.VarChar, Length: 20, Collation: new Collation(collation));

    private static byte[] SummaryStream(bool wide = false, uint keptLength = 10, ulong mask = 2)
    {
        const int categoryBase = 0x40 + 0x144 + 8 + 16;
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(new byte[categoryBase]);
        writer.Write((byte)0xff);
        writer.Write(1);
        writer.Write(0u);
        writer.Write(100u);
        writer.Write(0u);
        writer.Write(keptLength);
        writer.Write(keptLength);
        writer.Write(new byte[8]);
        const string characters = "abacb1";
        writer.Write((uint)characters.Length);
        writer.Write(wide ? Encoding.Unicode.GetBytes(characters) : Encoding.ASCII.GetBytes(characters));
        writer.Write(4u);
        Node(writer, 0x40, 0, 0);
        Node(writer, 0x80 | 3, 0, 2);
        Node(writer, 0x80 | 2, 2, 2);
        Node(writer, 5, 4, 2);
        writer.Flush();
        var bytes = buffer.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(0x18), bytes.Length);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(0x20), bytes.Length - 0x40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x40), 7);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x40 + 0x144), mask);
        return bytes;
    }

    private static void Node(BinaryWriter writer, int flag, int offset, int length)
    {
        writer.Write((byte)flag);
        writer.Write((uint)((offset << 8) | length));
    }

    private static CatalogStatisticsInfo Statistics(byte[]? stream) => new("ST", false, false, ["S"], StatsStreamRaw: stream);

    private static CardinalityModelOptions Options(CardinalityEstimator estimator, int level) =>
        estimator == CardinalityEstimator.New
            ? CardinalityModelOptions.New(level == 0 ? 160 : level)
            : CardinalityModelOptions.Legacy(level == 0 ? 110 : level);

    private static CatalogStatisticsInfo WithAverageLength(double length, byte[]? stream) =>
        Statistics(stream) with { DensityVectorRaw = [new CatalogDensityVectorEntry(["S"], 0.01, length)] };

    private static double Estimate(
        string pattern,
        SqlType type,
        CatalogStatisticsInfo? statistics,
        bool isNot = false,
        string? escape = null,
        CardinalityEstimator estimator = CardinalityEstimator.New,
        int level = 0,
        double? uniqueKeyRows = null) =>
        LikeEstimation.Estimate(
            new LikeEstimation.Predicate(pattern, isNot, escape is null ? null : new ScaConst(escape, null, false)),
            statistics,
            new LikeEstimation.Column(type, NullFraction, 100.0, uniqueKeyRows),
            Options(estimator, level),
            _ => Equality);

    [Fact]
    public void PatternWithoutWildcardIsAnEqualityOnTheUnescapedLiteral()
    {
        var literals = new List<string>();
        var result = LikeEstimation.Estimate(
            new LikeEstimation.Predicate("a!%b", false, new ScaConst("!", null, false)),
            Statistics(SummaryStream()),
            new LikeEstimation.Column(Insensitive, NullFraction, 100.0, null),
            CardinalityModelOptions.New(),
            literal =>
            {
                literals.Add(literal);
                return Equality;
            });

        Assert.Equal(Equality, result);
        Assert.Equal(["a%b"], literals);
        Assert.Equal(1.0 - Equality - NullFraction, Estimate("ab", Insensitive, null, isNot: true), 12);
    }

    [Fact]
    public void PercentOnlyPatternKeepsTheNonNullRows() =>
        Assert.Equal(1.0 - NullFraction, Estimate("%%", Insensitive, null), 12);

    [Theory]
    [InlineData("%ab", Guess)]
    [InlineData("ab%", 0.3 * 0.3)]
    [InlineData("ab%c", 0.3 * 0.3 * (double)0.09f)]
    public void WithoutStatisticsThePatternIsGuessed(string pattern, double expected) =>
        Assert.Equal(expected, Estimate(pattern, Insensitive, null), 7);

    [Theory]
    [InlineData("a%", 0.05)]
    [InlineData("A%", 0.05)]
    [InlineData("%1", 0.05)]
    [InlineData("a_", 0.05)]
    [InlineData("[ab]%", 0.10)]
    [InlineData("[^a]%", 0.05)]
    [InlineData("zz%", 0.001)]
    public void SummaryAnswersEveryWildcardShape(string pattern, double expected) =>
        Assert.Equal(expected, Estimate(pattern, Insensitive, Statistics(SummaryStream())), 12);

    [Fact]
    public void NegatedPatternCountsTheOtherSummaryNodes() =>
        Assert.Equal(0.05, Estimate("a%", Insensitive, Statistics(SummaryStream()), isNot: true), 12);

    [Fact]
    public void BinaryCollationComparesBytes() =>
        Assert.Equal(0.001, Estimate("A%", Binary, Statistics(SummaryStream())), 12);

    [Fact]
    public void WideBinarySummaryIsWalkedInCharacterUnits() =>
        Assert.Equal(0.05, Estimate("a%", WideBinary, Statistics(SummaryStream(wide: true))), 12);

    [Fact]
    public void BracketSetCountsAsOneCharacterAgainstTheKeptLength() =>
        Assert.Equal(0.10, Estimate("[abcd]%", Insensitive, Statistics(SummaryStream(keptLength: 2))), 12);

    [Fact]
    public void PatternTheSummaryCannotAnswerAndWithoutPrefixIsTheLikeGuess() =>
        Assert.Equal(Guess, Estimate("%abc", Insensitive, Statistics(SummaryStream(keptLength: 2))), 12);

    [Fact]
    public void PatternTheSummaryCannotAnswerAndWithPrefixNeedsAHistogram() =>
        Assert.Throws<UnmodeledEstimateException>(() => Estimate("abc%", Insensitive, Statistics(SummaryStream(keptLength: 2))));

    [Fact]
    public void EscapeClauseLeavesTheSummaryUnused()
    {
        Assert.Equal(Guess, Estimate("%a!%", Insensitive, Statistics(SummaryStream()), escape: "!"), 12);
        Assert.Equal(1.0 - Guess - NullFraction, Estimate("%a!%", Insensitive, Statistics(SummaryStream()), isNot: true, escape: "!"), 12);
        Assert.Throws<UnmodeledEstimateException>(() => Estimate("a!%%", Insensitive, Statistics(SummaryStream()), escape: "!"));
    }

    [Fact]
    public void StatisticsWithoutSummaryUseTheLikeGuessForAPatternWithoutPrefix()
    {
        Assert.Equal(Guess, Estimate("%a", Insensitive, Statistics(SummaryStream(mask: 1))), 12);
        Assert.Equal(Guess, Estimate("%a", Varchar("Latin1_General_100_BIN2_UTF8"), Statistics(null)), 12);
        Assert.Equal(Guess, Estimate("%1", new SqlType(SqlTypeCategory.Int), Statistics(null)), 12);
    }

    [Fact]
    public void UnreadStatisticsStreamIsDeclined() =>
        Assert.Throws<UnmodeledEstimateException>(() => Estimate("%a", Insensitive, Statistics(null)));

    [Fact]
    public void UnrecognizedStatisticsStreamIsDeclined() =>
        Assert.Throws<UnmodeledEstimateException>(() => Estimate("%a", Insensitive, Statistics([1, 2, 3])));

    [Theory]
    [InlineData("Latin1_General_CI_AS")]
    [InlineData("Japanese_CI_AS")]
    public void SummaryUnderAnUnavailableSortOrderIsDeclined(string collation) =>
        Assert.Throws<UnmodeledEstimateException>(() => Estimate("a%", Varchar(collation), Statistics(SummaryStream())));

    [Fact]
    public void WideSummaryUnderALinguisticCollationIsDeclined() =>
        Assert.Throws<UnmodeledEstimateException>(() => Estimate(
            "a%",
            new SqlType(SqlTypeCategory.NVarChar, Length: 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS")),
            Statistics(SummaryStream(wide: true))));

    [Fact]
    public void SingleMemberSetsAloneAreDeclined() =>
        Assert.Throws<UnmodeledEstimateException>(() => Estimate("[a]b", Insensitive, Statistics(SummaryStream())));

    [Fact]
    public void LegacyEstimatorUsesTheSummary() =>
        Assert.Equal(0.05, Estimate("a%", Insensitive, Statistics(SummaryStream()), estimator: CardinalityEstimator.Legacy), 12);

    [Fact]
    public void LegacyPatternWithoutWildcardIsAnsweredByTheSummary()
    {
        Assert.Equal(0.001, Estimate("zz", Insensitive, Statistics(SummaryStream()), estimator: CardinalityEstimator.Legacy), 12);
        Assert.Equal(Equality, Estimate("zz", Insensitive, Statistics(SummaryStream(mask: 1)), estimator: CardinalityEstimator.Legacy), 12);
        Assert.Equal(Equality, Estimate("zz", Insensitive, Statistics(SummaryStream()), escape: "!", estimator: CardinalityEstimator.Legacy), 12);
        Assert.Equal(Equality, Estimate("zz", Insensitive, Statistics(SummaryStream())), 12);
    }

    [Theory]
    [InlineData(50.0, 0.02)]
    [InlineData(0.5, 1.0)]
    public void LegacyPatternWithoutWildcardOnAUniqueColumnKeepsOneRow(double rows, double expected) =>
        Assert.Equal(expected, Estimate("zz", Insensitive, Statistics(SummaryStream()), estimator: CardinalityEstimator.Legacy, uniqueKeyRows: rows), 12);

    [Theory]
    [InlineData("%abc", (double)0.09f / 3 * 1.6094379124341003)]
    [InlineData("%abc%de%", (double)0.09f / 5 * 3 * 1.6094379124341003)]
    [InlineData("a_c", (double)0.09f / 2 * 1.6094379124341003)]
    [InlineData("[ab]cd%", (double)0.09f / 5 * 1.6094379124341003)]
    [InlineData("a[b-d]%x", (double)0.09f / 6 * 1.6094379124341003)]
    [InlineData("_", 1.0 * (double)0.09f)]
    [InlineData("%_%", 1.0)]
    [InlineData("%abcdefghijklmnopqrstu", 0.0)]
    public void LegacyGuessUsesConstantLengthDegreeAndAverageLength(string pattern, double expected) =>
        Assert.Equal(expected, Estimate(pattern, Insensitive, WithAverageLength(5.7, SummaryStream(mask: 1)), estimator: CardinalityEstimator.Legacy), 7);

    [Fact]
    public void LegacyGuessHalvesTheMaximumLengthWhenTheAverageIsZero() =>
        Assert.Equal(
            (double)0.09f / 3 * Math.Log(10),
            Estimate("%abc", Insensitive, WithAverageLength(0.0, SummaryStream(mask: 1)), estimator: CardinalityEstimator.Legacy),
            7);

    [Fact]
    public void LegacyGuessTakesTheDeclaredLengthOfAFixedColumn()
    {
        var fixedColumn = new SqlType(SqlTypeCategory.Char, Length: 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        Assert.Equal((double)0.09f / 3 * Math.Log(20), Estimate("%abc", fixedColumn, Statistics(SummaryStream(mask: 1)), estimator: CardinalityEstimator.Legacy), 7);
    }

    [Fact]
    public void LegacyGuessIsNegatedForNotLike() =>
        Assert.Equal(
            1.0 - ((double)0.09f / 3 * Math.Log(5)) - NullFraction,
            Estimate("%abc", Insensitive, WithAverageLength(5.0, SummaryStream(mask: 1)), isNot: true, estimator: CardinalityEstimator.Legacy),
            7);

    [Fact]
    public void LegacyGuessWithoutDensityVectorIsDeclined() =>
        Assert.Throws<UnmodeledEstimateException>(() => Estimate("%abc", Insensitive, Statistics(SummaryStream(mask: 1)), estimator: CardinalityEstimator.Legacy));

    [Theory]
    [InlineData("Latin1_General_100_BIN2", "a", "a  ", 0)]
    [InlineData("Latin1_General_100_BIN2", "a", "a\t", 1)]
    [InlineData("Latin1_General_100_BIN2", "B", "a", -1)]
    [InlineData("Latin1_General_100_BIN2", "\u0100", "\u00ff", 1)]
    [InlineData("Latin1_General_BIN", "a", "a\t", -1)]
    [InlineData("Latin1_General_BIN", "a\u0100", "a\u00ff", -1)]
    [InlineData("Latin1_General_BIN", "\u0100", "\u00ff", 1)]
    [InlineData("Latin1_General_BIN", "ab ", "ab", 0)]
    public void WideBinaryStringsCompareByCodeUnit(string collation, string left, string right, int expected)
    {
        var type = new SqlType(SqlTypeCategory.NVarChar, Length: 20, Collation: new Collation(collation));
        Assert.Equal(expected, Math.Sign(EngineSqlSortOrder.CompareStrings(type, left, right)));
        Assert.True(EngineSqlSortOrder.EqualityOnStringLiteralIsModelled(type, left));
    }

    [Fact]
    public void WideBinarySurrogatesAreDeclined()
    {
        Assert.False(EngineSqlSortOrder.EqualityOnStringLiteralIsModelled(WideBinary, "\ud83d\ude00"));
        Assert.Throws<UnmodeledEstimateException>(() => EngineSqlSortOrder.CompareStrings(WideBinary, "\ud83d\ude00", "a"));
    }

    [Theory]
    [InlineData("Latin1_General_CI_AS", "a!%%")]
    [InlineData("Japanese_CI_AS", "a[bc]!%%")]
    public void PrefixWithoutComputableBoundsIsDeclined(string collation, string pattern) =>
        Assert.Contains(
            "LikeRangeStart and LikeRangeEnd bounds",
            Assert.Throws<UnmodeledEstimateException>(() => Estimate(pattern, Varchar(collation), Statistics(SummaryStream()), escape: "!")).Message,
            StringComparison.Ordinal);

    [Theory]
    [InlineData("ab%", null, new byte[] { 0x61, 0x61, 0xff }, new byte[] { 0x61, 0x63, 0 })]
    [InlineData("a!%%", '!', new byte[] { 0x61, 0x24, 0xff, 0xff }, new byte[] { 0x61, 0x26, 0, 0 })]
    public void BinaryBoundsStepTheLastPrefixByte(string pattern, char? escape, byte[] low, byte[] high)
    {
        Assert.True(LikeRangeBounds.TryCompute(pattern, escape, EngineSqlSortOrder.BinarySortId, out var bounds));
        Assert.Equal(low, bounds.Low);
        Assert.Equal(high, bounds.High);
    }

    [Fact]
    public void SortOrderBoundsUseTheNeighbouringWeights()
    {
        Assert.True(LikeRangeBounds.TryCompute("ab%c", null, 52, out var bounds));
        Assert.True(EngineSqlSortOrder.TryGet(52, out var order));
        Assert.Equal(4, bounds.Low!.Length);
        Assert.Equal(new byte[] { 0xfe, 0xfe }, bounds.Low[2..]);
        Assert.True(order.CompareStrings(bounds.Low[..2], "ab"u8.ToArray()) < 0);
        Assert.Equal(0, order.CompareStrings(bounds.High!, "ac"u8.ToArray()));
    }

    [Fact]
    public void PatternWithoutLiteralPrefixHasNoBounds()
    {
        Assert.True(LikeRangeBounds.TryCompute("%a", null, 52, out var bounds));
        Assert.Null(bounds.Low);
        Assert.Null(bounds.High);
    }

    [Theory]
    [InlineData("\u00e9%", 52)]
    [InlineData("a%", 99)]
    public void UnsupportedBoundsAreReported(string pattern, int sortId) =>
        Assert.False(LikeRangeBounds.TryCompute(pattern, null, sortId, out _));

    [Theory]
    [InlineData("a[b]%", new byte[] { 0x61, 0x61, 0xff, 0xff, 0xff }, new byte[] { 0x61, 0x63, 0, 0, 0 })]
    [InlineData("[b-d]%", new byte[] { 0x61, 0xff, 0xff, 0xff, 0xff, 0xff }, new byte[] { 0x65, 0, 0, 0, 0, 0 })]
    [InlineData("a[db]%", new byte[] { 0x61, 0x61, 0xff, 0xff, 0xff, 0xff }, new byte[] { 0x61, 0x65, 0, 0, 0, 0 })]
    [InlineData("a[^b]%", new byte[] { 0x60, 0xff, 0xff, 0xff, 0xff, 0xff }, new byte[] { 0x62, 0, 0, 0, 0, 0 })]
    public void SetsInThePrefixWidenTheBounds(string pattern, byte[] low, byte[] high)
    {
        Assert.True(LikeRangeBounds.TryCompute(pattern, null, EngineSqlSortOrder.BinarySortId, out var bounds));
        Assert.Equal(low, bounds.Low);
        Assert.Equal(high, bounds.High);
    }

    [Theory]
    [InlineData("ab%", EngineSqlSortOrder.WideBinary2SortId, "aa\uffff", "ac")]
    [InlineData("ab%", EngineSqlSortOrder.WideBinarySortId, "ab", "a\u0162")]
    [InlineData("a[cb]%", EngineSqlSortOrder.WideBinarySortId, "ab", "a\u0163")]
    [InlineData("a[b]%", EngineSqlSortOrder.WideBinarySortId, "ab", "a\u0162")]
    [InlineData("[b-d]%", EngineSqlSortOrder.WideBinarySortId, "b", "e")]
    public void UnicodeBinaryBoundsFollowTheCollationKind(string pattern, int sortId, string low, string high)
    {
        var bounds = LikeRangeBounds.ComputeWide(pattern, null, sortId);
        Assert.Equal(low, bounds.Low);
        Assert.Equal(high, bounds.High);
    }

    [Theory]
    [InlineData("ab", "a", "ac", 0.5)]
    [InlineData("b", "a", "c", 0.5)]
    [InlineData("d", "b", "c", 1.0)]
    [InlineData("a", "b", "c", 0.0)]
    public void LegacyInterpolationComparesTheKeyBytes(string value, string low, string high, double expected)
    {
        Assert.True(EngineSqlSortOrder.TryInterpolateLegacy(
            EngineSqlSortOrder.BinarySortId,
            Encoding.ASCII.GetBytes(low),
            Encoding.ASCII.GetBytes(value),
            Encoding.ASCII.GetBytes(high),
            out var fraction));
        Assert.Equal(expected, fraction, 12);
    }

    [Fact]
    public void LegacyRangeFiltersTheStepsTheBoundsCross()
    {
        var statistics = Statistics(null) with
        {
            HistogramStepsRaw =
            [
                new CatalogHistogramStep("a", "a", 0, 10, 0, 1),
                new CatalogHistogramStep("c", "c", 40, 10, 4, 10),
                new CatalogHistogramStep("e", "e", 30, 10, 3, 10),
            ],
        };
        var bounds = new LikeRangeBounds.Bounds("a"u8.ToArray(), "c"u8.ToArray());
        Assert.Equal(50.0 / 100.0, LikeLegacyRangeFilter.Selectivity(statistics, bounds, EngineSqlSortOrder.BinarySortId, 20, 100.0), 12);
    }

    [Fact]
    public void PrefixThatMatchesNoRowsHasNoSelectivity()
    {
        var statistics = Statistics(SummaryStream()) with
        {
            HistogramStepsRaw =
            [
                new CatalogHistogramStep("a", "a", 0, 10, 0, 1),
                new CatalogHistogramStep("c", "c", 40, 10, 4, 10),
                new CatalogHistogramStep("e", "e", 30, 10, 3, 10),
            ],
        };
        Assert.Equal(0.0, Estimate("z!%%", Insensitive, statistics, escape: "!"), 12);
    }

    [Fact]
    public void EscapeThatIsNotOneCharacterIsDeclined() =>
        Assert.Throws<UnmodeledEstimateException>(() => Estimate("a%", Insensitive, null, escape: "!!"));
}
