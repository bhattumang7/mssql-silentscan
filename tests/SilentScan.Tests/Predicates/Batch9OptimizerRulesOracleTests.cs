using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskNoParallelForJsonIndexUpdateRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskLobSelfReferencingDmlRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskMstvfWithNonConstantArgumentRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskWideExchangeColumnLimitRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskTablockInsertWithNciForcedSerialRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskBatchModeWindowOrSortDisqualifierRuleId)]
public sealed class Batch9OptimizerRulesOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.LobT (Id INT NOT NULL PRIMARY KEY, Grp INT NOT NULL, Body VARCHAR(MAX) NULL);
        CREATE TABLE dbo.HeapT (Id INT NOT NULL, Val INT NOT NULL);
        CREATE NONCLUSTERED INDEX IX_HeapT_Val ON dbo.HeapT(Val);
        CREATE TABLE dbo.Stage (Id INT NOT NULL, Val INT NOT NULL);
        """;

    [Fact]
    public async Task LobSelfRefDelete_And_TablockWithNci_ProduceExpectedSerialZonesInPlans()
    {
        const string sql = """
            DELETE t FROM dbo.LobT t WHERE EXISTS (SELECT 1 FROM dbo.LobT s WHERE s.Grp = t.Grp);
            INSERT INTO dbo.HeapT WITH (TABLOCK) SELECT Id, Val FROM dbo.Stage;
            """;

        var ddlParsed = SqlScriptParser.ParseText("ddl.sql", Ddl);
        var queryParsed = SqlScriptParser.ParseText("query.sql", sql);
        var catalog = CatalogBuilder.Build([ddlParsed, queryParsed]);
        catalog.CompatibilityLevel = 160;
        var findings = ControlFlowRiskScanner.Scan(queryParsed, catalog);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.LobSelfReferencingDml);
        Assert.Contains(findings, f => f.Kind == ControlFlowRiskFindingKind.TablockInsertWithNciForcedSerial);

        var plan = await PlanInSessionAsync(string.Empty, "DELETE t FROM dbo.LobT t WHERE EXISTS (SELECT 1 FROM dbo.LobT s WHERE s.Grp = t.Grp);");
        Assert.Contains("Table Spool", plan.ToString(), StringComparison.Ordinal);

        var insertPlan = await PlanInSessionAsync(string.Empty, "INSERT INTO dbo.HeapT WITH (TABLOCK) SELECT Id, Val FROM dbo.Stage;");
        Assert.Contains("Table Insert", insertPlan.ToString(), StringComparison.Ordinal);
        Assert.Contains("Parallel=\"0\"", insertPlan.ToString(), StringComparison.Ordinal);
    }
}
