using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class InsertBelowParallelInsertLevelTempTableOracleTests : OracleTestFixture
{
    private const string Create = "CREATE TABLE #H (Id INT NOT NULL, Grp INT NOT NULL);";

    private const string Insert = "INSERT INTO #H WITH (TABLOCK) SELECT a.Id, a.Grp FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0";

    protected override string Ddl => """
        CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL);
        GO
        INSERT INTO dbo.Big SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO
        ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
        GO
        """;

    [Fact]
    public async Task TemporaryHeapInsertIsSerialOnlyBelowTheParallelInsertLevel()
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL);\nGO\nCREATE PROCEDURE dbo.P AS BEGIN {Create} {Insert}; END\nGO\n",
            Options, 120);

        var finding = Assert.Single(report.FindingsByRuleId.Values.SelectMany(found => found).OfType<ForcedSerialFinding>(), f => f.Kind == ForcedSerialFindingKind.InsertBelowParallelInsertLevel);
        Assert.Equal("#H", finding.DetailText);

        var below = await PlanInSessionAsync(Create, Insert + " OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));");
        var atLevel = await PlanInSessionAsync(Create, Insert + " OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE', 'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'));");

        Assert.False(InsertsInParallel(below));
        Assert.True(InsertsInParallel(atLevel));
    }

    private static bool InsertsInParallel(XDocument plan) =>
        plan.Descendants().Any(e => e.Name.LocalName == "RelOp"
            && (string?)e.Attribute("PhysicalOp") == "Table Insert"
            && (string?)e.Attribute("Parallel") is "1" or "true");
}
