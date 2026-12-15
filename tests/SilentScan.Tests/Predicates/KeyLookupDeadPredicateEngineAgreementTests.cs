using Microsoft.Data.SqlClient;

namespace SilentScan.Tests.Predicates;

public sealed class KeyLookupDeadPredicateFixture : ScannedDatabaseFixture
{
    protected override string Script =>
        "CREATE TABLE dbo.T (id INT NOT NULL PRIMARY KEY, n INT NOT NULL CONSTRAINT CK_T_n CHECK (n > 0), c VARCHAR(30) NOT NULL, d VARCHAR(50) NULL);\n"
        + "CREATE INDEX IX_T_c ON dbo.T (c);\n"
        + "INSERT INTO dbo.T (id, n, c, d) VALUES (1, 1, 'a', 'x'), (2, 2, 'b', 'y');\nGO\n"
        + string.Concat(KeyLookupDeadPredicateEngineAgreementTests.Shapes.Select(shape =>
            $"CREATE PROCEDURE dbo.Live_{shape.Name} AS SELECT x.d FROM dbo.T x WHERE {shape.Live};\nGO\n"
            + $"CREATE PROCEDURE dbo.Dead_{shape.Name} AS SELECT x.d FROM dbo.T x WHERE {shape.Dead};\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.IndexCoverageKeyLookupProneIndexRuleId)]
public sealed class KeyLookupDeadPredicateEngineAgreementTests(KeyLookupDeadPredicateFixture fixture)
    : IClassFixture<KeyLookupDeadPredicateFixture>
{
    internal sealed record Shape(string Name, string Live, string Dead);

    internal static readonly Shape[] Shapes =
    [
        new("TextEqualities", "x.c = 'a'", "x.c = 'a' AND x.c = 'b'"),
        new("CheckConstraint", "x.c = 'a' AND x.n > 0", "x.c = 'a' AND x.n < 0"),
        new("ConstantFalse", "x.c = 'a' AND 1 = 1", "x.c = 'a' AND 1 = 0"),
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
    public async Task KeyLookupIsReportedOnlyWhereTheEngineDoesNotFoldThePredicateToEmpty(string name)
    {
        var shape = Shapes.Single(s => s.Name == name);
        Assert.Equal(2, fixture.Servers.Count);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            Assert.True(await CountAsync(connection, shape.Live) > 0, $"{name} on {server.Label}: the live predicate returned no rows.");
            Assert.Equal(0, await CountAsync(connection, shape.Dead));
            Assert.Contains("Constant Scan", await EstimatedPlanAsync(connection, shape.Dead), StringComparison.Ordinal);
            Assert.DoesNotContain("Constant Scan", await EstimatedPlanAsync(connection, shape.Live), StringComparison.Ordinal);
        }

        foreach (var server in fixture.Servers)
        {
            var published = ScannedDatabaseFixture.PublishedLocations(
                server.Report, id => id.StartsWith(FindingRuleIds.IndexCoverageKeyLookupProneIndexRuleId, StringComparison.Ordinal));
            Assert.True(published.Any(p => ScannedDatabaseFixture.NamesProcedure(p, "Live_" + name)), $"{name}: nothing reported on the live predicate.");
            Assert.False(published.Any(p => ScannedDatabaseFixture.NamesProcedure(p, "Dead_" + name)), $"{name}: reported on the empty predicate.");
        }
    }

    private static async Task<int> CountAsync(SqlConnection connection, string predicate)
    {
        await using var command = new SqlCommand($"SELECT COUNT(*) FROM dbo.T x WHERE {predicate};", connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> EstimatedPlanAsync(SqlConnection connection, string predicate)
    {
        await using (var on = new SqlCommand("SET SHOWPLAN_XML ON;", connection))
        {
            await on.ExecuteNonQueryAsync();
        }

        try
        {
            await using var command = new SqlCommand($"SELECT x.d FROM dbo.T x WHERE {predicate};", connection);
            return (string)(await command.ExecuteScalarAsync())!;
        }
        finally
        {
            await using var off = new SqlCommand("SET SHOWPLAN_XML OFF;", connection);
            await off.ExecuteNonQueryAsync();
        }
    }
}
