using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Rules;

public sealed class ConversionModelTests
{
    private static readonly Collation Windows = new("Latin1_General_100_CI_AS");

    private static SqlType Text(SqlTypeCategory category, int length, Collation? collation) => new(category, Length: length, Collation: collation);

    private static ConvertSeek? Explicit(SqlType column, SqlType target) => ConversionModel.ExplicitConvert(column, target)?.Seek;

    [Theory]
    [InlineData("Latin1_General_100_CI_AS", 10, 10, ConvertSeek.Dynamic)]
    [InlineData("Latin1_General_100_CI_AS", 10, 20, ConvertSeek.Dynamic)]
    [InlineData("Latin1_General_100_CI_AS", 10, 9, ConvertSeek.Scan)]
    [InlineData("Latin1_General_100_BIN2", 10, 10, ConvertSeek.Dynamic)]
    [InlineData("Latin1_General_BIN", 10, 10, ConvertSeek.Dynamic)]
    [InlineData("SQL_Latin1_General_CP437_BIN", 10, 10, ConvertSeek.Dynamic)]
    [InlineData("SQL_Latin1_General_CP437_BIN2", 10, 10, ConvertSeek.Scan)]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", 10, 10, ConvertSeek.Scan)]
    public void ExplicitWideningOfACharacterColumn_FollowsTheLengthTermAndTheSortKind(string collation, int sourceLength, int targetLength, ConvertSeek expected)
    {
        var column = Text(SqlTypeCategory.VarChar, sourceLength, new Collation(collation));
        var target = Text(SqlTypeCategory.NVarChar, targetLength, null);

        Assert.Equal(expected, Explicit(column, target));
    }

    [Fact]
    public void ExplicitWideningToAMaxType_NeverKeepsTheSeek()
    {
        var column = Text(SqlTypeCategory.VarChar, 10, Windows);

        Assert.Equal(ConvertSeek.Scan, Explicit(column, new SqlType(SqlTypeCategory.NVarChar, IsMax: true)));
        Assert.Equal(ConvertSeek.Scan, Explicit(column, new SqlType(SqlTypeCategory.VarChar, IsMax: true)));
        Assert.Equal(ConvertSeek.Scan, Explicit(Text(SqlTypeCategory.NVarChar, 10, Windows), new SqlType(SqlTypeCategory.NVarChar, IsMax: true)));
    }

    [Fact]
    public void ExplicitSameFamilyLengthChange_IsADeepTypeConversionAndScans()
    {
        Assert.Equal(ConvertSeek.Scan, Explicit(Text(SqlTypeCategory.VarChar, 10, Windows), Text(SqlTypeCategory.VarChar, 20, null)));
        Assert.Equal(ConvertSeek.Scan, Explicit(Text(SqlTypeCategory.NVarChar, 10, Windows), Text(SqlTypeCategory.NVarChar, 20, null)));
        Assert.Equal(ConvertSeek.Scan, Explicit(new SqlType(SqlTypeCategory.VarBinary, Length: 8), new SqlType(SqlTypeCategory.Binary, Length: 16)));
    }

    [Fact]
    public void ExplicitConversionWithoutAColumnCollation_CannotBeDecided()
    {
        Assert.Null(ConversionModel.ExplicitConvert(Text(SqlTypeCategory.VarChar, 10, null), Text(SqlTypeCategory.NVarChar, 10, null)));
    }

    [Theory]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.SmallInt, ConvertSeek.Dynamic)]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.BigInt, ConvertSeek.Kept)]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.Float, ConvertSeek.Kept)]
    [InlineData(SqlTypeCategory.BigInt, SqlTypeCategory.Float, ConvertSeek.Dynamic)]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.Bit, ConvertSeek.Scan)]
    [InlineData(SqlTypeCategory.Bit, SqlTypeCategory.Int, ConvertSeek.Kept)]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.DateTime, ConvertSeek.Scan)]
    [InlineData(SqlTypeCategory.DateTime, SqlTypeCategory.Date, ConvertSeek.Dynamic)]
    [InlineData(SqlTypeCategory.DateTime, SqlTypeCategory.Time, ConvertSeek.Scan)]
    [InlineData(SqlTypeCategory.DateTimeOffset, SqlTypeCategory.DateTime2, ConvertSeek.Scan)]
    [InlineData(SqlTypeCategory.DateTime2, SqlTypeCategory.DateTimeOffset, ConvertSeek.Kept)]
    [InlineData(SqlTypeCategory.Time, SqlTypeCategory.DateTime2, ConvertSeek.Scan)]
    [InlineData(SqlTypeCategory.UniqueIdentifier, SqlTypeCategory.VarChar, ConvertSeek.Scan)]
    public void ExplicitConversionBetweenNonStringTypes_FollowsComparabilityAndSafeConversion(SqlTypeCategory from, SqlTypeCategory to, ConvertSeek expected)
    {
        var column = new SqlType(from, Length: from == SqlTypeCategory.VarChar ? 10 : null);
        var target = new SqlType(to, Length: to == SqlTypeCategory.VarChar ? 10 : null);

        Assert.Equal(expected, Explicit(column, target));
    }

    [Theory]
    [InlineData("Latin1_General_100_CI_AS", "Latin1_General_100_CI_AS", ConvertSeek.Scan)]
    [InlineData("Latin1_General_100_CI_AI", "Latin1_General_100_CS_AS", ConvertSeek.Dynamic)]
    [InlineData("Latin1_General_100_CI_AS", "Latin1_General_100_CS_AS", ConvertSeek.Scan)]
    [InlineData("Latin1_General_100_BIN2", "Latin1_General_100_CS_AS", ConvertSeek.Scan)]
    public void ExplicitRecollationOfAUnicodeColumn_SeeksOnlyWhenTheCollationWordsMatchAfterNormalisation(string columnCollation, string targetCollation, ConvertSeek expected)
    {
        var column = Text(SqlTypeCategory.NVarChar, 10, new Collation(columnCollation));
        var target = Text(SqlTypeCategory.NVarChar, 10, new Collation(targetCollation));

        Assert.Equal(expected, Explicit(column, target));
    }

    [Fact]
    public void ImplicitConversionOfAWindowsCharacterColumnToUnicode_NeedsARuntimeRange()
    {
        var outcome = ConversionModel.Compare(Text(SqlTypeCategory.VarChar, 20, Windows), Text(SqlTypeCategory.NVarChar, 5, null), comparisonCollation: null);

        Assert.True(outcome is { ColumnConverted: true, Decision: { Seek: ConvertSeek.Dynamic, NeedsRuntimeRange: true } });
    }

    [Fact]
    public void ImplicitConversionOfAnOverlongCharacterColumn_ConvertsToAMaxUnicodeTypeAndScans()
    {
        var outcome = ConversionModel.Compare(Text(SqlTypeCategory.VarChar, 4001, Windows), Text(SqlTypeCategory.NVarChar, 10, null), comparisonCollation: null);

        Assert.Equal(ConvertSeek.Scan, outcome?.Decision?.Seek);
    }

    [Fact]
    public void ImplicitConversionLeavesTheColumnAloneWhenTheOtherSideHasLowerPrecedence()
    {
        var outcome = ConversionModel.Compare(new SqlType(SqlTypeCategory.Int), Text(SqlTypeCategory.VarChar, 10, Windows), comparisonCollation: null);

        Assert.True(outcome is { ColumnConverted: false, ImplicitConversionFails: false });
    }

    [Fact]
    public void TimeAgainstADateBearingType_IsAnOperandClash()
    {
        var outcome = ConversionModel.Compare(new SqlType(SqlTypeCategory.Time), new SqlType(SqlTypeCategory.DateTime2), comparisonCollation: null);

        Assert.True(outcome?.ImplicitConversionFails);
    }

    [Fact]
    public void PrecedenceOrdersTheCharacterFamiliesAsOneComparisonType()
    {
        Assert.Equal(0, ConversionModel.RelativePrecedence(ConversionTables.VarChar, ConversionTables.Char));
        Assert.Equal(0, ConversionModel.RelativePrecedence(ConversionTables.NVarChar, ConversionTables.NChar));
        Assert.True(ConversionModel.RelativePrecedence(ConversionTables.VarChar, ConversionTables.NVarChar) < 0);
        Assert.True(ConversionModel.RelativePrecedence(ConversionTables.Int, ConversionTables.VarChar) > 0);
    }
}
