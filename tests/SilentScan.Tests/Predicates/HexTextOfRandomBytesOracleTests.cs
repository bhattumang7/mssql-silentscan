using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskHexTextTruncatedRuleId)]
public sealed class HexTextOfRandomBytesOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    [Theory]
    [InlineData(10, true)]
    [InlineData(32, false)]
    public async Task RandomBytesWrittenAsHexText_AreReportedWhenTheTargetCutsThem(int length, bool cut)
    {
        var expression = $"CONVERT(VARCHAR({length}), CRYPT_GEN_RANDOM(16), 2)";
        Assert.Equal(cut ? length : 32, await ScalarAsync<int>($"SELECT LEN({expression});"));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE PROCEDURE dbo.P AS BEGIN SELECT {expression} AS V; END\nGO\n", Options, null);

        Assert.Equal(cut, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<ControlFlowRiskFinding>()
            .Any(finding => finding.Kind == ControlFlowRiskFindingKind.HexTextTruncated));
    }
}
