using Microsoft.Data.SqlClient;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.MissingStatisticsRuleId)]
public abstract class MissingStatisticsEmptyFoldEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Predicate, string[] StatisticColumns);

    private static readonly Case[] Cases =
    [
        new("SingleConjunct", "c1 = 1", ["c1"]),
        new("TwoIndependentConjuncts", "c2 = 1 AND c3 = 2", ["c2", "c3"]),
        new("SameColumnTwoEqualities", "c4 = 1 AND c4 = 2", []),
        new("ContradictionBesideOtherColumn", "c5 = 1 AND c6 = 2 AND c6 > 5", []),
        new("ConstantFalseConjunct", "c7 = 1 AND 1 = 0", []),
        new("NullTestAgainstEquality", "c8 IS NULL AND c8 = 1", []),
        new("NullTestOnNotNullColumn", "c9 IS NULL AND c10 = 1", []),
        new("EqualityAgainstInequality", "c11 = 1 AND c11 <> 1", []),
    ];

    protected override string Ddl =>
        """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, c1 INT NULL, c2 INT NULL, c3 INT NULL, c4 INT NULL, c5 INT NULL, c6 INT NULL,
            c7 INT NULL, c8 INT NULL, c9 INT NOT NULL, c10 INT NULL, c11 INT NULL);
        GO
        INSERT INTO dbo.T (Id, c1, c2, c3, c4, c5, c6, c7, c8, c9, c10, c11)
        SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1
        FROM sys.all_columns AS x CROSS JOIN sys.all_columns AS y;
        GO
        """;

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerNamesExactlyTheColumnsTheEngineCreatesAStatisticFor(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var statement = $"SELECT COUNT(*) FROM dbo.T WHERE {match.Predicate};";

        var connectionString = Options.BuildConnectionString(DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var run = new SqlCommand(statement, connection))
        {
            await run.ExecuteScalarAsync();
        }

        var created = new List<string>();
        await using (var read = new SqlCommand(
            """
            SELECT c.name
            FROM sys.stats AS s
            JOIN sys.stats_columns AS sc ON sc.object_id = s.object_id AND sc.stats_id = s.stats_id
            JOIN sys.columns AS c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
            WHERE s.object_id = OBJECT_ID('dbo.T') AND s.auto_created = 1
            ORDER BY c.name;
            """,
            connection))
        await using (var reader = await read.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                created.Add(reader.GetString(0));
            }
        }

        var caseColumns = Cases.Single(c => c.Name == name).Predicate
            .Split([' ', '=', '<', '>', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.StartsWith('c') && token.Length > 1 && char.IsDigit(token[1]))
            .Distinct()
            .ToHashSet();
        var engineColumns = created.Where(caseColumns.Contains).Order().ToArray();
        Assert.Equal(match.StatisticColumns.Order().ToArray(), engineColumns);

        Assert.True(catalog.IsAutoCreateStatsOn);
        catalog.IsAutoCreateStatsOn = false;
        var parseResult = SqlScriptParser.ParseText("test.sql", statement);
        Assert.False(parseResult.HasErrors);

        var scannerColumns = MissingStatisticsScanner.Scan(parseResult, catalog)
            .Select(f => f.ColumnName)
            .Order()
            .ToArray();
        Assert.Equal(engineColumns, scannerColumns);
    }
}

public sealed class MissingStatisticsEmptyFoldOnDockerTests : MissingStatisticsEmptyFoldEngineAgreementTests
{
}

public sealed class MissingStatisticsEmptyFoldOnLatestTests : MissingStatisticsEmptyFoldEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
