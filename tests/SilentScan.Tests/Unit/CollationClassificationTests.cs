using System.Text.RegularExpressions;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class CollationClassificationTests
{
    private static TypeInfo Of(byte xvt, int collationWord) => new(xvt, 0, 20, 0, 0, collationWord);

    private static int Word(string name)
    {
        Assert.True(CollationWords.TryGet(name, out var word));
        return word;
    }

    [Theory]
    [InlineData("Latin1_General_BIN", true, false)]
    [InlineData("Latin1_General_BIN2", false, true)]
    [InlineData("Latin1_General_CI_AS", false, false)]
    [InlineData("Latin1_General_100_BIN2_UTF8", false, true)]
    public void BinarySorts_ReadTheBitsOfTheCollationWordForUnicodeTypes(string name, bool binaryOne, bool binaryTwo)
    {
        var type = Of(TdsTypeCode.NVarChar, Word(name));
        Assert.Equal(binaryOne, CollationClassification.IsBinarySortOne(type));
        Assert.Equal(binaryTwo, CollationClassification.IsBinarySortTwo(type));
    }

    [Fact]
    public void IsWindowsSort_IsFalseForBinaryCollationsAndTrueForTheRest()
    {
        Assert.True(CollationClassification.IsWindowsSort(Of(TdsTypeCode.NVarChar, Word("Latin1_General_CI_AS"))));
        Assert.False(CollationClassification.IsWindowsSort(Of(TdsTypeCode.NVarChar, Word("Latin1_General_BIN"))));
        Assert.False(CollationClassification.IsWindowsSort(Of(TdsTypeCode.NVarChar, Word("Latin1_General_BIN2"))));
        Assert.True(CollationClassification.IsWindowsSort(Of(TdsTypeCode.VarChar, Word("Latin1_General_CI_AS"))));
        Assert.False(CollationClassification.IsWindowsSort(Of(TdsTypeCode.VarChar, Word("Latin1_General_BIN"))));
    }

    [Fact]
    public void IsNativeSort_IsTrueOnlyForNonUnicodeStringsUnderASqlSortOrder()
    {
        var sql = Word("SQL_Latin1_General_CP1_CI_AS");
        Assert.True(CollationClassification.IsNativeSort(Of(TdsTypeCode.VarChar, sql)));
        Assert.True(CollationClassification.IsNativeSort(Of(TdsTypeCode.SqlChar, sql)));
        Assert.True(CollationClassification.IsNativeSort(Of(TdsTypeCode.Text, sql)));
        Assert.False(CollationClassification.IsNativeSort(Of(TdsTypeCode.NVarChar, sql)));
        Assert.False(CollationClassification.IsNativeSort(Of(TdsTypeCode.SqlInt, sql)));
        Assert.False(CollationClassification.IsNativeSort(Of(TdsTypeCode.VarChar, Word("Latin1_General_CI_AS"))));
    }

    [Fact]
    public void SqlSortOrders_AreNeitherWindowsNorBinaryForNonUnicodeStrings()
    {
        var type = Of(TdsTypeCode.VarChar, Word("SQL_Latin1_General_CP1_CI_AS"));
        Assert.False(CollationClassification.IsWindowsSort(type));
        Assert.False(CollationClassification.IsBinarySortOne(type));
        Assert.False(CollationClassification.IsBinarySortTwo(type));
    }

    [Theory]
    [InlineData("Latin1_General_CI_AS", 1252)]
    [InlineData("Japanese_CI_AS", 932)]
    [InlineData("Latin1_General_100_BIN2_UTF8", 65001)]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", 1252)]
    [InlineData("Chinese_PRC_CI_AS", 936)]
    public void CodePageOfCollation_MapsTheWordToTheCodePage(string name, int expected) =>
        Assert.Equal(expected, CollationClassification.CodePageOfCollation(Word(name)));

    [Fact]
    public void BinarySorts_AgreeWithTheCollationNameForEveryCollationOnUnicodeTypes()
    {
        var mismatches = new List<string>();
        foreach (var name in AllNames())
        {
            var type = Of(TdsTypeCode.NVarChar, Word(name));
            var binaryOne = Regex.IsMatch(name, "_BIN(?!2)", RegexOptions.CultureInvariant);
            var binaryTwo = name.Contains("_BIN2", StringComparison.Ordinal);
            if (CollationClassification.IsBinarySortOne(type) != binaryOne || CollationClassification.IsBinarySortTwo(type) != binaryTwo)
            {
                mismatches.Add(name);
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(", ", mismatches.Take(20)));
    }

    private static IEnumerable<string> AllNames()
    {
        using var stream = typeof(CollationWords).Assembly.GetManifestResourceStream("SilentScan.Core.Optimizer.Ir.CollationWords.csv")!;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { Length: > 0 } line)
        {
            yield return line[..line.IndexOf(',', StringComparison.Ordinal)];
        }
    }
}
