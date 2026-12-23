using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Tests.Support;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.SelfReferencingDmlRuleId)]
public sealed class SelfReferencingDmlPlanOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.HpT (Id INT NOT NULL PRIMARY KEY CLUSTERED, ParentId INT NOT NULL, Code INT NOT NULL, Amount INT NOT NULL, Filler CHAR(100) NOT NULL DEFAULT 'x');
        CREATE INDEX IX_HpT_Code ON dbo.HpT (Code) INCLUDE (ParentId, Amount);
        CREATE TABLE dbo.HpOther (Id INT NOT NULL PRIMARY KEY CLUSTERED, ParentId INT NOT NULL, Code INT NOT NULL, Amount INT NOT NULL, Filler CHAR(100) NOT NULL DEFAULT 'x');
        CREATE TABLE dbo.HpHeap (A INT NOT NULL);
        GO
        INSERT dbo.HpT (Id, ParentId, Code, Amount)
        SELECT TOP (20000) n, n / 2, n % 700, n % 1000 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns a CROSS JOIN sys.all_columns b) x ORDER BY n;
        INSERT dbo.HpOther (Id, ParentId, Code, Amount) SELECT Id, ParentId, Code, Amount FROM dbo.HpT WHERE Id <= 5000;
        INSERT dbo.HpHeap (A) SELECT Code FROM dbo.HpT;
        UPDATE STATISTICS dbo.HpT WITH FULLSCAN;
        UPDATE STATISTICS dbo.HpOther WITH FULLSCAN;
        CREATE STATISTICS S_HpHeap_A ON dbo.HpHeap (A) WITH FULLSCAN;
        """;

    [Theory]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Id < 2;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Id < 50;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Id < 1000;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Id < 10000;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT TOP (10) Id + 100000, ParentId, Code, Amount FROM dbo.HpT;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount, Filler) SELECT Id + 100000, ParentId, Code, Amount, Filler FROM dbo.HpT;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT WHERE Code = 5;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpOther;")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT A FROM dbo.HpHeap;")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT TOP (100) A FROM dbo.HpHeap ORDER BY A;")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT DISTINCT A FROM dbo.HpHeap;")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT A FROM dbo.HpHeap GROUP BY A HAVING COUNT(*) > 1;")]
    [InlineData("DELETE TOP (10) FROM dbo.HpT;")]
    [InlineData("DELETE dbo.HpT WHERE Code = 5;")]
    [InlineData("DELETE dbo.HpT WHERE Code < 100;")]
    [InlineData("DELETE dbo.HpT WHERE Id < 100;")]
    [InlineData("DELETE dbo.HpT WHERE Id = 5;")]
    [InlineData("INSERT dbo.HpT (Id, ParentId, Code, Amount) SELECT Id + 100000, ParentId, Code, Amount FROM dbo.HpT OPTION (USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT A FROM dbo.HpHeap OPTION (MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT A FROM dbo.HpHeap WHERE A % 3 = 1 OPTION (MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));")]
    [InlineData("INSERT dbo.HpHeap (A) SELECT DISTINCT A FROM dbo.HpHeap OPTION (MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));")]
    public async Task EagerSpoolIsReportedExactlyWhenTheServerAddsOne(string statement)
    {
        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var parsed = SqlScriptParser.ParseText("test.sql", statement);
        var bound = SqlAlgebrizer.Bind(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0], catalog);
        var result = CascadesEngine.OptimizeRelOp(
            QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog),
            bound.ColRefs,
            CardinalityModelOptions.From(catalog),
            CostModelContext.From(catalog),
            hints: bound.QueryHints,
            catalog: catalog,
            target: bound.Target);
        var serverPlan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, statement);

        Assert.True(result.Halloween is not null, result.HalloweenDecline ?? result.UnmodeledReason ?? "no decline reason recorded");
        Assert.Equal(serverPlan.Contains("LogicalOp=\"Eager Spool\"", StringComparison.Ordinal), result.Halloween == HalloweenOutcome.EagerSpool);
    }
}
