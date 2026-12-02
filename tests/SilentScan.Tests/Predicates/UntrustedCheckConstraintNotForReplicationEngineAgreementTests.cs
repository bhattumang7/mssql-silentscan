using System.Text.Json;
using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Core.Reporting.Sarif;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.UntrustedCheckConstraintRuleId)]
public sealed class UntrustedCheckConstraintNotForReplicationEngineAgreementTests : OracleTestFixture
{
    protected override string Ddl => FullDdl;

    private static string FullDdl => """
        CREATE TABLE dbo.Replicated (Id INT NOT NULL, CONSTRAINT CK_Replicated CHECK NOT FOR REPLICATION (Id > 0));
        GO
        CREATE TABLE dbo.Unchecked (Id INT NOT NULL);
        GO
        ALTER TABLE dbo.Unchecked WITH NOCHECK ADD CONSTRAINT CK_Unchecked CHECK (Id > 0);
        GO
        """;

    [Fact]
    public async Task OnlyTheNotForReplicationCheckStaysUntrustedAfterItIsVerified()
    {
        Assert.Equal(1, await ScalarAsync<int>("SELECT CAST(is_not_trusted AS INT) FROM sys.check_constraints WHERE name = 'CK_Replicated';"));
        Assert.Equal(1, await ScalarAsync<int>("SELECT CAST(is_not_trusted AS INT) FROM sys.check_constraints WHERE name = 'CK_Unchecked';"));

        await ExecuteAsync("ALTER TABLE dbo.Replicated WITH CHECK CHECK CONSTRAINT CK_Replicated; ALTER TABLE dbo.Unchecked WITH CHECK CHECK CONSTRAINT CK_Unchecked;");

        Assert.Equal(1, await ScalarAsync<int>("SELECT CAST(is_not_trusted AS INT) FROM sys.check_constraints WHERE name = 'CK_Replicated';"));
        Assert.Equal(0, await ScalarAsync<int>("SELECT CAST(is_not_trusted AS INT) FROM sys.check_constraints WHERE name = 'CK_Unchecked';"));
    }

    [Theory]
    [InlineData("CK_Replicated", true)]
    [InlineData("CK_Unchecked", false)]
    public async Task ScannerKeepsTheFindingAndOnlyAdvisesRemovingNotForReplicationWhereTheEngineNeedsIt(string constraint, bool notForReplication)
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        var message = ResultMessages(report).Single(text => text.Contains($"'{constraint}'", StringComparison.Ordinal));

        Assert.Equal(notForReplication, message.Contains("NOT FOR REPLICATION", StringComparison.Ordinal));
        Assert.Equal(notForReplication, message.Contains("removing NOT FOR REPLICATION", StringComparison.Ordinal));
    }

    private static List<string> ResultMessages(ScanReport report)
    {
        using var document = JsonDocument.Parse(SarifReportWriter.Write(report));
        return [.. document.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray()
            .Where(result => SarifRuleCatalog.BaseRuleId(result.GetProperty("ruleId").GetString()!) == FindingRuleIds.UntrustedCheckConstraintRuleId)
            .Select(result => result.GetProperty("message").GetProperty("text").GetString()!)];
    }
}
