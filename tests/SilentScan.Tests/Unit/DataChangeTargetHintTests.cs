using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class DataChangeTargetHintTests
{
    private const string Ddl = """
        CREATE TABLE dbo.t(a int NOT NULL PRIMARY KEY CLUSTERED, b int NOT NULL, c int NOT NULL);
        CREATE INDEX ix_b ON dbo.t(b);
        """;

    [Theory]
    [InlineData("UPDATE dbo.t WITH (FORCESEEK) SET c = 1 WHERE b = 5", 10724)]
    [InlineData("DELETE FROM dbo.t WITH (FORCESEEK) WHERE b = 5", 10724)]
    [InlineData("UPDATE dbo.t WITH (FORCESCAN) SET c = 1 WHERE b = 5", 10745)]
    [InlineData("UPDATE dbo.t WITH (NOLOCK) SET c = 1 WHERE b = 5", 1065)]
    [InlineData("UPDATE t SET c = 1 FROM dbo.t AS t WITH (FORCESEEK) WHERE t.b = 5", null)]
    [InlineData("MERGE dbo.t WITH (FORCESEEK) AS t USING (VALUES (5, 1)) AS s (b, c) ON t.b = s.b WHEN MATCHED THEN UPDATE SET c = s.c;", null)]
    public void AHintOnADataChangeTargetRaisesTheServerError(string sql, int? number)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!).Batches[0].Statements[0];

        Assert.Equal(number, SqlAlgebrizer.Bind(statement, catalog).ColRefs.HintError);
    }
}
