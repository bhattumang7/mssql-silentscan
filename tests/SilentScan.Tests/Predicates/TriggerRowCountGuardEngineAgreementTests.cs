using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.TriggerCorrectnessMultiRowUnsafeSingleRowAssignmentRuleId)]
public abstract class TriggerRowCountGuardEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Prefix, int LoggedRows, bool Flagged);

    private static readonly Case[] Cases =
    [
        new("TableVariable", "DECLARE @t TABLE (x INT);", 0, false),
        new("Cursor", "DECLARE c CURSOR LOCAL FOR SELECT 1;", 0, false),
        new("PlainDeclare", "DECLARE @n INT;", 0, false),
        new("DeclareWithInitializer", "DECLARE @n INT = 1;", 1, true),
        new("SetNoCount", "SET NOCOUNT ON;", 1, true),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.Log (Name VARCHAR(30) NOT NULL);\nGO\n"
        + string.Concat(Cases.Select(c =>
            $"CREATE TABLE dbo.T_{c.Name} (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);\nGO\n"
            + $"CREATE TRIGGER dbo.Trg_{c.Name} ON dbo.T_{c.Name} AFTER INSERT AS BEGIN {c.Prefix} IF @@ROWCOUNT > 1 RETURN; DECLARE @v INT; SELECT @v = Val FROM inserted; INSERT INTO dbo.Log VALUES ('{c.Name}'); END\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerTreatsTheGuardAsProtectingExactlyWhereTheEngineKeepsTheRowCount(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        await ExecuteAsync($"INSERT INTO dbo.T_{name} VALUES (1, 1), (2, 2);");
        var logged = await ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.Log WHERE Name = '{name}';");

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<TriggerCorrectnessFinding>()
            .Any(f => f.Kind == TriggerCorrectnessFindingKind.MultiRowUnsafeSingleRowAssignment && f.SourcePath.Contains($"Trg_{name}", StringComparison.Ordinal));

        Assert.Equal(match.LoggedRows, logged);
        Assert.Equal(match.Flagged, flagged);
    }
}

public sealed class TriggerRowCountGuardOnDockerTests : TriggerRowCountGuardEngineAgreementTests
{
}

public sealed class TriggerRowCountGuardOnLatestTests : TriggerRowCountGuardEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
