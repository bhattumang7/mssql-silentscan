using Microsoft.Data.SqlClient;

namespace SilentScan.Tests.Predicates;

public sealed class ContradictionConsumerFixture : ScannedDatabaseFixture
{
    protected override string Script =>
        "CREATE TABLE dbo.Parent (a INT NOT NULL, b INT NOT NULL, CONSTRAINT PK_Parent PRIMARY KEY (a, b));\n"
        + "CREATE TABLE dbo.Child (a INT NOT NULL, b INT NOT NULL, n INT NOT NULL, c VARCHAR(30) NOT NULL, "
        + "CONSTRAINT FK_Child_Parent FOREIGN KEY (a, b) REFERENCES dbo.Parent (a, b));\n"
        + "CREATE INDEX IX_Child_a_b ON dbo.Child (a, b);\n"
        + "CREATE TABLE dbo.Source (a INT NOT NULL, v INT NULL);\n"
        + "INSERT INTO dbo.Parent (a, b) VALUES (1, 1), (1, 2);\n"
        + "INSERT INTO dbo.Child (a, b, n, c) VALUES (1, 1, 7, '1.54'), (1, 2, 7, '1.54');\n"
        + "INSERT INTO dbo.Source (a, v) VALUES (1, NULL), (1, 3);\nGO\n"
        + string.Concat(ContradictionConsumerEngineAgreementTests.Cases.Select(c =>
            $"CREATE PROCEDURE dbo.{c.Live} @filter INT = NULL AS BEGIN {c.Statement(ContradictionConsumerEngineAgreementTests.LivePredicate)}; END\nGO\n"
            + $"CREATE PROCEDURE dbo.{c.Control} @filter INT = NULL AS BEGIN {c.Statement(ContradictionConsumerEngineAgreementTests.DeadPredicate)}; END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
[Trait("Rule", FindingRuleIds.NotInNullableSubqueryRuleId)]
[Trait("Rule", FindingRuleIds.NonUniqueUpdateSourceRuleId)]
[Trait("Rule", FindingRuleIds.QueryAntiPatternDistinctMaskingJoinFanoutRuleId)]
[Trait("Rule", FindingRuleIds.CompositeIndexLeadingColumnRuleId)]
[Trait("Rule", FindingRuleIds.CatchAllPredicateRuleId)]
[Trait("Rule", FindingRuleIds.CartesianJoinCommaJoinRuleId)]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
[Trait("Rule", FindingRuleIds.LocalVariablePredicateRuleId)]
[Trait("Rule", FindingRuleIds.ParameterReassignmentPredicateRuleId)]
[Trait("Rule", FindingRuleIds.IndexHintHintedIndexNotSeekableRuleId)]
[Trait("Rule", FindingRuleIds.IndexCoverageKeyLookupProneIndexRuleId)]
public sealed class ContradictionConsumerEngineAgreementTests(ContradictionConsumerFixture fixture)
    : IClassFixture<ContradictionConsumerFixture>
{
    internal const string LivePredicate = "x.c = 1.5 AND x.c = 1.54";

    internal const string DeadPredicate = "ABS(x.n) > 100 AND ABS(x.n) < 50";

    internal sealed record Consumer(string Name, string RulePrefix, string Template)
    {
        public string Live => "Live_" + Name;

        public string Control => "Control_" + Name;

        public string Statement(string predicate) => Template.Replace("{p}", predicate, StringComparison.Ordinal);
    }

    internal static readonly Consumer[] Cases =
    [
        new("PartialKeyJoin", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId,
            "SELECT x.n FROM dbo.Child x INNER JOIN dbo.Parent p ON p.a = x.a WHERE {p}"),
        new("NotInNullable", FindingRuleIds.NotInNullableSubqueryRuleId,
            "SELECT x.n FROM dbo.Child x WHERE x.a NOT IN (SELECT s.v FROM dbo.Source s) AND {p}"),
        new("UpdateSource", FindingRuleIds.NonUniqueUpdateSourceRuleId,
            "UPDATE x SET x.n = s.v FROM dbo.Child x INNER JOIN dbo.Source s ON s.a = x.a WHERE {p}"),
        new("DistinctFanout", FindingRuleIds.QueryAntiPatternDistinctMaskingJoinFanoutRuleId,
            "SELECT DISTINCT x.a FROM dbo.Child x INNER JOIN dbo.Source s ON s.a = x.a WHERE {p}"),
        new("LeadingColumn", FindingRuleIds.CompositeIndexLeadingColumnRuleId,
            "SELECT x.n FROM dbo.Child x WHERE x.b = 1 AND {p}"),
        new("CatchAll", FindingRuleIds.CatchAllPredicateRuleId,
            "SELECT x.n FROM dbo.Child x WHERE (@filter IS NULL OR x.a = @filter) AND {p}"),
        new("CommaJoin", FindingRuleIds.CartesianJoinCommaJoinRuleId,
            "SELECT x.n FROM dbo.Child x, dbo.Source s WHERE {p}"),
        new("KeyLookup", FindingRuleIds.IndexCoverageKeyLookupProneIndexRuleId,
            "SELECT x.n FROM dbo.Child x WHERE x.a = 1 AND {p}"),
        new("LocalVariable", FindingRuleIds.LocalVariablePredicateRuleId,
            "DECLARE @v INT = 1; SELECT x.n FROM dbo.Child x WHERE x.a = @v AND {p}"),
        new("ReassignedParameter", FindingRuleIds.ParameterReassignmentPredicateRuleId,
            "SET @filter = 1; SELECT x.n FROM dbo.Child x WHERE x.a = @filter AND {p}"),
        new("IndexHint", FindingRuleIds.IndexHintHintedIndexNotSeekableRuleId,
            "SELECT x.n FROM dbo.Child x WITH (INDEX (IX_Child_a_b)) WHERE x.b = 1 AND {p}"),
        new("Verdict", "silentscan/verdict/",
            "SELECT x.n FROM dbo.Child x WHERE x.c = N'1.54' AND {p}"),
    ];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var consumer in Cases)
        {
            data.Add(consumer.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ConsumersStaySilentOnlyWhereTheEngineFindsThePredicateEmptyOnBothServers(string name)
    {
        var consumer = Cases.Single(c => c.Name == name);
        Assert.Equal(2, fixture.Servers.Count);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            Assert.True(await CountAsync(connection, LivePredicate) > 0, $"{name} on {server.Label}: the live predicate returned no rows.");
            Assert.Equal(0, await CountAsync(connection, DeadPredicate));
        }

        foreach (var server in fixture.Servers)
        {
            var published = ScannedDatabaseFixture.PublishedLocations(
                server.Report, id => id.StartsWith(consumer.RulePrefix, StringComparison.Ordinal));
            Assert.True(published.Any(p => ScannedDatabaseFixture.NamesProcedure(p, consumer.Live)), $"{name}: nothing reported on the live predicate.");
            Assert.False(published.Any(p => ScannedDatabaseFixture.NamesProcedure(p, consumer.Control)), $"{name}: reported on the empty predicate.");
        }
    }

    private static async Task<int> CountAsync(SqlConnection connection, string predicate)
    {
        await using var command = new SqlCommand($"SELECT COUNT(*) FROM dbo.Child x WHERE {predicate};", connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }
}
