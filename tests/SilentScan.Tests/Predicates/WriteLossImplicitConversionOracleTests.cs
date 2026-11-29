using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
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
    public void ScannerReportsBitAndTextAssignmentsOnlyWhereTheValueCanChange(string script, bool reported) =>
        Assert.Equal(reported, Extract(script).Count > 0);

    [Theory]
    [InlineData("DECLARE @target BINARY(2); SET @target = 7;")]
    [InlineData("CREATE TABLE dbo.T (C VARBINARY(1) NULL);\nGO\nINSERT dbo.T (C) VALUES (200);")]
    public void IntegerLiteralThatFitsTheBinaryTarget_IsNotReported(string script) => Assert.Empty(Extract(script));

    private static IReadOnlyList<WriteLossFinding> Extract(string script)
    {
        var result = SqlScriptParser.ParseText("test.sql", script);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        var lineage = LineageResolver.Resolve(catalog, [result]);
        return TypedPredicateExtractor.Extract(result, catalog, lineage).WriteLossFindings;
    }
}
