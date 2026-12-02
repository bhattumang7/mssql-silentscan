using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.TruncateSwallowedRuleId)]
public abstract class TruncateSwallowedReturnStatusEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string CatchBody, int ReturnStatus, bool Flagged);

    private static readonly Case[] Cases =
    [
        new("PrintOnly", "PRINT 'failed';", 0, true),
        new("BareReturn", "RETURN;", -6, false),
        new("ReturnZero", "RETURN 0;", 0, true),
        new("ReturnNonZero", "RETURN 1;", 1, false),
        new("ReturnNegative", "RETURN -1;", -1, false),
        new("ThrowAgain", "THROW;", 0, false),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.Parent (Id INT NOT NULL PRIMARY KEY);\nGO\n"
        + "CREATE TABLE dbo.Child (Id INT NOT NULL PRIMARY KEY, ParentId INT NOT NULL CONSTRAINT FK_Child_Parent FOREIGN KEY REFERENCES dbo.Parent (Id));\nGO\n"
        + string.Concat(Cases.Select(c =>
            $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN BEGIN TRY TRUNCATE TABLE dbo.Parent; END TRY BEGIN CATCH {c.CatchBody} END CATCH; RETURN 0; END\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerCallsTheFailureSwallowedExactlyWhenTheCallerSeesNoFailureStatus(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var error = await SqlErrorNumberAsync($"DECLARE @rc INT; EXEC @rc = dbo.P_{name};");
        var status = error is null
            ? await ScalarAsync<int>($"DECLARE @rc INT; EXEC @rc = dbo.P_{name}; SELECT @rc;")
            : 0;

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<TruncateSwallowedFinding>()
            .Any(f => f.SourcePath == $"dbo.P_{name}");

        Assert.Equal(name == "ThrowAgain" ? 4712 : null, error);
        Assert.Equal(match.ReturnStatus, status);
        Assert.Equal(match.Flagged, flagged);
    }
}

public sealed class TruncateSwallowedReturnStatusOnDockerTests : TruncateSwallowedReturnStatusEngineAgreementTests
{
}

public sealed class TruncateSwallowedReturnStatusOnLatestTests : TruncateSwallowedReturnStatusEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
