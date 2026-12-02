using SilentScan.Core.Predicates;
using SilentScan.Live;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialNonParallelizableIntrinsicRuleId)]
public abstract class ForcedSerialDatabaseMaxDopEngineAgreementTests : OracleTestFixture
{
    private const string MaxDopOne = "MaxDOPSetToOne";

    private const string IntrinsicReason = "NonParallelizableIntrinsicFunction";

    private sealed record Case(string Name, int ScopedMaxDop, string Hint, string? Reason);

    private static readonly Case[] Cases =
    [
        new("DefaultNoHint", 0, string.Empty, IntrinsicReason),
        new("ScopedOneNoHint", 1, string.Empty, MaxDopOne),
        new("ScopedOneHintedWider", 1, " OPTION (MAXDOP 4)", IntrinsicReason),
        new("ScopedFourNoHint", 4, string.Empty, IntrinsicReason),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n"
        + "INSERT INTO dbo.Big (Id, Grp) SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 100 FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN {Query(c.Hint)} END\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    private static string Query(string hint) =>
        $"SELECT Grp, COUNT_BIG(*) AS Cnt FROM dbo.Big AS a WHERE a.Id % 3 = @@TRANCOUNT AND a.Id IN (SELECT Id FROM dbo.Big WHERE Grp > 0) GROUP BY Grp{hint};";

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsTheIntrinsicExactlyWhereTheDatabaseDegreeLeavesTheQueryFreeToGoParallel(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        await ExecuteAsync($"ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = {match.ScopedMaxDop};");
        try
        {
            var plan = await PlanInSessionAsync(string.Empty, Query(match.Hint));
            var reason = plan.Descendants().Where(e => e.Name.LocalName == "QueryPlan").Select(e => (string?)e.Attribute("NonParallelPlanReason")).FirstOrDefault(r => r is not null);

            var result = await LiveScanRunner.RunAsync(Options.BuildConnectionString(DatabaseName));
            var flagged = result.Report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ForcedSerialFinding>()
                .Any(f => f.Kind == ForcedSerialFindingKind.NonParallelizableIntrinsic && f.SourcePath == $"dbo.P_{name}");

            Assert.Equal(match.Reason, reason);
            Assert.Equal(match.Reason == IntrinsicReason, flagged);
        }
        finally
        {
            await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 0;");
        }
    }
}

public sealed class ForcedSerialDatabaseMaxDopOnDockerTests : ForcedSerialDatabaseMaxDopEngineAgreementTests
{
}

public sealed class ForcedSerialDatabaseMaxDopOnLatestTests : ForcedSerialDatabaseMaxDopEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
