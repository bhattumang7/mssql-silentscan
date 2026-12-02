using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialUpdatingWritebackVariableRuleId)]
public abstract class UpdatingWritebackAssignmentFormsEngineAgreementTests : OracleTestFixture
{
    private const string Prefer = "OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))";

    private const string Join = "FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0";

    private sealed record Case(string Name, string Batch, bool Serial);

    private static readonly Case[] Cases =
    [
        new("compound assignment", $"DECLARE @v BIGINT = 0; SELECT @v += a.Grp {Join} {Prefer};", true),
        new("compound assignment of an aggregate", $"DECLARE @v BIGINT = 0; SELECT @v += SUM(a.Grp) {Join} {Prefer};", true),
        new("two compound assignments", $"DECLARE @a BIGINT = 0, @b BIGINT = 0; SELECT @a += a.Grp, @b += b.Grp {Join} {Prefer};", true),
        new("later assignment reads an earlier one", $"DECLARE @a BIGINT = 0, @b BIGINT = 0; SELECT @a = a.Grp, @b = @a + b.Grp {Join} {Prefer};", true),
        new("earlier assignment reads a later one", $"DECLARE @a BIGINT = 0, @b BIGINT = 0; SELECT @b = @a + b.Grp, @a = a.Grp {Join} {Prefer};", true),
        new("compound assignment beside another variable", $"DECLARE @a BIGINT = 0, @b BIGINT = 0; SELECT @a = a.Grp, @b += @a {Join} {Prefer};", true),
        new("self read inside a CASE", $"DECLARE @v BIGINT = 0; SELECT @v = CASE WHEN a.Grp > @v THEN a.Grp ELSE @v END {Join} {Prefer};", true),
        new("independent assignments", $"DECLARE @a BIGINT, @b BIGINT; SELECT @a = a.Grp, @b = b.Grp {Join} {Prefer};", false),
        new("variable read only in the WHERE clause", $"DECLARE @a BIGINT = 0; SELECT @a = a.Grp {Join} WHERE a.Grp > @a {Prefer};", false),
        new("variable read inside a scalar subquery", $"DECLARE @a BIGINT = 0; SELECT @a = (SELECT @a + 1) + a.Grp {Join} {Prefer};", false),
        new("variable read that is not assigned by the select", $"DECLARE @a BIGINT = 1, @b BIGINT = 0; SELECT @b = @a + b.Grp {Join} {Prefer};", false),
        new("compound assignment limited to one degree", $"DECLARE @v BIGINT = 0; SELECT @v += a.Grp {Join} OPTION (MAXDOP 1);", false),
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
    public async Task ScannerReportsTheSelectExactlyWhereTheEnginePlansItSerialForTheVariableWriteBack(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var plan = await PlanInSessionAsync(string.Empty, match.Batch);
        var reasons = plan.Descendants().Select(e => (string?)e.Attribute("NonParallelPlanReason")).Where(r => r is not null).ToList();
        var engineSerial = reasons.Contains("UpdatingWritebackVariable");

        var ddl = "CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL);\nGO\nCREATE PROCEDURE dbo.RunIt AS\nBEGIN\n" + match.Batch + "\nEND\nGO\n";
        var report = await EngineAuthoritativeScan.ScanOnAsync(ddl, Options, null);
        var reported = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ForcedSerialFinding>()
            .Any(f => f.Kind == ForcedSerialFindingKind.UpdatingWritebackVariable);

        Assert.Equal(match.Serial, engineSerial);
        Assert.Equal(match.Serial, reported);
    }
}

public sealed class UpdatingWritebackAssignmentFormsOnDockerTests : UpdatingWritebackAssignmentFormsEngineAgreementTests
{
}

public sealed class UpdatingWritebackAssignmentFormsOnLatestTests : UpdatingWritebackAssignmentFormsEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
