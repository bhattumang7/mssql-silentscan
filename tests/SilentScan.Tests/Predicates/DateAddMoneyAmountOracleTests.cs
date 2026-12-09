using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossDateAddFractionRuleId)]
public sealed class DateAddMoneyAmountOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    [Theory]
    [InlineData("DECIMAL(9, 2)", 1)]
    [InlineData("MONEY", 2)]
    public async Task FractionalAmount_IsReportedWithoutClaimingEveryTypeCutsIt(string type, int daysAdded)
    {
        Assert.Equal(daysAdded, await ScalarAsync<int>(
            $"DECLARE @n {type} = 1.9; SELECT DATEDIFF(DAY, '20240101', DATEADD(DAY, @n, CAST('20240101' AS DATETIME)));"));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE PROCEDURE dbo.P @n {type} AS BEGIN SELECT DATEADD(DAY, @n, GETDATE()); END\nGO\n", Options, null);

        var finding = Assert.Single(report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>(),
            candidate => candidate.Kind == WriteLossKind.DateAddFractionDropped);
        Assert.DoesNotContain("drop", WriteLossRiskText.Sentence(finding.Kind), StringComparison.OrdinalIgnoreCase);
    }
}
