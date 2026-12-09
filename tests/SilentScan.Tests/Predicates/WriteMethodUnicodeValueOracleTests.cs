using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossUnicodeReplacementRuleId)]
public sealed class WriteMethodUnicodeValueOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.Notes (Id INT NOT NULL, Narrow VARCHAR(MAX) NOT NULL, Wide NVARCHAR(MAX) NOT NULL);
        INSERT INTO dbo.Notes VALUES (1, 'a', N'a');
        """;

    [Theory]
    [InlineData("Narrow", true)]
    [InlineData("Wide", false)]
    public async Task UnicodeValueWrittenIntoANarrowColumn_IsReportedAndReplaced(string column, bool lost)
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(
            Ddl + $"\nGO\nCREATE PROCEDURE dbo.P @v NVARCHAR(10) AS BEGIN UPDATE dbo.Notes SET {column}.WRITE(@v, 0, 1); END\nGO\n", Options, null);

        Assert.Equal(lost, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.UnicodeToNonUnicodeReplacement));

        await ExecuteAsync($"UPDATE dbo.Notes SET {column}.WRITE(NCHAR(26085), 0, 1);");
        Assert.Equal(lost ? 63 : 26085, await ScalarAsync<int>($"SELECT UNICODE({column}) FROM dbo.Notes;"));
    }
}
