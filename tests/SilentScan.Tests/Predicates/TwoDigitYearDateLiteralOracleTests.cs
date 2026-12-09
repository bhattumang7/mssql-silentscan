using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class TwoDigitYearDateLiteralOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    [Theory]
    [InlineData("01/01/20", true)]
    [InlineData("01/01/01", false)]
    [InlineData("01/01/2020", false)]
    public async Task TwoDigitYearLiteral_IsReportedWhenTheSessionDateFormatChangesTheDate(string literal, bool differs)
    {
        var mdy = await ScalarAsync<string>($"SET DATEFORMAT mdy; SELECT CONVERT(VARCHAR(10), CAST('{literal}' AS DATE), 23);");
        var ymd = await ScalarAsync<string>($"SET DATEFORMAT ymd; SELECT CONVERT(VARCHAR(10), CAST('{literal}' AS DATE), 23);");
        Assert.Equal(differs, mdy != ymd);

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE PROCEDURE dbo.P AS BEGIN SELECT CAST('{literal}' AS DATE); END\nGO\n", Options, null);
        Assert.Equal(differs, report.FindingsByRuleId.Values.SelectMany(group => group).OfType<AmbiguousDateLiteralConversionFinding>().Any());
    }
}
