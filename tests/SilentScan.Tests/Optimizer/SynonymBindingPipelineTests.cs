using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class SynonymBindingPipelineTests
{
    private const string Schema = """
        CREATE TABLE dbo.plain(id int);
        GO
        CREATE SYNONYM dbo.alias FOR dbo.plain;
        """;

    private static IReadOnlyList<BoundOutputColumn> Bind(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment).Batches[0].Statements.OfType<SelectStatement>().Single();
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);
        return binder.Bind(new QueryTreeBuilder(session, binder.Arena).Build(statement));
    }

    [Theory]
    [InlineData("SELECT id FROM dbo.alias;")]
    [InlineData("SELECT alias.id FROM dbo.alias;")]
    [InlineData("SELECT 1 FROM dbo.alias, dbo.plain;")]
    [InlineData("SELECT 1 FROM dbo.plain, dbo.alias;")]
    public void ASynonymBindsAsItsOwnTableReference(string sql) => Assert.Single(Bind(sql));

    [Fact]
    public void ASynonymNamedTwiceIsADuplicate() =>
        Assert.Equal(1013, Assert.Throws<EngineErrorException>(() => Bind("SELECT 1 FROM dbo.alias, dbo.alias;")).Number);
}
