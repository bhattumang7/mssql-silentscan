using SilentScan.Core.Predicates;
using SilentScan.Live;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
public abstract class PartialCompositeForeignKeySameNameEngineAgreementTests : OracleTestFixture
{
    private const string Join = "SELECT c.Id, p.K FROM s1.Child AS c JOIN s1.Parent AS p ON p.Q = c.K2;";

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE SCHEMA s1;\nGO\nCREATE SCHEMA s2;\nGO\n"
        + "CREATE TABLE s1.Parent (K INT NOT NULL PRIMARY KEY, Q INT NOT NULL);\nGO\n"
        + "CREATE TABLE s1.Child (Id INT NOT NULL PRIMARY KEY, K INT NULL, K2 INT NULL, CONSTRAINT FK_Link FOREIGN KEY (K) REFERENCES s1.Parent (K));\nGO\n"
        + "CREATE TABLE s2.Parent (K INT NOT NULL PRIMARY KEY, Q INT NOT NULL UNIQUE);\nGO\n"
        + "CREATE TABLE s2.Child (Id INT NOT NULL PRIMARY KEY, K2 INT NULL, CONSTRAINT FK_Link FOREIGN KEY (K2) REFERENCES s2.Parent (Q));\nGO\n"
        + "CREATE PROCEDURE dbo.P_Join AS BEGIN " + Join + " END\nGO\n";

    protected override async Task SeedAsync() =>
        await ExecuteAsync("INSERT INTO s1.Parent VALUES (1, 1), (2, 2);INSERT INTO s1.Child VALUES (10, 1, 1), (11, 1, 1), (12, 2, 1);");

    [Fact]
    public async Task TwoSingleColumnKeysSharingAName_AreNotMergedIntoOneCompositeKey()
    {
        var rows = await RowsAsync(Join);

        var result = await LiveScanRunner.RunAsync(Options.BuildConnectionString(DatabaseName));
        var flagged = result.Report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<PartialCompositeForeignKeyJoinFinding>().Any();

        Assert.Equal(3, rows.Count);
        Assert.False(flagged);
    }
}

public sealed class PartialCompositeForeignKeySameNameOnDockerTests : PartialCompositeForeignKeySameNameEngineAgreementTests
{
}

public sealed class PartialCompositeForeignKeySameNameOnLatestTests : PartialCompositeForeignKeySameNameEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
