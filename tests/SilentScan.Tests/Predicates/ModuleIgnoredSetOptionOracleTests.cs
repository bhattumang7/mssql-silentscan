using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ModuleIgnoredSetOptionRuleId)]
public sealed class ModuleIgnoredSetOptionOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.T (Id INT NOT NULL, V INT NULL);
        INSERT INTO dbo.T VALUES (1, NULL), (2, 10);
        GO
        """;

    [Theory]
    [InlineData("SET ANSI_NULLS OFF;", true, 0)]
    [InlineData("SET ANSI_NULLS ON;", false, 0)]
    public async Task SetAnsiNullsInsideProcedure_IsSilentlyIgnoredByEngine(string setStmt, bool expectedFinding, int expectedCount)
    {
        var procSql = $"""
            CREATE PROCEDURE dbo.P_{Guid.NewGuid():N}
            AS
            BEGIN
                {setStmt}
                SELECT COUNT(*) FROM dbo.T WHERE V = NULL;
            END
            """;

        await ExecuteAsync(procSql);
        var procName = procSql.Split("CREATE PROCEDURE ")[1].Split('\n')[0].Trim();
        Assert.Equal(expectedCount, await ScalarAsync<int>($"EXEC {procName};"));

        var report = await EngineAuthoritativeScan.ScanOnAsync($"{Ddl}\nGO\n{procSql}", Options, null);
        Assert.Equal(expectedFinding, report.FindingsByRuleId.Values.SelectMany(g => g)
            .OfType<ModuleIgnoredSetOptionFinding>()
            .Any(f => f.OptionName == "ANSI_NULLS"));
    }
}
