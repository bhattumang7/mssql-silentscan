using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossBlankTextRuleId)]
public sealed class BlankTextOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    [Theory]
    [InlineData("TINYINT", "CAST(0 AS TINYINT)", "''", true)]
    [InlineData("SMALLINT", "CAST(0 AS SMALLINT)", "'  '", true)]
    [InlineData("INT", "0", "''", true)]
    [InlineData("BIGINT", "CAST(0 AS BIGINT)", "'   '", true)]
    [InlineData("BIT", "CAST(0 AS BIT)", "''", true)]
    [InlineData("REAL", "CAST(0 AS REAL)", "''", true)]
    [InlineData("FLOAT", "CAST(0 AS FLOAT)", "'  '", true)]
    [InlineData("MONEY", "CAST(0 AS MONEY)", "''", true)]
    [InlineData("SMALLMONEY", "CAST(0 AS SMALLMONEY)", "''", true)]
    [InlineData("DATE", "CAST('19000101' AS DATE)", "''", true)]
    [InlineData("DATETIME", "CAST('19000101' AS DATETIME)", "''", true)]
    [InlineData("SMALLDATETIME", "CAST('19000101' AS SMALLDATETIME)", "'  '", true)]
    [InlineData("DATETIME2(0)", "CAST('19000101' AS DATETIME2(0))", "''", true)]
    [InlineData("TIME(0)", "CAST('00:00:00' AS TIME(0))", "''", true)]
    [InlineData("DATETIMEOFFSET(0)", "CAST('19000101' AS DATETIMEOFFSET(0))", "''", true)]
    [InlineData("INT", "0", "'0'", false)]
    [InlineData("VARCHAR(10)", "''", "''", false)]
    public async Task BlankText_IsReportedExactlyWhereTheEngineStoresADefaultValue(string type, string expected, string literal, bool reported)
    {
        await ExecuteAsync($"IF OBJECT_ID('dbo.Blank') IS NOT NULL DROP TABLE dbo.Blank; CREATE TABLE dbo.Blank (C {type} NULL); INSERT dbo.Blank (C) VALUES ({literal});");
        var defaulted = await ScalarAsync<int>($"SELECT CASE WHEN C = {expected} THEN 1 ELSE 0 END FROM dbo.Blank;");
        var asText = await ScalarAsync<int>($"SELECT CASE WHEN CAST(C AS NVARCHAR(40)) = N{literal} THEN 1 ELSE 0 END FROM dbo.Blank;");
        Assert.Equal(reported, defaulted == 1 && asText == 0);

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE TABLE dbo.Blank (C {type} NULL);\nGO\nCREATE PROCEDURE dbo.P AS BEGIN INSERT dbo.Blank (C) VALUES ({literal}); END\nGO\n", Options, null);

        Assert.Equal(reported, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.BlankTextConvertedToDefault));
    }
}
