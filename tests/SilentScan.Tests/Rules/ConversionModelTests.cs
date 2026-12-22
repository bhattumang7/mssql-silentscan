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
    public void ExplicitWideningToAMaxType_KeepsSeekOnlyWhenComparedToMaxOfTheSameType()
    {
        var varcharColumn = Text(SqlTypeCategory.VarChar, 10, Windows);
        var varcharMax = new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: Windows);
        var nvarcharMax = new SqlType(SqlTypeCategory.NVarChar, IsMax: true, Collation: Windows);
        var nvarcharColumn = Text(SqlTypeCategory.NVarChar, 10, Windows);

        Assert.Equal(ConvertSeek.Dynamic, ConversionModel.ExplicitCompare(varcharColumn, varcharMax, varcharMax)?.Seek);
        Assert.Equal(ConvertSeek.Scan, ConversionModel.ExplicitCompare(varcharColumn, varcharMax, varcharColumn)?.Seek);
        Assert.Equal(ConvertSeek.Scan, ConversionModel.ExplicitCompare(varcharColumn, varcharMax, nvarcharMax)?.Seek);
        Assert.Equal(ConvertSeek.Scan, ConversionModel.ExplicitCompare(varcharColumn, nvarcharMax, nvarcharMax)?.Seek);
        Assert.Equal(ConvertSeek.Dynamic, ConversionModel.ExplicitCompare(nvarcharColumn, nvarcharMax, nvarcharMax)?.Seek);

        var varbinaryColumn = new SqlType(SqlTypeCategory.VarBinary, Length: 10);
        var varbinaryMax = new SqlType(SqlTypeCategory.VarBinary, IsMax: true);
        Assert.Equal(ConvertSeek.Dynamic, ConversionModel.ExplicitCompare(varbinaryColumn, varbinaryMax, varbinaryMax)?.Seek);
        Assert.Equal(ConvertSeek.Scan, ConversionModel.ExplicitCompare(varbinaryColumn, varbinaryMax, varbinaryColumn)?.Seek);
    }

    [Theory]
    [InlineData(120, SqlTypeCategory.DateTime, null, SqlTypeCategory.DateTime2, 3, true)]
    [InlineData(120, SqlTypeCategory.DateTime, null, SqlTypeCategory.DateTime2, 2, false)]
    [InlineData(130, SqlTypeCategory.DateTime, null, SqlTypeCategory.DateTime2, 3, false)]
    [InlineData(120, SqlTypeCategory.Time, 2, SqlTypeCategory.DateTime, null, true)]
    [InlineData(120, SqlTypeCategory.Time, 3, SqlTypeCategory.DateTime, null, false)]
    [InlineData(130, SqlTypeCategory.Time, 2, SqlTypeCategory.DateTime, null, false)]
    public void TemporalSafeConvert_FollowsCompatibilityLevel(
        int level, SqlTypeCategory fromCategory, int? fromScale, SqlTypeCategory toCategory, int? toScale, bool expectedSafe)
    {
        var from = ConversionType.From(new SqlType(fromCategory, Scale: fromScale))!.Value;
        var to = ConversionType.From(new SqlType(toCategory, Scale: toScale))!.Value;

        Assert.Equal(expectedSafe, ConversionModel.IsSafeConvert(from, to, level));
    }

    [Theory]
    [InlineData(120, false)]
    [InlineData(130, true)]
    public void VariableTimeToSmallDateTime_CouldLosePrecisionOnlyAt130AndAbove(int level, bool expectedLoss)
    {
        var from = ConversionType.From(new SqlType(SqlTypeCategory.DateTime2, Scale: 0))!.Value;
        var to = ConversionType.From(new SqlType(SqlTypeCategory.SmallDateTime))!.Value;

        Assert.Equal(expectedLoss, ConversionModel.CouldLosePrecision(from, to, level));
    }

    [Theory]
    [InlineData(SqlTypeCategory.VarBinary, true, null, SqlTypeCategory.VarBinary, true, null, true)]
    [InlineData(SqlTypeCategory.VarBinary, false, 8000, SqlTypeCategory.VarBinary, true, null, true)]
    [InlineData(SqlTypeCategory.VarBinary, true, null, SqlTypeCategory.VarBinary, false, 8000, false)]
    [InlineData(SqlTypeCategory.Image, false, null, SqlTypeCategory.VarBinary, true, null, false)]
    [InlineData(SqlTypeCategory.VarBinary, false, 4, SqlTypeCategory.Image, false, null, false)]
    [InlineData(SqlTypeCategory.Image, false, null, SqlTypeCategory.VarBinary, false, 8000, false)]
    [InlineData(SqlTypeCategory.VarBinary, false, 8, SqlTypeCategory.VarBinary, false, 8, true)]
    [InlineData(SqlTypeCategory.VarBinary, false, 9, SqlTypeCategory.VarBinary, false, 8, false)]
    public void BinarySafeConvert_ComparesLengthsWithLargeObjectsBounded(
        SqlTypeCategory fromCategory, bool fromMax, int? fromLength, SqlTypeCategory toCategory, bool toMax, int? toLength, bool expectedSafe)
    {
        var from = ConversionType.From(new SqlType(fromCategory, Length: fromLength, IsMax: fromMax))!.Value;
        var to = ConversionType.From(new SqlType(toCategory, Length: toLength, IsMax: toMax))!.Value;

        Assert.Equal(expectedSafe, ConversionModel.IsSafeConvert(from, to));
    }

    [Fact]
    public void SafeConvert_HandlesBinaryAndStringAndUdtClasses()
    {
        var bin4 = ConversionType.From(new SqlType(SqlTypeCategory.VarBinary, Length: 4))!.Value;
        var bin8 = ConversionType.From(new SqlType(SqlTypeCategory.VarBinary, Length: 8))!.Value;
        Assert.True(ConversionModel.IsSafeConvert(bin4, bin8));
        Assert.False(ConversionModel.IsSafeConvert(bin8, bin4));

        var vc4 = ConversionType.From(Text(SqlTypeCategory.VarChar, 4, Windows))!.Value;
        var vc8 = ConversionType.From(Text(SqlTypeCategory.VarChar, 8, Windows))!.Value;
        var nvc4 = ConversionType.From(Text(SqlTypeCategory.NVarChar, 4, Windows))!.Value;
        var sqlVc4 = ConversionType.From(Text(SqlTypeCategory.VarChar, 4, new Collation("SQL_Latin1_General_CP1_CI_AS")))!.Value;
        var sqlNvc4 = ConversionType.From(Text(SqlTypeCategory.NVarChar, 4, new Collation("SQL_Latin1_General_CP1_CI_AS")))!.Value;

        Assert.True(ConversionModel.IsSafeConvert(vc4, vc8));
        Assert.False(ConversionModel.IsSafeConvert(vc8, vc4));
        Assert.True(ConversionModel.IsSafeConvert(vc4, nvc4));
        Assert.False(ConversionModel.IsSafeConvert(sqlVc4, sqlNvc4));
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

    [Fact]
    public void UnicodeUtf8Equality_AndWindowsCiAiUnderSqlCollation_KeepSeek()
    {
        var utf8 = new Collation("Latin1_General_100_CI_AI_SC_UTF8", CollationSource.ColumnExplicit);
        var nonUtf8 = new Collation("Latin1_General_100_CI_AI_SC", CollationSource.ExplicitCollateClause);
        var utf8Outcome = ConversionModel.Compare(
            Text(SqlTypeCategory.NVarChar, 20, utf8),
            Text(SqlTypeCategory.NVarChar, 20, nonUtf8),
            comparisonCollation: nonUtf8);
        Assert.True(utf8Outcome is { ColumnConverted: false });

        var winCiAi = new Collation("Latin1_General_CI_AI", CollationSource.ColumnExplicit);
        var sqlCiAs = new Collation("SQL_Latin1_General_CP1_CI_AS", CollationSource.ExplicitCollateClause);
        var sqlOutcome = ConversionModel.Compare(
            Text(SqlTypeCategory.NVarChar, 20, winCiAi),
            Text(SqlTypeCategory.NVarChar, 20, sqlCiAs),
            comparisonCollation: sqlCiAs);
        Assert.True(sqlOutcome?.Decision?.KeepsSeek);
    }

    [Theory]
    [InlineData(100, false, 200, false)]
    [InlineData(4000, false, 8000, false)]
    [InlineData(5000, false, 8000, false)]
    [InlineData(8000, false, 8000, false)]
    public void RetypingAByteStringAsAWideString_CapsTheLengthAtFourThousandCharacters(int length, bool isMax, int expectedBytes, bool expectedMax)
    {
        var column = ConversionType.From(new SqlType(SqlTypeCategory.VarChar, Length: length, IsMax: isMax, Collation: Windows))!.Value;

        var retyped = column.RetypedAs(ConversionTables.NVarChar, Windows);

        Assert.Equal(expectedBytes, retyped.CbMax);
        Assert.Equal(expectedMax, retyped.IsMax);
    }

    [Fact]
    public void RetypingAnUnboundedByteStringAsAWideString_StaysUnbounded()
    {
        var column = ConversionType.From(new SqlType(SqlTypeCategory.VarChar, IsMax: true, Collation: Windows))!.Value;

        var retyped = column.RetypedAs(ConversionTables.NVarChar, Windows);

        Assert.True(retyped.IsMax);
    }
}
