using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class IgnoreCaseComparisonTests
{
    private sealed class Comparison : IgnoreCaseComparison
    {
        public List<string> Calls { get; } = [];

        public int SortResult { get; init; } = 2;

        public byte[] Weights { get; } = Table();

        public byte[] Special { get; } = new byte[96];

        private static byte[] Table()
        {
            var table = new byte[96];
            for (var i = 0; i < table.Length; i++)
            {
                var c = (char)(i + ' ');
                table[i] = (byte)(char.ToUpperInvariant(c) - ' ');
            }

            return table;
        }

        protected override AsciiWeightTable WeightsOfVersion(int version) => new(Weights, Special);

        protected override int CompareThroughSortManager(uint locale, int flags, int version, string first, int firstLength, string second, int secondLength)
        {
            Calls.Add($"sort {locale} {flags} {version} {firstLength} {secondLength}");
            return SortResult;
        }

        protected override int CompareThroughFastSortManager(int flags, int version, string first, int firstLength, string second, int secondLength)
        {
            Calls.Add($"fast {flags} {version} {firstLength} {secondLength}");
            return SortResult;
        }
    }

    private const int EnglishWord = 0x1000 | 8;

    private static TypeInfo Of(byte xvt, int word) => new(xvt, 0, 0, 0, 0, word);

    [Theory]
    [InlineData("abc", "ABC", 2)]
    [InlineData("abc", "abd", 1)]
    [InlineData("abd", "abc", 3)]
    [InlineData("ab", "ab  ", 2)]
    [InlineData("ab  ", "ab", 2)]
    [InlineData("ab", "abc", 1)]
    [InlineData("abc", "ab", 3)]
    [InlineData("", "", 2)]
    public void EnglishComparisonPadsWithSpaces(string first, string second, int expected) =>
        Assert.Equal(expected, new Comparison().CompareEnglishIgnoringCase(1, 0, first, first.Length, second, second.Length));

    [Fact]
    public void LengthOfMinusOneStopsAtTheTerminator() =>
        Assert.Equal(2, new Comparison().CompareEnglishIgnoringCase(1, 0, "a\0z", -1, "A", -1));

    [Fact]
    public void NegativeFlagsReturnEqualWhenTheFirstStringEnds() =>
        Assert.Equal(2, new Comparison().CompareEnglishIgnoringCase(-1, 0, "a", 1, "ab", 2));

    [Theory]
    [InlineData("é", "a")]
    [InlineData("a", "é")]
    [InlineData("é", "")]
    [InlineData("", "é")]
    public void CharactersOutsideTheTableUseTheSortManager(string first, string second)
    {
        var comparison = new Comparison();
        comparison.CompareEnglishIgnoringCase(1, 1, first, first.Length, second, second.Length);
        Assert.Equal([$"fast 1 1 {first.Length} {second.Length}"], comparison.Calls);
    }

    [Theory]
    [InlineData("a", "b")]
    [InlineData("a", "")]
    [InlineData("", "a")]
    public void SpecialCharactersUseTheSortManagerWhenTheyDecide(string first, string second)
    {
        var comparison = new Comparison();
        comparison.Special['a' - ' '] = 1;
        comparison.CompareEnglishIgnoringCase(1, 0, first, first.Length, second, second.Length);
        Assert.Single(comparison.Calls);
    }

    [Fact]
    public void SpecialCharactersOfEqualWeightDoNotUseTheSortManager()
    {
        var comparison = new Comparison();
        comparison.Special['a' - ' '] = 1;
        Assert.Equal(2, comparison.CompareEnglishIgnoringCase(1, 0, "a", 1, "A", 1));
        Assert.Empty(comparison.Calls);
    }

    [Fact]
    public void WeightVersionBeyondTheThirdTableThrows() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Comparison().CompareEnglishIgnoringCase(1, 3, "a", 1, "a", 1));

    [Fact]
    public void EnglishLocaleWithTheCaseBitTakesTheTableRoute()
    {
        var comparison = new Comparison();
        Assert.True(comparison.AreEqualIgnoringCase(EnglishWord, "abc", 6, "ABC", 6));
        Assert.False(comparison.AreEqualIgnoringCase(EnglishWord, "abc", 6, "ABD", 6));
        Assert.Empty(comparison.Calls);
    }

    [Theory]
    [InlineData(8, 2, "sort 1033 1 0 1 1", true)]
    [InlineData(0x1000 | 0x10000 | 9, 2, "sort 1034 1 0 1 1", true)]
    [InlineData(0x1000 | 5, 2, "sort 1030 1 0 1 1", true)]
    [InlineData(0x2000 | 8 | (2 << 17), 3, "sort 1033 3 2 1 1", false)]
    public void OtherCollationsGoToTheSortManager(int word, int result, string call, bool equal)
    {
        var comparison = new Comparison { SortResult = result };
        Assert.Equal(equal, comparison.AreEqualIgnoringCase(word, "a", 2, "a", 2));
        Assert.Equal([call], comparison.Calls);
    }

    [Fact]
    public void MissingSortManagerIsNotEqual() =>
        Assert.False(new Comparison { SortResult = 0 }.AreEqualIgnoringCase(8, "a", 2, "a", 2));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0x1000, 1)]
    [InlineData(0x2000, 2)]
    [InlineData(0x4000, 0x10000)]
    [InlineData(0x8000, 0x20000)]
    [InlineData(0x200, 8)]
    [InlineData(0xf200, 0x3000b)]
    public void ComparisonFlagsFollowTheCollationBits(int word, int expected) =>
        Assert.Equal(expected, IgnoreCaseComparison.ComparisonFlags(Of(TdsTypeCode.NVarChar, word)));

    [Fact]
    public void SortIdRowSuppliesLocaleAndFlagsForNonUnicodeTypesOnly()
    {
        var word = 52 << 24;
        Assert.Equal(1033u, IgnoreCaseComparison.LocaleOf(Of(TdsTypeCode.VarChar, word)));
        Assert.Equal(0u, IgnoreCaseComparison.LocaleOf(Of(TdsTypeCode.NVarChar, word)));
        Assert.Equal(0x30001, IgnoreCaseComparison.ComparisonFlags(Of(TdsTypeCode.VarChar, word)));
        Assert.Equal(0, IgnoreCaseComparison.ComparisonFlags(Of(TdsTypeCode.NVarChar, word)));
    }

    [Fact]
    public void LocaleBeyondTheTableThrows() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => IgnoreCaseComparison.LocaleOf(Of(TdsTypeCode.NVarChar, 101)));

    [Theory]
    [InlineData(TdsTypeCode.NVarChar, 0x800, true)]
    [InlineData(TdsTypeCode.NVarChar, 0x10000, true)]
    [InlineData(TdsTypeCode.NVarChar, 0, false)]
    [InlineData(TdsTypeCode.VarChar, 52 << 24, false)]
    [InlineData(TdsTypeCode.VarChar, 50 << 24, true)]
    [InlineData(TdsTypeCode.VarChar, 0x800, true)]
    [InlineData(TdsTypeCode.SqlInt, 50 << 24, true)]
    [InlineData(TdsTypeCode.SqlInt, 52 << 24, false)]
    public void AnyBinarySortReadsTheSortRowOrTheWord(byte xvt, int word, bool expected) =>
        Assert.Equal(expected, IgnoreCaseComparison.HasAnyBinarySort(Of(xvt, word)));
}
