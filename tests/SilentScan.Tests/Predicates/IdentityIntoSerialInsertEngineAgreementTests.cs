using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialIdentityIntoSerialInsertRuleId)]
public abstract class IdentityIntoSerialInsertEngineAgreementTests : OracleTestFixture
{
    private const string Prefer = "OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))";

    private sealed record Case(string Name, string Statement, bool Reported, bool SerialInsert);

    private static readonly Case[] Cases =
    [
        new("identity over a join", $"SELECT IDENTITY(INT, 1, 1) AS Rid, a.Grp INTO #X FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 {Prefer};", true, true),
        new("identity over parenthesized join", $"SELECT IDENTITY(INT, 1, 1) AS Rid, a.Grp INTO #X FROM (dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0) {Prefer};", true, true),
        new("identity over one table", $"SELECT IDENTITY(INT, 1, 1) AS Rid, a.Grp INTO #X FROM dbo.Big AS a {Prefer};", false, false),
        new("identity into a permanent table", $"SELECT IDENTITY(BIGINT, 1, 1) AS Rid, a.Grp INTO dbo.Copy FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 {Prefer};", true, true),
        new("plain select into", $"SELECT a.Id, a.Grp INTO #X FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 {Prefer};", false, false),
        new("row number select into", $"SELECT ROW_NUMBER() OVER (ORDER BY a.Id) AS Rid, a.Grp INTO #X FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 {Prefer};", false, false),
        new("identity limited to one degree", "SELECT IDENTITY(INT, 1, 1) AS Rid, a.Grp INTO #X FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 OPTION (MAXDOP 1);", false, false),
        new("identity without a row source", "SELECT IDENTITY(INT, 1, 1) AS Rid, 1 AS One INTO #X;", false, false),
    ];

    protected override string Ddl => """
        CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL);
        GO
        """;

    protected override async Task SeedAsync()
    {
        await using var connection = await OpenConnectionAsync();
        await using var seed = new SqlCommand(
            """
            INSERT INTO dbo.Big (Id, Grp)
            SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100
            FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            UPDATE STATISTICS dbo.Big WITH FULLSCAN;
            """, connection)
        { CommandTimeout = 300 };
        await seed.ExecuteNonQueryAsync();
    }

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheStatementExactlyWhereTheEngineRunsTheInsertSerial(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var plan = await PlanInSessionAsync(string.Empty, match.Statement);
        var operators = plan.Descendants().Where(e => e.Name.LocalName == "RelOp").ToList();
        var insert = operators.Single(e => ((string?)e.Attribute("PhysicalOp"))?.Contains("Insert", StringComparison.Ordinal) == true);
        var hasGather = operators.Any(e => (string?)e.Attribute("PhysicalOp") == "Parallelism");
        var serialInsert = hasGather && (string?)insert.Attribute("Parallel") != "1";

        var ddl = "CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL);\nGO\nCREATE PROCEDURE dbo.RunIt AS\nBEGIN\n" + match.Statement + "\nEND\nGO\n";
        var report = await EngineAuthoritativeScan.ScanOnAsync(ddl, Options, null);
        var reported = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ForcedSerialFinding>()
            .Any(f => f.Kind == ForcedSerialFindingKind.IdentityIntoSerialInsert);

        Assert.Equal(match.SerialInsert, serialInsert);
        Assert.Equal(match.Reported, reported);
    }
}

public sealed class IdentityIntoSerialInsertOnDockerTests : IdentityIntoSerialInsertEngineAgreementTests
{
}

public sealed class IdentityIntoSerialInsertOnLatestTests : IdentityIntoSerialInsertEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
