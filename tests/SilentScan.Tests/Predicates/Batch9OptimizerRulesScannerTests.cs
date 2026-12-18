using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Predicates;

public sealed class Batch9OptimizerRulesScannerTests
{
    private static IReadOnlyList<ControlFlowRiskFinding> Scan(string sql, int? compat = null)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = compat;
        return ControlFlowRiskScanner.Scan(result, catalog);
    }

    [Fact]
    public void JsonIndexUpdate_LobSelfRefDml_MstvfColArg_WideExchange_TablockNci_And_BatchModeDisqualifiers_Fire()
    {
        const string jsonSql = """
            CREATE TABLE dbo.Docs (Id INT NOT NULL PRIMARY KEY, Payload JSON NOT NULL);
            GO
            CREATE JSON INDEX IX_Docs_Payload ON dbo.Docs(Payload);
            GO
            UPDATE dbo.Docs SET Payload = JSON_MODIFY(Payload, '$.a', 9);
            """;
        Assert.Contains(Scan(jsonSql), f => f.Kind == ControlFlowRiskFindingKind.NoParallelForJsonIndexUpdate);

        const string lobDeleteSql = """
            CREATE TABLE dbo.LobT (Id INT NOT NULL PRIMARY KEY, Grp INT NOT NULL, Body VARCHAR(MAX) NULL);
            GO
            DELETE t FROM dbo.LobT t WHERE EXISTS (SELECT 1 FROM dbo.LobT s WHERE s.Grp = t.Grp);
            """;
        Assert.Contains(Scan(lobDeleteSql), f => f.Kind == ControlFlowRiskFindingKind.LobSelfReferencingDml);

        const string mstvfSql = """
            CREATE FUNCTION dbo.fn_Ms(@x INT) RETURNS @r TABLE (V INT) AS BEGIN INSERT @r VALUES (@x); RETURN; END;
            GO
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY, CustomerId INT NOT NULL);
            GO
            SELECT * FROM dbo.Orders o CROSS APPLY dbo.fn_Ms(o.CustomerId);
            """;
        Assert.Contains(Scan(mstvfSql), f => f.Kind == ControlFlowRiskFindingKind.MstvfWithNonConstantArgument);

        var cols = string.Join(", ", Enumerable.Range(1, 2047).Select(i => $"1 AS c{i}"));
        var wideSql = $"SELECT {cols} FROM dbo.Orders ORDER BY c1;";
        Assert.Contains(Scan($"CREATE TABLE dbo.Orders (Id INT NOT NULL);\nGO\n{wideSql}"), f => f.Kind == ControlFlowRiskFindingKind.WideExchangeColumnLimit);

        const string tablockNciSql = """
            CREATE TABLE dbo.HeapT (Id INT NOT NULL, Val INT NOT NULL);
            CREATE NONCLUSTERED INDEX IX_HeapT_Val ON dbo.HeapT(Val);
            CREATE TABLE dbo.Stage (Id INT NOT NULL, Val INT NOT NULL);
            GO
            INSERT INTO dbo.HeapT WITH (TABLOCK) SELECT Id, Val FROM dbo.Stage;
            """;
        Assert.Contains(Scan(tablockNciSql, compat: 170), f => f.Kind == ControlFlowRiskFindingKind.TablockInsertWithNciForcedSerial);

        const string batchWinSql = """
            CREATE TABLE dbo.Cci (Id INT NOT NULL, Grp INT NOT NULL, Val INT NOT NULL, Body VARCHAR(MAX) NULL);
            CREATE CLUSTERED COLUMNSTORE INDEX CCI_Cci ON dbo.Cci;
            GO
            SELECT FIRST_VALUE(Val) OVER (PARTITION BY Grp ORDER BY Id) FROM dbo.Cci;
            SELECT Id FROM dbo.Cci ORDER BY Body;
            """;
        Assert.Equal(2, Scan(batchWinSql, compat: 160).Count(f => f.Kind == ControlFlowRiskFindingKind.BatchModeWindowOrSortDisqualifier));
    }

    [Fact]
    public void ForcedSerial_JsonIndexPathCoverage_And_BatchModeLob170Gate_MatchEngine()
    {
        var fsParsed = SqlScriptParser.ParseText("fs.sql", """
            CREATE TABLE dbo.XmlT (Id INT NOT NULL, X XML NOT NULL);
            GO
            SELECT HAS_EXTERNAL_POLICY_ACTIONS_BY_NAME(NULL, 'dbo', 'XmlT', 'SELECT', NULL, NULL) FROM dbo.XmlT;
            UPDATE dbo.XmlT SET X.modify('replace value of (/a/text())[1] with "b"');
            """);
        var fsFindings = ForcedSerialScanner.Scan(fsParsed, catalog: CatalogBuilder.Build([fsParsed]));
        Assert.Equal(2, fsFindings.Count(f => f.Kind == ForcedSerialFindingKind.NonParallelizableIntrinsic));

        var jvParsed = SqlScriptParser.ParseText("j.sql", "SELECT JSON_VALUE(j, '$.arr[0]'), JSON_CONTAINS(j, N'a' COLLATE Latin1_General_100_CS_AS, '$.s') FROM dbo.J;");
        var sel = (Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement)((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)jvParsed.Fragment).Batches[0].Statements[0];
        var qs = (Microsoft.SqlServer.TransactSql.ScriptDom.QuerySpecification)sel.QueryExpression;
        var jvCall = (Microsoft.SqlServer.TransactSql.ScriptDom.FunctionCall)((Microsoft.SqlServer.TransactSql.ScriptDom.SelectScalarExpression)qs.SelectElements[0]).Expression;
        var jcCall = (Microsoft.SqlServer.TransactSql.ScriptDom.FunctionCall)((Microsoft.SqlServer.TransactSql.ScriptDom.SelectScalarExpression)qs.SelectElements[1]).Expression;
        Assert.True(JsonIndexPathCoverage.IsPredicateEligible(jvCall, new Microsoft.SqlServer.TransactSql.ScriptDom.StringLiteral { Value = "x" }, new SqlType(SqlTypeCategory.NVarChar, Length: 1), Microsoft.SqlServer.TransactSql.ScriptDom.BooleanComparisonType.Equals, _ => null));
        Assert.False(JsonIndexPathCoverage.IsPredicateEligible(jcCall, new Microsoft.SqlServer.TransactSql.ScriptDom.IntegerLiteral { Value = "1" }, new SqlType(SqlTypeCategory.Int), Microsoft.SqlServer.TransactSql.ScriptDom.BooleanComparisonType.Equals, _ => null));

        var vmax = new SqlType(SqlTypeCategory.VarChar, IsMax: true);
        Assert.False(EngineOperatorCostVerifier.IsBatchModeEligibleType(vmax, allowMaxStringOrBinaryLob: false));
        Assert.True(EngineOperatorCostVerifier.IsBatchModeEligibleType(vmax, allowMaxStringOrBinaryLob: true));
    }
}
