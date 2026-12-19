using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossSmallDateTimeRoundingRuleId)]
[Trait("Rule", FindingRuleIds.WriteLossTemporalPrecisionLossRuleId)]
[Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
public sealed class WriteLossImplicitConversionOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Unused (Id INT NULL);";

    [Theory]
    [InlineData("TIME(7)", "'13:45:31.1234567'", "SMALLDATETIME", true)]
    [InlineData("TIME(0)", "'13:45:31'", "SMALLDATETIME", true)]
    [InlineData("DATETIME", "'2024-03-15T13:45:31'", "TIME(7)", true)]
    [InlineData("SMALLDATETIME", "'2024-03-15T13:45:00'", "TIME(0)", true)]
    [InlineData("DATETIME2(0)", "'2024-03-15T13:45:31'", "TIME(0)", true)]
    [InlineData("TIME(0)", "'13:45:31'", "TIME(0)", false)]
    [InlineData("INT", "305419896", "BINARY(2)", true)]
    [InlineData("INT", "305419896", "VARBINARY(2)", true)]
    [InlineData("BIGINT", "9007199254740993", "BINARY(4)", true)]
    [InlineData("MONEY", "12345678.1299", "VARBINARY(4)", true)]
    [InlineData("UNIQUEIDENTIFIER", "'6F9619FF-8B86-D011-B42D-00C04FC964FF'", "BINARY(8)", true)]
    [InlineData("INT", "305419896", "BINARY(4)", false)]
    [InlineData("SMALLINT", "30000", "VARBINARY(8)", false)]
    [InlineData("VARBINARY(8)", "0x0102030405060708", "INT", true)]
    [InlineData("VARBINARY(8)", "0x0102030405060708", "SMALLMONEY", true)]
    [InlineData("BINARY(4)", "0x00000102", "TINYINT", true)]
    [InlineData("VARBINARY(20)", "0x0102030405060708090A0B0C0D0E0F101112", "UNIQUEIDENTIFIER", true)]
    [InlineData("BINARY(4)", "0x01020304", "INT", false)]
    [InlineData("VARBINARY(8)", "0x0102030405060708", "BIGINT", false)]
    [InlineData("DECIMAL(9,2)", "123456.78", "BINARY(8)", false)]
    [InlineData("DATETIME2", "'2024-03-15T13:45:31.1234567'", "DATETIME2(3)", true)]
    [InlineData("DECIMAL(9,4)", "45000.1234", "SMALLDATETIME", true)]
    [InlineData("FLOAT", "45000.1234", "SMALLDATETIME", true)]
    [InlineData("MONEY", "45000.1234", "SMALLDATETIME", true)]
    [InlineData("INT", "45000", "SMALLDATETIME", false)]
    [InlineData("DECIMAL(9,0)", "45000", "SMALLDATETIME", false)]
    public async Task ImplicitAssignment_IsReportedExactlyWhereTheEngineChangesTheValueSilently(
        string sourceType, string value, string targetType, bool loses)
    {
        var roundTripped = await ScalarAsync<int>(
            $"""
            DECLARE @source {sourceType} = {value};
            DECLARE @written TABLE (C {targetType} NULL);
            INSERT @written (C) VALUES (@source);
            SELECT CASE WHEN CONVERT(VARBINARY(32), CONVERT({sourceType}, (SELECT C FROM @written))) = CONVERT(VARBINARY(32), @source) THEN 0 ELSE 1 END;
            """);

        Assert.Equal(loses, roundTripped == 1);
        Assert.Equal(loses, Extract($"DECLARE @source {sourceType} = {value}; DECLARE @target {targetType}; SET @target = @source;").Count > 0);
        Assert.Equal(loses, Extract($"CREATE TABLE dbo.T (C {targetType} NULL);\nGO\nCREATE PROCEDURE dbo.P @source {sourceType} AS INSERT dbo.T (C) VALUES (@source);").Count > 0);
    }

    [Theory]
    [InlineData("FLOAT", "1234567.891", true)]
    [InlineData("REAL", "0.1234567", true)]
    [InlineData("MONEY", "10.1299", true)]
    [InlineData("SMALLMONEY", "10.1299", true)]
    [InlineData("DATETIME", "'2024-03-15T13:45:31'", true)]
    [InlineData("SMALLDATETIME", "'2024-03-15T13:45:00'", false)]
    [InlineData("DATETIME2(7)", "'2024-03-15T13:45:31.1234567'", false)]
    [InlineData("DECIMAL(18,4)", "12345.6789", false)]
    [InlineData("BIGINT", "9007199254740993", false)]
    [Trait("Rule", FindingRuleIds.WriteLossTextConversionRuleId)]
    public async Task ImplicitConversionToText_IsReportedExactlyWhereTheTextNoLongerHoldsTheValue(string sourceType, string value, bool loses)
    {
        var changed = await ScalarAsync<int>(
            $"""
            DECLARE @source {sourceType} = {value};
            DECLARE @text VARCHAR(60); SET @text = @source;
            SELECT CASE WHEN CONVERT({sourceType}, @text) = @source THEN 0 ELSE 1 END;
            """);

        Assert.Equal(loses, changed == 1);
        Assert.Equal(loses, Extract($"DECLARE @source {sourceType} = {value}; DECLARE @text VARCHAR(60); SET @text = @source;").Count > 0);
    }

    [Theory]
    [InlineData("DECLARE @s INT = 250; DECLARE @t BIT; SET @t = @s;", true)]
    [InlineData("DECLARE @s FLOAT = 0.5; DECLARE @t BIT; SET @t = @s;", true)]
    [InlineData("DECLARE @t BIT; SET @t = 2;", true)]
    [InlineData("DECLARE @t BIT; SET @t = 1;", false)]
    [InlineData("DECLARE @s INT = 250; DECLARE @t BIT; SET @t = IIF(@s > 0, 1, 0);", false)]
    [InlineData("DECLARE @s BIT = 1; DECLARE @t BIT; SET @t = COALESCE(@s, 0);", false)]
    [InlineData("DECLARE @s INT = 250; DECLARE @t BIT; SET @t = ISNULL(CASE @s WHEN 1 THEN 1 END, 0);", false)]
    [InlineData("DECLARE @m MONEY = CAST(5 AS INT); DECLARE @t VARCHAR(30); SET @t = CAST(7 AS MONEY);", false)]
    [InlineData("DECLARE @t VARCHAR(30); SET @t = CAST(CAST(GETDATE() AS DATE) AS DATETIME);", false)]
    [InlineData("DECLARE @t BIT; SET @t = '42';", true)]
    [InlineData("DECLARE @t BIT; SET @t = '+';", true)]
    [InlineData("DECLARE @t BIT; SET @t = '-';", true)]
    [InlineData("DECLARE @t BIT; SET @t = '1';", false)]
    [InlineData("DECLARE @t BIT; SET @t = 'true';", false)]
    public void ScannerReportsBitAndTextAssignmentsOnlyWhereTheValueCanChange(string script, bool reported) =>
        Assert.Equal(reported, Extract(script).Count > 0);

    [Theory]
    [InlineData("DECIMAL(9,2)", "123.4567", true)]
    [InlineData("MONEY", "1.234567", true)]
    [InlineData("SMALLMONEY", "-1,234.56789", true)]
    [InlineData("DECIMAL(9,1)", "2.25", true)]
    [InlineData("DECIMAL", "2.5", true)]
    [InlineData("DECIMAL(9,2)", "123.4500", false)]
    [InlineData("MONEY", "1.2345", false)]
    [InlineData("DECIMAL(9,1)", "2.50", false)]
    [Trait("Rule", FindingRuleIds.WriteLossNumericScaleNarrowingRuleId)]
    public async Task NumericStringLiteral_IsReportedExactlyWhereTheTargetRoundsIt(string targetType, string text, bool rounds)
    {
        var changed = await ScalarAsync<int>(
            $"""
            DECLARE @target {targetType}; SET @target = '{text}';
            SELECT CASE WHEN @target = CAST(REPLACE('{text}', ',', '') AS DECIMAL(38,10)) THEN 0 ELSE 1 END;
            """);

        Assert.Equal(rounds, changed == 1);
        Assert.Equal(rounds, Extract($"DECLARE @target {targetType}; SET @target = '{text}';").Count > 0);
    }

    [Theory]
    [InlineData("DATETIME", "'2024-03-15T13:45:31'", "VARCHAR(10)", true)]
    [InlineData("SMALLDATETIME", "'2024-03-15T13:45:00'", "CHAR(10)", true)]
    [InlineData("DATE", "'2024-03-15'", "NVARCHAR(5)", true)]
    [InlineData("TIME(0)", "'13:45:31'", "VARCHAR(5)", true)]
    [InlineData("DATETIME2(7)", "'2024-03-15T13:45:31.1234567'", "VARCHAR(10)", true)]
    [InlineData("DATE", "'2024-03-15'", "VARCHAR(10)", false)]
    [InlineData("DATETIME", "'2024-03-15T13:45:00'", "VARCHAR(30)", false)]
    [InlineData("TINYINT", "250", "VARCHAR(2)", true)]
    [InlineData("SMALLINT", "30000", "CHAR(4)", true)]
    [InlineData("INT", "305419896", "VARCHAR(5)", true)]
    [InlineData("TINYINT", "250", "VARCHAR(3)", false)]
    [InlineData("INT", "2147483647", "VARCHAR(11)", false)]
    [InlineData("INT", "-2147483648", "VARCHAR(10)", true)]
    public async Task ValueTooLongForAShortString_IsReportedExactlyWhereTheEngineStoresSomethingElseSilently(
        string sourceType, string value, string targetType, bool loses)
    {
        var changed = await ScalarAsync<int>(
            $"""
            DECLARE @source {sourceType} = {value};
            DECLARE @written TABLE (C {targetType} NULL);
            INSERT @written (C) VALUES (@source);
            SELECT CASE WHEN RTRIM((SELECT C FROM @written)) = CONVERT(VARCHAR(60), @source) THEN 0 ELSE 1 END;
            """);

        Assert.Equal(loses, changed == 1);
        Assert.Equal(loses, Extract($"DECLARE @source {sourceType} = {value}; DECLARE @target {targetType}; SET @target = @source;")
            .Any(f => f.Kind == WriteLossKind.LengthTruncation));
        Assert.Equal(loses, Extract($"CREATE TABLE dbo.T (C {targetType} NULL);\nGO\nCREATE PROCEDURE dbo.P @source {sourceType} AS INSERT dbo.T (C) VALUES (@source);")
            .Any(f => f.Kind == WriteLossKind.LengthTruncation));
    }

    [Theory]
    [InlineData("DECLARE @s INT = 6; DECLARE @t BIT; SET @t = @s & 4;")]
    [InlineData("DECLARE @s INT = 6; DECLARE @t BIT = (@s & 4);")]
    [InlineData("DECLARE @target INT; SET @target = 0x0020000000;")]
    [InlineData("DECLARE @target INT; SET @target = 0x000000016;")]
    [InlineData("DECLARE @target VARCHAR(2); SET @target = 42;")]
    [InlineData("DECLARE @s VARCHAR(10) = 'x'; DECLARE @t BIT; SET @t = ISNUMERIC(@s);")]
    [InlineData("DECLARE @s VARCHAR(10) = 'x'; DECLARE @t BIT; SET @t = ISDATE(@s);")]
    [InlineData("DECLARE @s VARCHAR(10) = 'x'; DECLARE @t BIT; SET @t = ISJSON(@s);")]
    [InlineData("DECLARE @target BIT; SET @target = CASE WHEN 1 = 1 THEN 6 & 4 ELSE 0 END;")]
    [Trait("Rule", FindingRuleIds.WriteLossNumericToBitRuleId)]
    public void FlagTestsAndLiteralsThatLoseNothing_AreNotReported(string script) => Assert.Empty(Extract(script));

    [Theory]
    [InlineData("DECLARE @target INT; SET @target = 0x0120000000;")]
    [InlineData("DECLARE @s INT = 6; DECLARE @t BIT; SET @t = @s | 4;")]
    public void LiteralsAndBitExpressionsThatDoLoseData_AreReported(string script) => Assert.Single(Extract(script));

    [Theory]
    [InlineData("TEXT", SqlTypeCategory.Text)]
    [InlineData("NTEXT", SqlTypeCategory.NText)]
    public async Task ValuePassedIntoALegacyLobParameter_KeepsItsLengthAndIsNotReported(string parameterType, SqlTypeCategory category)
    {
        await ExecuteAsync($"CREATE OR ALTER PROCEDURE dbo.TakesLob @value {parameterType} AS SELECT CAST(DATALENGTH(@value) AS INT);");

        var kept = await ScalarAsync<int>(
            "DECLARE @source VARCHAR(512) = REPLICATE('a', 512); EXEC dbo.TakesLob @value = @source;");

        Assert.Equal(category == SqlTypeCategory.NText ? 1024 : 512, kept);
        Assert.Null(WriteLossClassifier.Classify(
            new SqlType(category, 1), new SqlType(SqlTypeCategory.VarChar, 512), sourceExpression: null, isVariableTarget: true));
    }

    [Theory]
    [InlineData("VARCHAR(200)", "CAST(@source AS VARCHAR)", true)]
    [InlineData("VARCHAR(MAX)", "CONVERT(VARCHAR, @source)", true)]
    [InlineData("NVARCHAR(200)", "TRY_CAST(@source AS NVARCHAR)", true)]
    [InlineData("VARCHAR(200)", "TRY_CONVERT(CHAR, @source)", true)]
    [InlineData("VARCHAR(30)", "CAST(@source AS VARCHAR)", false)]
    [InlineData("VARCHAR(200)", "CAST(@source AS VARCHAR(200))", false)]
    public async Task ConversionToAStringWithoutALength_IsReportedExactlyWhereItCutsALongerSource(string sourceType, string expression, bool loses)
    {
        var initLength = sourceType == "VARCHAR(30)" ? 30 : 200;
        var script = $"DECLARE @source {sourceType} = REPLICATE('a', {initLength}); SELECT CAST(DATALENGTH({expression}) AS INT) - CAST(DATALENGTH(@source) AS INT);";

        var difference = await ScalarAsync<int>(script);

        Assert.Equal(loses, difference < 0);
        Assert.Equal(loses, Extract(script).Any(f => f.Kind == WriteLossKind.LengthTruncation));
    }

    [Theory]
    [InlineData("FLOAT", "1234567.891", "CONCAT('v=', @source)", true)]
    [InlineData("REAL", "0.1234567", "CONCAT(@source, 'x')", true)]
    [InlineData("MONEY", "10.1299", "CONCAT_WS(',', 'a', @source)", true)]
    [InlineData("SMALLMONEY", "10.1299", "CONCAT('v=', @source)", true)]
    [InlineData("DATETIME", "'2024-03-15T13:45:31'", "CONCAT('v=', @source)", true)]
    [InlineData("DECIMAL(18,4)", "12345.6789", "CONCAT('v=', @source)", false)]
    [InlineData("DATETIME2(7)", "'2024-03-15T13:45:31.1234567'", "CONCAT('v=', @source)", false)]
    [InlineData("FLOAT", "1234567.891", "CONCAT('v=', CONVERT(VARCHAR(30), @source, 3))", false)]
    [Trait("Rule", FindingRuleIds.WriteLossTextConversionRuleId)]
    public async Task ConcatOfAValueWithALossyTextForm_IsReportedExactlyWhereTheTextNoLongerHoldsIt(
        string sourceType, string value, string expression, bool loses)
    {
        var exact = sourceType switch
        {
            "FLOAT" or "REAL" => "CONVERT(VARCHAR(40), @source, 3)",
            "MONEY" or "SMALLMONEY" => "CONVERT(VARCHAR(40), @source, 2)",
            _ => "CONVERT(VARCHAR(40), @source)",
        };
        var script = $"DECLARE @source {sourceType} = {value}; SELECT {expression} AS V;";
        var kept = sourceType == "DATETIME"
            ? $"DECLARE @source {sourceType} = {value}; SELECT CASE WHEN CONVERT(DATETIME, STUFF({expression}, 1, 2, '')) = @source THEN 1 ELSE 0 END;"
            : $"DECLARE @source {sourceType} = {value}; SELECT CASE WHEN CHARINDEX({exact}, {expression}) > 0 THEN 1 ELSE 0 END;";

        var held = await ScalarAsync<int>(kept);

        Assert.Equal(loses, held == 0);
        Assert.Equal(loses, Extract(script).Any(f => f.Kind == WriteLossKind.TextConversionPrecisionLoss));
    }

    [Theory]
    [InlineData("VARCHAR(8000)", "VARCHAR(100)", "@left + @right", true)]
    [InlineData("VARCHAR(8000)", "VARCHAR(100)", "CONCAT(@left, @right)", true)]
    [InlineData("VARCHAR(8000)", "VARCHAR(100)", "CONCAT_WS(',', @left, @right)", true)]
    [InlineData("VARCHAR(8000)", "VARCHAR(100)", "STUFF(@left, 1, 0, @right)", true)]
    [InlineData("NVARCHAR(4000)", "NVARCHAR(100)", "@left + @right", true)]
    [InlineData("VARCHAR(8000)", "VARCHAR(100)", "@left + @right + CAST('' AS VARCHAR(MAX))", true)]
    [InlineData("VARCHAR(MAX)", "VARCHAR(100)", "@left + @right", false)]
    [InlineData("VARCHAR(8000)", "VARCHAR(100)", "CAST(@left AS VARCHAR(MAX)) + @right", false)]
    [InlineData("VARCHAR(7000)", "VARCHAR(100)", "@left + @right", false)]
    [Trait("Rule", FindingRuleIds.WriteLossConcatenationTruncationRuleId)]
    public async Task ConcatenationOfBoundedStrings_IsReportedExactlyWhereItCanBeCutShortOfAMaxTarget(
        string leftType, string rightType, string expression, bool loses)
    {
        var declarations = $"DECLARE @left {leftType} = REPLICATE('a', 8000), @right {rightType} = REPLICATE('b', 100); DECLARE @target {(leftType[0] == 'N' ? "NVARCHAR" : "VARCHAR")}(MAX); SET @target = {expression};";

        var kept = await ScalarAsync<int>(
            declarations + " SELECT CASE WHEN LEN(@target) < LEN(CAST(@left AS NVARCHAR(MAX))) + LEN(@right) THEN 0 ELSE 1 END;");

        Assert.Equal(loses, kept == 0);
        Assert.Equal(loses, Extract(declarations).Any(f => f.Kind == WriteLossKind.ConcatenationTruncation));
    }

    [Theory]
    [InlineData("NVARCHAR(500)", 129, true)]
    [InlineData("VARCHAR(MAX)", 200, true)]
    [InlineData("VARCHAR(129)", 129, true)]
    [InlineData("SYSNAME", 128, false)]
    [InlineData("NVARCHAR(128)", 128, false)]
    [Trait("Rule", FindingRuleIds.WriteLossQuoteNameNullRuleId)]
    public async Task QuoteName_IsReportedExactlyWhereALongerArgumentTurnsTheResultIntoNull(string type, int length, bool becomesNull)
    {
        var script = $"DECLARE @source {type} = REPLICATE('a', {length}); SELECT CASE WHEN QUOTENAME(@source) IS NULL THEN 1 ELSE 0 END;";

        var isNull = await ScalarAsync<int>(script);

        Assert.Equal(becomesNull, isNull == 1);
        Assert.Equal(becomesNull, Extract(script).Any(f => f.Kind == WriteLossKind.QuoteNameNull));
    }

    [Theory]
    [InlineData("IF CHECKSUM(@a) = CHECKSUM(@b) SELECT 1 ELSE SELECT 0;", true)]
    [InlineData("IF BINARY_CHECKSUM(@c) <> BINARY_CHECKSUM(@d) SELECT 0 ELSE SELECT 1;", true)]
    [InlineData("IF CHECKSUM(@a) = CHECKSUM(@b) AND @a = @b SELECT 1 ELSE SELECT 0;", false)]
    [InlineData("IF @a = @b SELECT 1 ELSE SELECT 0;", false)]
    [Trait("Rule", FindingRuleIds.QueryAntiPatternChecksumComparisonRuleId)]
    public async Task ChecksumComparison_IsReportedExactlyWhereDifferentValuesAreTreatedAsEqual(string statement, bool treatsDifferentAsEqual)
    {
        var script = "DECLARE @a NVARCHAR(20) = N'a-b', @b NVARCHAR(20) = N'ab', @c VARBINARY(20) = 0x00000000000000000000000000000000, @d VARBINARY(20) = 0x00000000; " + statement;

        var equal = await ScalarAsync<int>(script);

        Assert.Equal(treatsDifferentAsEqual, equal == 1);
        var parsed = SqlScriptParser.ParseText("test.sql", "CREATE PROCEDURE dbo.P AS BEGIN " + script + " END");
        Assert.Equal(treatsDifferentAsEqual, QueryAntiPatternScanner.Scan(parsed, new DatabaseCatalog())
            .Any(f => f.Kind == QueryAntiPatternFindingKind.ChecksumComparison));
    }

    [Theory]
    [InlineData("DECLARE @s VARCHAR(255) = REPLICATE('a', 100); SELECT CAST(@s AS VARCHAR);", true)]
    [InlineData("DECLARE @s VARCHAR(255); SET @s = '1234567890123456789012345678901'; SELECT CAST(@s AS VARCHAR);", true)]
    [InlineData("DECLARE @s VARCHAR(255) = 'a'; SET @s = @s + 'b'; SELECT CAST(@s AS VARCHAR);", true)]
    [InlineData("DECLARE @s VARCHAR(255) = 'a'; SET @s += 'b'; SELECT CAST(@s AS VARCHAR);", true)]
    [InlineData("DECLARE @long VARCHAR(100) = REPLICATE('a', 100); DECLARE @s VARCHAR(255) = @long; SELECT CAST(@s AS VARCHAR);", true)]
    [InlineData("CREATE TABLE dbo.T (C VARCHAR(200));\nGO\nCREATE PROCEDURE dbo.P AS BEGIN DECLARE @s VARCHAR(255); SELECT @s = C FROM dbo.T; SELECT CAST(@s AS VARCHAR); END", true)]
    [InlineData("CREATE PROCEDURE dbo.P @s VARCHAR(255) AS SELECT CAST(@s AS VARCHAR);\nGO\nCREATE PROCEDURE dbo.Caller @long VARCHAR(100) AS EXEC dbo.P @s = @long;", true)]
    [InlineData("DECLARE @s VARCHAR(255) = '42'; SELECT CAST(@s AS VARCHAR);", false)]
    [InlineData("DECLARE @n INT = 42; DECLARE @s VARCHAR(255) = @n; SELECT CAST(@s AS VARCHAR);", false)]
    [InlineData("CREATE PROCEDURE dbo.P @s VARCHAR(255) AS SELECT CAST(@s AS VARCHAR);", false)]
    [InlineData("CREATE PROCEDURE dbo.P @s VARCHAR(255) AS SELECT CAST(@s AS VARCHAR);\nGO\nCREATE PROCEDURE dbo.Caller @n SMALLINT AS EXEC dbo.P @s = @n;", false)]
    [InlineData("CREATE TABLE dbo.T (Id INT);\nGO\nCREATE PROCEDURE dbo.P @s VARCHAR(255) AS BEGIN SET @s = REPLICATE('1', 100); SELECT Id FROM dbo.T WHERE Id = @s; SELECT CAST(@s AS VARCHAR); END", false)]
    [InlineData("DECLARE @s NVARCHAR(500) = N'name'; SELECT QUOTENAME(@s);", false)]
    [InlineData("DECLARE @s NVARCHAR(500) = REPLICATE(N'a', 200); SELECT QUOTENAME(@s);", true)]
    public void LengthLimitedConversions_AreReportedOnlyWhereTheModuleOrACallerCanSupplyALongerValue(string script, bool reported) =>
        Assert.Equal(reported, Extract(script).Count > 0);

    [Theory]
    [InlineData("NVARCHAR(5)", "Latin1_General_CI_AS", 178, "[0-9]", true)]
    [InlineData("NVARCHAR(5)", "SQL_Latin1_General_CP1_CI_AS", 178, "[0-9]", true)]
    [InlineData("VARCHAR(5)", "Latin1_General_CI_AS", 178, "[0-9]", true)]
    [InlineData("VARCHAR(5)", "SQL_Latin1_General_CP1_CI_AS", 178, "[0-9]", false)]
    [InlineData("NVARCHAR(5)", "Latin1_General_BIN2", 178, "[0-9]", false)]
    [InlineData("NVARCHAR(5)", "Latin1_General_CS_AS", 66, "[a-z]", true)]
    [InlineData("NVARCHAR(5)", "Latin1_General_BIN2", 66, "[a-z]", false)]
    [Trait("Rule", FindingRuleIds.WriteLossLikeRangeRuleId)]
    public async Task LikeRange_IsReportedExactlyWhereItMatchesACharacterOutsideTheSpelledRange(
        string type, string collation, int code, string pattern, bool matchesMore)
    {
        var character = type[0] == 'N' ? "NCHAR" : "CHAR";
        var matched = await ScalarAsync<int>(
            $"SELECT CASE WHEN CAST({character}({code}) AS {type}) COLLATE {collation} LIKE '{pattern}' THEN 1 ELSE 0 END;");

        Assert.Equal(matchesMore, matched == 1);
        Assert.Equal(matchesMore, Extract($"CREATE TABLE dbo.T (C {type} COLLATE {collation});\nGO\nSELECT C FROM dbo.T WHERE C LIKE '{pattern}';").Count > 0);
    }

    [Theory]
    [InlineData("BIGINT", "12345678901234567", "STR(@s)", true)]
    [InlineData("BIGINT", "12345678901234567", "STR(@s, 20)", true)]
    [InlineData("DECIMAL(14,2)", "123456789012.34", "STR(@s)", true)]
    [InlineData("DECIMAL(8,0)", "12345678", "STR(@s)", false)]
    [InlineData("INT", "123456789", "STR(@s, 12)", false)]
    [InlineData("INT", "-1234567890", "STR(@s, 10)", true)]
    [InlineData("SMALLINT", "-12345", "STR(@s, 5)", true)]
    [InlineData("MONEY", "123456789012.34", "STR(@s)", true)]
    [InlineData("DECIMAL(10,2)", "1234.56", "STR(@s, 12)", true)]
    [InlineData("DECIMAL(10,2)", "1234.56", "STR(@s, 12, 2)", false)]
    [Trait("Rule", FindingRuleIds.WriteLossStrOutputRuleId)]
    public async Task Str_IsReportedExactlyWhereTheTextNoLongerHoldsTheInteger(string type, string value, string expression, bool loses)
    {
        var script = $"DECLARE @s {type} = {value}; SELECT {expression};";
        var held = await ScalarAsync<int>(
            $"DECLARE @s {type} = {value}; SELECT CASE WHEN TRY_CAST({expression} AS DECIMAL(38,4)) = @s THEN 1 ELSE 0 END;");

        Assert.Equal(loses, held == 0);
        Assert.Equal(loses, Extract(script).Count > 0);
    }

    [Theory]
    [InlineData("STR(@s, 0)")]
    [InlineData("STR(@s, -1)")]
    [InlineData("STR(@s, 8001)")]
    [InlineData("STR(@s, 30, -1)")]
    [Trait("Rule", FindingRuleIds.WriteLossStrOutputRuleId)]
    public async Task Str_ThatReturnsNullIsNotReportedAsLosingDigits(string expression)
    {
        var script = $"DECLARE @s BIGINT = 12345678901234567; SELECT {expression};";
        var isNull = await ScalarAsync<int>(
            $"DECLARE @s BIGINT = 12345678901234567; SELECT CASE WHEN {expression} IS NULL THEN 1 ELSE 0 END;");

        Assert.Equal(1, isNull);
        Assert.Empty(Extract(script));
    }

    [Theory]
    [InlineData("yyyy-mm-dd", true)]
    [InlineData("dd/mm/yyyy", true)]
    [InlineData("yyyymmdd", true)]
    [InlineData("yyyy-MM-dd", false)]
    [InlineData("yyyy-MM-dd HH:mm", false)]
    [InlineData("HH.mm dd/MM/yyyy", false)]
    [InlineData("HH-mm dd/MM/yyyy", false)]
    [Trait("Rule", FindingRuleIds.WriteLossFormatMinutesRuleId)]
    public async Task FormatPattern_IsReportedExactlyWhereTheMonthIsNotPrinted(string pattern, bool monthMissing)
    {
        var script = $"DECLARE @s DATETIME = '2024-03-15T00:00:00'; SELECT FORMAT(@s, '{pattern}');";
        var printed = await ScalarAsync<int>(
            $"DECLARE @s DATETIME = '2024-03-15T00:00:00'; SELECT CASE WHEN CHARINDEX('03', FORMAT(@s, '{pattern}')) > 0 THEN 1 ELSE 0 END;");

        Assert.Equal(monthMissing, printed == 0);
        Assert.Equal(monthMissing, Extract(script).Count > 0);
    }

    [Fact]
    public async Task TimeOnlySmallDateTimeAndUnscaledDateAdd_MatchEngine()
    {
        var sdtRounded = await ScalarAsync<int>(
            "DECLARE @t SMALLDATETIME = '12:30:45'; SELECT CASE WHEN DATEPART(SECOND, @t) = 0 AND DATEPART(MINUTE, @t) = 31 THEN 1 ELSE 0 END;");
        Assert.Equal(1, sdtRounded);
        Assert.Contains(Extract("DECLARE @t SMALLDATETIME; SET @t = '12:30:45';"), f => f.Kind == WriteLossKind.SmallDateTimeRounding);

        var unchanged = await ScalarAsync<int>(
            "DECLARE @d DATETIME2 = '2024-01-01'; SELECT CASE WHEN DATEADD(nanosecond, 40, @d) = @d THEN 1 ELSE 0 END;");
        Assert.Equal(1, unchanged);
        Assert.Contains(Extract("DECLARE @d DATETIME2 = '2024-01-01'; SELECT DATEADD(nanosecond, 40, @d);"), f => f.Kind == WriteLossKind.DateAddNoEffect);
    }

    [Theory]
    [InlineData("DECLARE @s NVARCHAR(MAX) = REPLICATE(N'a', 2100); SELECT FORMATMESSAGE(N'%s', @s);", true)]
    [InlineData("DECLARE @s NVARCHAR(MAX) = N'short'; SELECT FORMATMESSAGE(N'%s', @s);", false)]
    [InlineData("DECLARE @s NVARCHAR(MAX) = REPLICATE(N'a', 5000); SELECT JSON_VALUE(@s, '$.a');", true)]
    [InlineData("DECLARE @s NVARCHAR(MAX) = REPLICATE(N'a', 5000); SELECT JSON_VALUE(@s, 'strict $.a');", false)]
    [InlineData("DECLARE @s NVARCHAR(4000) = N'{}'; SELECT JSON_VALUE(@s, '$.a');", false)]
    [InlineData("DECLARE @s NVARCHAR(MAX) = REPLICATE(N'a', 50); SELECT a FROM OPENJSON(@s) WITH (a NVARCHAR(10));", true)]
    [InlineData("DECLARE @s NVARCHAR(MAX) = REPLICATE(N'a', 50); SELECT a FROM OPENJSON(@s) WITH (a NVARCHAR(MAX), b NVARCHAR(MAX) AS JSON);", false)]
    [InlineData("DECLARE @m MONEY = 1; SELECT @m / 3;", true)]
    [InlineData("DECLARE @m MONEY = 1; SELECT 100 / @m;", true)]
    [InlineData("DECLARE @m MONEY = 1; SELECT @m / 3.0;", false)]
    [InlineData("DECLARE @m INT = 1; SELECT @m / 3;", false)]
    public void BuiltinResultLosses_AreReportedOnlyWhereTheyCanHappen(string script, bool reported) =>
        Assert.Equal(reported, Extract(script).Count > 0);

    [Theory]
    [InlineData("DECLARE @d DATETIME; SELECT DATEADD(day, 1.5, @d);", true)]
    [InlineData("DECLARE @d DATETIME; SELECT DATEADD(day, -0.5, @d);", true)]
    [InlineData("DECLARE @d DATETIME, @n DECIMAL(5,2) = 1; SELECT DATEADD(hour, @n, @d);", true)]
    [InlineData("DECLARE @d DATETIME, @n FLOAT = 1; SELECT DATEADD(hour, @n, @d);", true)]
    [InlineData("DECLARE @d DATETIME, @n INT = 1; SELECT DATEADD(hour, @n, @d);", false)]
    [InlineData("DECLARE @d DATETIME, @n DECIMAL(5,0) = 1; SELECT DATEADD(hour, @n, @d);", false)]
    [InlineData("DECLARE @d DATETIME; SELECT DATEADD(day, 2.0, @d);", false)]
    [InlineData("DECLARE @d DATETIME; SELECT DATEADD(millisecond, 1, @d);", true)]
    [InlineData("DECLARE @d DATETIME; SELECT DATEADD(ms, -1, @d);", true)]
    [InlineData("DECLARE @d DATETIME; SELECT DATEADD(millisecond, 2, @d);", false)]
    [InlineData("DECLARE @d SMALLDATETIME; SELECT DATEADD(second, 29, @d);", true)]
    [InlineData("DECLARE @d SMALLDATETIME; SELECT DATEADD(second, 30, @d);", false)]
    [InlineData("DECLARE @d DATETIME2(0); SELECT DATEADD(millisecond, 400, @d);", true)]
    [InlineData("DECLARE @d DATETIME2(0); SELECT DATEADD(millisecond, 500, @d);", false)]
    [InlineData("DECLARE @d DATETIME2(3); SELECT DATEADD(microsecond, 100, @d);", true)]
    [InlineData("DECLARE @d DATETIME2(7); SELECT DATEADD(nanosecond, 40, @d);", true)]
    [InlineData("DECLARE @d DATETIME2(7); SELECT DATEADD(millisecond, 1, @d);", false)]
    [InlineData("DECLARE @d DATETIME2(0); SELECT DATEADD(millisecond, 0, @d);", false)]
    [InlineData("DECLARE @a DECIMAL(38,10) = 1, @b DECIMAL(38,10) = 1; SELECT @a * @b;", true)]
    [InlineData("DECLARE @a DECIMAL(38,10) = 1, @b DECIMAL(38,10) = 1; SELECT @a / @b;", true)]
    [InlineData("DECLARE @a DECIMAL(38,10) = 1, @b INT = 1; SELECT @a * @b;", true)]
    [InlineData("DECLARE @a DECIMAL(18,8) = 1, @b DECIMAL(18,8) = 1; SELECT @a * @b;", false)]
    [InlineData("DECLARE @a DECIMAL(18,2) = 1, @b DECIMAL(18,2) = 1; SELECT @a / @b;", false)]
    [InlineData("DECLARE @a DECIMAL(38,10) = 1; SELECT @a * 2;", false)]
    [InlineData("DECLARE @a DECIMAL(38,10) = 1, @b DECIMAL(38,10) = 1; SELECT @a + @b;", false)]
    public void DateAndDecimalArithmeticLosses_AreReportedOnlyWhereTheyHappen(string script, bool reported) =>
        Assert.Equal(reported, Extract(script).Count > 0);

    [Theory]
    [InlineData("DECLARE @target BINARY(2); SET @target = 7;")]
    [InlineData("DECLARE @target INT; SET @target = 0x0102;")]
    [InlineData("DECLARE @target SMALLDATETIME; SET @target = 45000.0;")]
    [InlineData("DECLARE @text VARCHAR(20) = '1.23456'; DECLARE @target DECIMAL(9,2); SET @target = @text;")]
    [InlineData("CREATE TABLE dbo.T (C VARBINARY(1) NULL);\nGO\nINSERT dbo.T (C) VALUES (200);")]
    public void IntegerLiteralThatFitsTheBinaryTarget_IsNotReported(string script) => Assert.Empty(Extract(script));

    [Fact]
    public async Task IntegerAndHighPrecisionTemporalToShortStringOrBinary_MatchesEngineBehavior()
    {
        var binLen = await ScalarAsync<int>("DECLARE @d DATETIME2(7) = SYSUTCDATETIME(); SELECT DATALENGTH(CONVERT(VARBINARY(MAX), @d));");
        Assert.True(binLen > 4);

        var intToVarChar = await ScalarAsync<string>("DECLARE @i INT = 100; DECLARE @s VARCHAR(2) = @i; SELECT @s;");
        Assert.Equal("*", intToVarChar?.TrimEnd());

        await Assert.ThrowsAnyAsync<Microsoft.Data.SqlClient.SqlException>(() =>
            ScalarAsync<string>("DECLARE @b BIGINT = 123456789012345; DECLARE @s VARCHAR(10) = @b; SELECT @s;"));
        await Assert.ThrowsAnyAsync<Microsoft.Data.SqlClient.SqlException>(() =>
            ScalarAsync<string>("DECLARE @i INT = 100; DECLARE @s NVARCHAR(2) = @i; SELECT @s;"));

        Assert.Contains(Extract("DECLARE @i INT = 100; DECLARE @s VARCHAR(2) = @i;"), f => f.Kind == WriteLossKind.LengthTruncation);
        Assert.DoesNotContain(Extract("DECLARE @b BIGINT = 123456789012345; DECLARE @s VARCHAR(10) = @b;"), f => f.Kind == WriteLossKind.LengthTruncation);
        Assert.DoesNotContain(Extract("DECLARE @i INT = 100; DECLARE @s NVARCHAR(2) = @i;"), f => f.Kind == WriteLossKind.LengthTruncation);

        var dt2Findings = Extract("DECLARE @d DATETIME2(7) = SYSUTCDATETIME(); DECLARE @bin VARBINARY(4) = @d;");
        Assert.Contains(dt2Findings, f => f.Kind == WriteLossKind.LengthTruncation);
    }

    private static IReadOnlyList<WriteLossFinding> Extract(string script)
    {
        var result = SqlScriptParser.ParseText("test.sql", script);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        var lineage = LineageResolver.Resolve(catalog, [result]);
        var callGraph = ProcCallGraphBuilder.Build([result], catalog, new SkipLedger());
        return TypedPredicateExtractor.Extract(result, catalog, lineage, callGraph: callGraph).WriteLossFindings;
    }
}
