using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
public sealed class TableHintOracleTests : OracleTestFixture
{
    private const string Tables = "CREATE TABLE dbo.a(id int NOT NULL, k int NULL, INDEX i1 (k), INDEX i2 (id));";

    private static readonly string[] Statements =
    [
        "SELECT id FROM dbo.a WITH (NOLOCK);",
        "SELECT id FROM dbo.a WITH (NOLOCK, HOLDLOCK);",
        "SELECT id FROM dbo.a WITH (NOLOCK, NOLOCK);",
        "SELECT id FROM dbo.a WITH (READUNCOMMITTED, NOLOCK);",
        "SELECT id FROM dbo.a WITH (TABLOCK, PAGLOCK);",
        "SELECT id FROM dbo.a WITH (HOLDLOCK, SERIALIZABLE);",
        "SELECT id FROM dbo.a WITH (READPAST, SERIALIZABLE);",
        "SELECT id FROM dbo.a WITH (INDEX(i1));",
        "SELECT id FROM dbo.a WITH (INDEX(i1, i2));",
        "SELECT id FROM dbo.a WITH (INDEX(i1), INDEX(i2));",
        "SELECT id FROM dbo.a WITH (INDEX(i1), NOLOCK, INDEX(i2));",
        "SELECT id FROM dbo.a WITH (NOLOCK, INDEX(i1), INDEX(i2));",
        "SELECT id FROM dbo.a WITH (FORCESEEK, FORCESCAN) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (FORCESCAN, INDEX(i1, i2)) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (FORCESCAN, INDEX(i1)) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (FORCESEEK, INDEX(i1, i2)) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (FORCESEEK(i1(k))) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (FORCESEEK(i1(k)), FORCESEEK) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (FORCESEEK(i1(k)), FORCESCAN) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (FORCESEEK(i1(k)), INDEX(i1)) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (INDEX(i1), FORCESEEK(i1(k))) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (FORCESEEK(i1(k)), FORCESEEK(i1(k))) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (FORCESEEK(0(k))) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (SPATIAL_WINDOW_MAX_CELLS = 512, SPATIAL_WINDOW_MAX_CELLS = 512);",
        "SELECT id FROM dbo.a TABLESAMPLE (10 PERCENT);",
        "SELECT id FROM dbo.a TABLESAMPLE (10 ROWS) WITH (NOLOCK);",
        "SELECT id FROM dbo.a WITH (KEEPIDENTITY);",
        "SELECT id FROM dbo.a WITH (IGNORE_TRIGGERS);",
        "DELETE dbo.a WITH (NOLOCK);",
        "DELETE dbo.a WITH (READUNCOMMITTED);",
        "DELETE dbo.a WITH (READPAST);",
        "DELETE dbo.a WITH (TABLOCK);",
        "DELETE dbo.a WITH (FORCESEEK) WHERE k = 1;",
        "DELETE dbo.a WITH (FORCESCAN) WHERE k = 1;",
        "DELETE dbo.a WITH (INDEX(i1)) WHERE k = 1;",
        "UPDATE dbo.a WITH (NOLOCK) SET k = 1;",
        "UPDATE dbo.a WITH (READPAST) SET k = 1;",
        "UPDATE dbo.a WITH (FORCESEEK) SET k = 1 WHERE k = 2;",
        "UPDATE dbo.a WITH (NOLOCK, HOLDLOCK) SET k = 1;",
        "SELECT id FROM dbo.a WITH (IGNORE_CONSTRAINTS);",
        "SELECT id FROM dbo.a WITH (READPAST, HOLDLOCK);",
        "SELECT id FROM dbo.a WITH (READPAST, NOLOCK);",
        "SELECT id FROM dbo.a WITH (READPAST, READCOMMITTED);",
        "SELECT id FROM dbo.a WITH (READPAST, REPEATABLEREAD);",
        "SELECT id FROM dbo.a WITH (READPAST, READCOMMITTEDLOCK);",
        "SELECT id FROM dbo.a WITH (READPAST, SNAPSHOT);",
        "SELECT id FROM dbo.a WITH (INDEX(nope));",
        "SELECT id FROM dbo.a WITH (INDEX(0));",
        "SELECT id FROM dbo.a WITH (INDEX(1));",
        "SELECT id FROM dbo.a WITH (INDEX(0, i1));",
        "SELECT id FROM dbo.a WITH (INDEX(0, 0));",
        "SELECT id FROM dbo.a WITH (FORCESEEK(i1(id))) WHERE id = 1;",
        "SELECT id FROM dbo.a WITH (FORCESEEK(i1(k, id))) WHERE k = 1 AND id = 2;",
        "SELECT id FROM dbo.a WITH (FORCESEEK(i1(zz))) WHERE k = 1;",
        "SELECT id FROM dbo.a WITH (INDEX(nope), IGNORE_TRIGGERS);",
        "SELECT id FROM dbo.a WITH (INDEX(nope), READPAST, SERIALIZABLE);",
        "DELETE dbo.a WITH (IGNORE_TRIGGERS);",
        "DELETE dbo.a WITH (IGNORE_CONSTRAINTS);",
        "DELETE dbo.a WITH (READPAST, HOLDLOCK);",
        "UPDATE dbo.a WITH (KEEPIDENTITY) SET k = 1;",
        "UPDATE dbo.a WITH (KEEPDEFAULTS) SET k = 1;",
        "UPDATE dbo.a SET k = 1 FROM dbo.a WITH (IGNORE_TRIGGERS);",
        "UPDATE dbo.a WITH (IGNORE_TRIGGERS) SET k = 1 FROM dbo.a;",
        "UPDATE dbo.a WITH (TABLOCK) SET k = 1 FROM dbo.a WITH (PAGLOCK);",
        "UPDATE dbo.a WITH (PAGLOCK) SET k = 1 FROM dbo.a WITH (PAGLOCK);",
        "UPDATE dbo.a WITH (SNAPSHOT) SET k = 1 FROM dbo.a;",
        "UPDATE dbo.a WITH (UPDLOCK) SET k = 1 FROM dbo.a WITH (XLOCK);",
        "UPDATE dbo.a WITH (HOLDLOCK) SET k = 1 FROM dbo.a WITH (READPAST);",
        "DELETE dbo.a FROM dbo.a WITH (INDEX(nope));",
    ];

    private static readonly string[] StepsNotPorted =
    [
        "engine 8622, tool 0: SELECT id FROM dbo.a WITH (FORCESCAN, INDEX(i1)) WHERE k = 1;",
        "engine 1069, tool not parsed: DELETE dbo.a WITH (INDEX(i1)) WHERE k = 1;",
    ];

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => Tables;

    [Fact]
    public async Task EachHintListRaisesTheFirstErrorOfTheEngine()
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Tables)]);
        await using var connection = await OpenConnectionAsync();
        var differences = new List<string>();
        foreach (var sql in Statements)
        {
            var engine = await FirstErrorAsync(connection, sql);
            var tool = FirstError(catalog, sql);
            if (engine != tool)
            {
                differences.Add($"engine {engine}, tool {tool}: {sql}");
            }
        }

        Assert.Equal(StepsNotPorted, differences);
    }

    private static async Task<string> FirstErrorAsync(SqlConnection connection, string sql)
    {
        try
        {
            await ExecuteAsync(connection, sql);
            return "0";
        }
        catch (SqlException exception)
        {
            return $"{exception.Errors[0].Number}";
        }
    }

    private static string FirstError(DatabaseCatalog catalog, string sql)
    {
        var parsed = SqlScriptParser.ParseText("q.sql", sql);
        if (((TSqlScript)parsed.Fragment).Batches.SelectMany(batch => batch.Statements).SingleOrDefault() is not { } statement)
        {
            return "not parsed";
        }

        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);
        var builder = new QueryTreeBuilder(session, binder.Arena);
        try
        {
            var tree = statement switch
            {
                SelectStatement select => builder.Build(select),
                DeleteStatement delete => builder.Build(delete),
                UpdateStatement update => builder.Build(update),
                _ => throw new NotSupportedException(statement.GetType().Name),
            };
            if (statement is SelectStatement)
            {
                binder.Bind(tree);
                binder.PrepareForOptimization(tree);
            }
            else
            {
                binder.BindModification(tree);
            }
        }
        catch (EngineErrorException exception)
        {
            return $"{(session.Errors.Raised.Count > 0 ? session.Errors.Raised[0].Number : exception.Number)}";
        }
        catch (NotSupportedException exception)
        {
            return $"unsupported ({exception.Message})";
        }

        return session.Errors.Raised.Count > 0 ? $"{session.Errors.Raised[0].Number}" : "0";
    }
}
