using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Verify;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class TableReferenceBindingOracleTests
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public static TheoryData<string, int> Cases => new()
    {
        { "WITH c AS (SELECT 1 a) SELECT * FROM c(1)", 215 },
        { "SELECT * FROM #t(1)", 215 },
        { "SELECT * FROM sys.fn_helpcollations", 216 },
        { "SELECT * FROM #t WITH (NOEXPAND)", 8171 },
        { "SELECT * FROM #t WITH (SNAPSHOT)", 367 },
        { "SELECT * FROM #t FOR SYSTEM_TIME ALL", 13544 },
        { "WITH c AS (SELECT 1 a) SELECT * FROM c FOR SYSTEM_TIME ALL", 13544 },
        { "SELECT * FROM #t OPTION (TABLE HINT(#t, NOLOCK))", 8722 },
        { "SELECT * FROM #t WITH (NOLOCK) OPTION (TABLE HINT(#t, NOLOCK))", 0 },
        { "SELECT * FROM #t WITH (NOLOCK) OPTION (TABLE HINT(#t))", 8722 },
        { "SELECT * FROM #t OPTION (TABLE HINT(#t, NOLOCK), TABLE HINT(#t, NOLOCK))", 8720 },
        { "SELECT * FROM #t", 0 },
    };

    private static TableReferenceFacts FactsFor(string statement) => statement switch
    {
        "WITH c AS (SELECT 1 a) SELECT * FROM c(1)" => new TableReferenceFacts { ResolvesToCte = true, HasArgument = true },
        "SELECT * FROM #t(1)" => new TableReferenceFacts { IsTable = true, HasArgument = true, ArgumentCount = 1 },
        "SELECT * FROM sys.fn_helpcollations" => new TableReferenceFacts { IsTableFunction = true },
        "SELECT * FROM #t WITH (NOEXPAND)" => new TableReferenceFacts { IsTable = true, HasArgument = true, ArgumentIsKeywordHint = true, NoExpandHint = true },
        "SELECT * FROM #t WITH (SNAPSHOT)" => new TableReferenceFacts { IsTable = true, HasArgument = true, ArgumentIsKeywordHint = true, SnapshotHint = true },
        "SELECT * FROM #t FOR SYSTEM_TIME ALL" => new TableReferenceFacts { IsTable = true, HasTemporalClause = true },
        "WITH c AS (SELECT 1 a) SELECT * FROM c FOR SYSTEM_TIME ALL" => new TableReferenceFacts { ResolvesToCte = true, HasTemporalClause = true },
        "SELECT * FROM #t OPTION (TABLE HINT(#t, NOLOCK))" => new TableReferenceFacts { IsTable = true, HasHintsObject = true, OptionHints = [new OptionTableHint(true, false, false, 0x40)] },
        "SELECT * FROM #t WITH (NOLOCK) OPTION (TABLE HINT(#t, NOLOCK))" => new TableReferenceFacts { IsTable = true, HasHintsObject = true, TableHintFlags = 0x40, OptionHints = [new OptionTableHint(true, false, false, 0x40)] },
        "SELECT * FROM #t WITH (NOLOCK) OPTION (TABLE HINT(#t))" => new TableReferenceFacts { IsTable = true, HasHintsObject = true, TableHintFlags = 0x40, OptionHints = [new OptionTableHint(true, false, false, 0)] },
        _ => new TableReferenceFacts { IsTable = true },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Check_ReportsTheErrorTheEngineRaisesFirst(string statement, int expected)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(database: null));
        await connection.OpenAsync();
        var escaped = statement.Replace("'", "''", StringComparison.Ordinal);
        var sql = $"BEGIN TRY EXEC sp_executesql N'CREATE TABLE #t(a int); {escaped}'; SELECT 0; END TRY BEGIN CATCH SELECT ERROR_NUMBER(); END CATCH";
        await using var command = new SqlCommand(sql, connection);
        var engine = Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        var hints = new QueryHintList(StringComparer.OrdinalIgnoreCase);
        var parse = statement.Contains("TABLE HINT(#t, NOLOCK), TABLE HINT(#t, NOLOCK)", StringComparison.Ordinal) ? new[] { hints.Add(QueryHintKind.TableHint, "#t"), hints.Add(QueryHintKind.TableHint, "#t") }.Max() : 0;
        var raised = new BindErrors();
        TableReferenceBinding.Check(FactsFor(statement), raised);
        var errors = raised.Raised;
        var tool = parse != 0 ? parse : errors.Count == 0 ? 0 : errors[0].Number;
        Assert.Equal(expected, engine);
        Assert.Equal(engine, tool);
    }
}
