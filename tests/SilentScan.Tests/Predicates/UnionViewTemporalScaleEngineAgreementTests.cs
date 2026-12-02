using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public abstract class UnionViewTemporalScaleEngineAgreementTests : OracleTestFixture
{
    private const string Query = "SELECT Id FROM dbo.V WHERE T = '2020-01-01 00:00:00.1234567';";

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.A (Id INT NOT NULL PRIMARY KEY, T DATETIME2(3) NOT NULL);\nGO\n"
        + "CREATE TABLE dbo.B (Id INT NOT NULL PRIMARY KEY, T DATETIME2(7) NOT NULL);\nGO\n"
        + "CREATE VIEW dbo.V AS SELECT Id, T FROM dbo.A UNION ALL SELECT Id, T FROM dbo.B;\nGO\n"
        + "CREATE PROCEDURE dbo.P_Query AS BEGIN " + Query + " END\nGO\n";

    protected override async Task SeedAsync() =>
        await ExecuteAsync("INSERT INTO dbo.A VALUES (1, '2020-01-01 00:00:00.123'); INSERT INTO dbo.B VALUES (2, '2020-01-01 00:00:00.1234567');");

    [Fact]
    public async Task ViewColumnOverBranchesOfDifferentScale_IsJudgedAtTheWiderScale()
    {
        var rows = await RowsAsync(Query);
        var scale = await ScalarAsync<int>("SELECT CAST(scale AS INT) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.V') AND name = N'T';");

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var ruleIds = string.Join(",", report.FindingsByRuleId.Where(pair => pair.Value.Any(f => f.Location.SourcePath.Contains("P_Query", StringComparison.Ordinal))).Select(pair => pair.Key));

        Assert.Equal(7, scale);
        Assert.Single(rows);
        Assert.Equal(string.Empty, ruleIds);
    }
}

public sealed class UnionViewTemporalScaleOnDockerTests : UnionViewTemporalScaleEngineAgreementTests
{
}

public sealed class UnionViewTemporalScaleOnLatestTests : UnionViewTemporalScaleEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
