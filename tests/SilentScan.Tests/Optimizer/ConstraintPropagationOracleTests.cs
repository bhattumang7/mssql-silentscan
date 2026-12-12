using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class ConstraintPropagationOracleTests : OracleTestFixture
{
    private const string SchemaDdl = """
        CREATE TABLE dbo.T1 (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
        GO
        CREATE TABLE dbo.T2 (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
        GO
        """;

    protected override string Ddl => SchemaDdl;

    [Theory]
    [InlineData(
        "SELECT g.Id FROM (SELECT TOP (100) Id FROM dbo.T1 WHERE Id > 10 GROUP BY Id ORDER BY Id) AS g WHERE g.Id < 5;",
        "SELECT g.Id FROM (SELECT TOP (100) Id FROM dbo.T1 WHERE Id > 10 GROUP BY Id ORDER BY Id) AS g WHERE g.Id > 15;")]
    [InlineData(
        "SELECT u.Id FROM (SELECT Id FROM (SELECT TOP (100) Id FROM dbo.T1 WHERE Id > 10 ORDER BY Id) AS a UNION ALL SELECT Id FROM (SELECT TOP (100) Id FROM dbo.T2 WHERE Id > 20 ORDER BY Id) AS b) AS u WHERE u.Id < 5;",
        "SELECT u.Id FROM (SELECT Id FROM (SELECT TOP (100) Id FROM dbo.T1 WHERE Id > 10 ORDER BY Id) AS a UNION ALL SELECT Id FROM (SELECT TOP (100) Id FROM dbo.T2 WHERE Id > 20 ORDER BY Id) AS b) AS u WHERE u.Id > 25;")]
    [InlineData(
        "SELECT d.Id FROM (SELECT TOP (100) l.Id FROM (SELECT Id FROM dbo.T1 WHERE Id > 10) AS l LEFT JOIN dbo.T2 AS r ON l.Id = r.Id) AS d WHERE d.Id < 5;",
        "SELECT d.Id FROM (SELECT TOP (100) l.Id FROM (SELECT Id FROM dbo.T1 WHERE Id > 10) AS l LEFT JOIN dbo.T2 AS r ON l.Id = r.Id) AS d WHERE d.Id > 15;")]
    public async Task ContradictionAcrossGroupByUnionAllOrOuterJoin_FoldsToEmptyMatchingSqlServer(
        string emptySql, string nonEmptyControlSql)
    {
        var ddlParsed = SqlScriptParser.ParseText("ddl.sql", SchemaDdl);
        var catalog = CatalogBuilder.Build([ddlParsed]);

        var emptyParsed = SqlScriptParser.ParseText("empty.sql", emptySql);
        var emptySelect = (Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement)((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)emptyParsed.Fragment!).Batches[0].Statements[0];
        var boundEmpty = SqlAlgebrizer.Bind(emptySelect, catalog);
        var normalizedEmpty = QueryNormalizer.Normalize(boundEmpty.Root, boundEmpty.ColRefs, catalog);
        var ctg = Assert.IsType<RelConstTableGet>(normalizedEmpty);
        Assert.Equal(0, ctg.RowCount);

        var controlParsed = SqlScriptParser.ParseText("control.sql", nonEmptyControlSql);
        var controlSelect = (Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement)((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)controlParsed.Fragment!).Batches[0].Statements[0];
        var boundControl = SqlAlgebrizer.Bind(controlSelect, catalog);
        var normalizedControl = QueryNormalizer.Normalize(boundControl.Root, boundControl.ColRefs, catalog);
        Assert.IsNotType<RelConstTableGet>(normalizedControl);

        var capture = new PlanXmlCapture(Options);
        var emptyPlan = await capture.CaptureAsync(DatabaseName, emptySql);
        var controlPlan = await capture.CaptureAsync(DatabaseName, nonEmptyControlSql);
        Assert.Contains("Constant Scan", emptyPlan, StringComparison.Ordinal);
        Assert.DoesNotContain("IndexScan", emptyPlan, StringComparison.Ordinal);
        Assert.Contains("IndexScan", controlPlan, StringComparison.Ordinal);
    }
}
