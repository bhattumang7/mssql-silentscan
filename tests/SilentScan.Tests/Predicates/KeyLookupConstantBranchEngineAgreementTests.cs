using Microsoft.Data.SqlClient;

namespace SilentScan.Tests.Predicates;

public sealed class KeyLookupConstantBranchFixture : ScannedDatabaseFixture
{
    protected override string Script =>
        "CREATE TABLE dbo.T (id INT NOT NULL PRIMARY KEY, c VARCHAR(30) NOT NULL, d VARCHAR(50) NULL);\n"
        + "CREATE INDEX IX_T_c ON dbo.T (c);\n"
        + "INSERT INTO dbo.T (id, c, d) VALUES (1, 'a', 'x'), (2, 'b', 'y');\nGO\n"
        + string.Concat(KeyLookupConstantBranchEngineAgreementTests.Shapes.Select(shape =>
            $"CREATE PROCEDURE dbo.{shape.Name} AS {shape.Body}\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.IndexCoverageKeyLookupProneIndexRuleId)]
public sealed class KeyLookupConstantBranchEngineAgreementTests(KeyLookupConstantBranchFixture fixture)
    : IClassFixture<KeyLookupConstantBranchFixture>
{
    internal sealed record Shape(string Name, string Body, string Marker, bool Runs);

    internal static readonly Shape[] Shapes =
    [
        new("Branch_TrueThen", "IF 1 = 1 SELECT x.d FROM dbo.T x WHERE x.c = 'marker_true_then';", "marker_true_then", true),
        new("Branch_FalseThen", "IF 1 = 0 SELECT x.d FROM dbo.T x WHERE x.c = 'marker_false_then';", "marker_false_then", false),
        new("Branch_TrueElse", "IF 1 = 1 SELECT 1 ELSE SELECT x.d FROM dbo.T x WHERE x.c = 'marker_true_else';", "marker_true_else", false),
        new("Branch_FalseElse", "IF 1 = 0 SELECT 1 ELSE SELECT x.d FROM dbo.T x WHERE x.c = 'marker_false_else';", "marker_false_else", true),
    ];

    public static TheoryData<string> ShapeNames()
    {
        var data = new TheoryData<string>();
        foreach (var shape in Shapes)
        {
            data.Add(shape.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ShapeNames))]
    public async Task KeyLookupIsReportedOnlyForStatementsTheEngineCompilesWhenTheProcedureRuns(string name)
    {
        var shape = Shapes.Single(s => s.Name == name);
        Assert.Equal(2, fixture.Servers.Count);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await using (var run = new SqlCommand($"EXEC dbo.{name};", connection))
            {
                await run.ExecuteNonQueryAsync();
            }

            Assert.Equal(shape.Runs, await HasCompiledStatementAsync(connection, shape.Marker));
        }

        foreach (var server in fixture.Servers)
        {
            var published = ScannedDatabaseFixture.PublishedLocations(
                server.Report, id => id.StartsWith(FindingRuleIds.IndexCoverageKeyLookupProneIndexRuleId, StringComparison.Ordinal));
            Assert.Equal(shape.Runs, published.Any(p => ScannedDatabaseFixture.NamesProcedure(p, name)));
        }
    }

    private static async Task<bool> HasCompiledStatementAsync(SqlConnection connection, string marker)
    {
        const string sql = """
            SELECT COUNT(*)
            FROM sys.dm_exec_query_stats qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
            WHERE SUBSTRING(t.text, qs.statement_start_offset / 2 + 1,
                  (CASE WHEN qs.statement_end_offset = -1 THEN DATALENGTH(t.text) ELSE qs.statement_end_offset END - qs.statement_start_offset) / 2 + 1)
                  LIKE '%' + @marker + '%'
              AND t.text LIKE '%CREATE PROCEDURE%';
            """;
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@marker", marker);
        return (int)(await command.ExecuteScalarAsync())! > 0;
    }
}
