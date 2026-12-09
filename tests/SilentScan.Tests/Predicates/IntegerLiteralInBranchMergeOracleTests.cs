using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskBranchTypeMergeLossRuleId)]
public sealed class IntegerLiteralInBranchMergeOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.T (K INT NOT NULL, D DECIMAL(38,35) NOT NULL);";

    [Fact]
    public async Task SmallIntegerLiteral_DoesNotCutTheScaleOfAHighScaleDecimalBranch()
    {
        const string Expression = "CASE WHEN K = 1 THEN D ELSE 1 END";
        await ExecuteAsync("INSERT dbo.T VALUES (1, 0.00000000000000000000000000000000001);");
        Assert.Equal(35, await ScalarAsync<int>($"SELECT CAST(SQL_VARIANT_PROPERTY({Expression}, 'Scale') AS INT) FROM dbo.T;"));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            Ddl + $"\nGO\nCREATE PROCEDURE dbo.P AS BEGIN SELECT {Expression} AS V FROM dbo.T; END\nGO\n", Options, null);

        Assert.DoesNotContain(report.FindingsByRuleId.Values.SelectMany(group => group).OfType<ControlFlowRiskFinding>(),
            finding => finding.Kind == ControlFlowRiskFindingKind.BranchTypeMergeLoss);
    }
}
