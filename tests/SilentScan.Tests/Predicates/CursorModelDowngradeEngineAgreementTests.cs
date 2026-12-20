using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternCursorModelDowngradedRuleId)]
public abstract class CursorModelDowngradeEngineAgreementTests : OracleTestFixture
{
    private const int Static = 1;

    private const int Keyset = 2;

    private const int Dynamic = 3;

    private sealed record Case(string Name, string Options, string Query, int Model, bool Flagged);

    private static readonly Case[] Cases =
    [
        new("KeysetDistinct", "KEYSET", "SELECT DISTINCT Id FROM dbo.K", Static, true),
        new("DynamicDistinct", "DYNAMIC", "SELECT DISTINCT Id FROM dbo.K", Static, true),
        new("DynamicGroupBy", "DYNAMIC", "SELECT Id, COUNT(*) AS C FROM dbo.K GROUP BY Id", Static, true),
        new("KeysetHaving", "KEYSET", "SELECT Id FROM dbo.K GROUP BY Id HAVING COUNT(*) > 0", Static, true),
        new("KeysetAggregate", "KEYSET", "SELECT COUNT(*) AS C FROM dbo.K", Static, true),
        new("KeysetWindow", "KEYSET", "SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) AS R FROM dbo.K", Static, true),
        new("KeysetUnionAll", "KEYSET", "SELECT Id FROM dbo.K UNION ALL SELECT Id FROM dbo.H", Static, true),
        new("KeysetExcept", "KEYSET", "SELECT Id FROM dbo.K EXCEPT SELECT Id FROM dbo.H", Static, true),
        new("KeysetHeap", "KEYSET", "SELECT Id FROM dbo.H", Static, true),
        new("KeysetPrimaryKey", "KEYSET", "SELECT Id FROM dbo.K", Keyset, false),
        new("KeysetHeapWithUniqueIndex", "KEYSET", "SELECT Id FROM dbo.HU", Keyset, false),
        new("KeysetAggregateInSubquery", "KEYSET", "SELECT Id, (SELECT MAX(Id) FROM dbo.H) AS M FROM dbo.K", Keyset, false),
        new("StaticDistinct", "STATIC", "SELECT DISTINCT Id FROM dbo.K", Static, false),
        new("DynamicHeap", "DYNAMIC", "SELECT Id FROM dbo.H", Dynamic, false),
        new("KeysetDerivedDistinct", "KEYSET", "SELECT * FROM (SELECT DISTINCT Id FROM dbo.K) AS W", Static, true),
        new("DynamicDerivedGroupBy", "DYNAMIC", "SELECT * FROM (SELECT Id, COUNT(*) AS C FROM dbo.K GROUP BY Id) AS W", Static, true),
        new("KeysetDerivedHeap", "KEYSET", "SELECT * FROM (SELECT Id FROM dbo.H) AS W", Static, true),
        new("KeysetDerivedPrimaryKey", "KEYSET", "SELECT * FROM (SELECT Id FROM dbo.K) AS W", Keyset, false),
        new("DynamicJoinSplit", "DYNAMIC", "SELECT K.Id FROM dbo.K JOIN STRING_SPLIT('1,2', ',') AS s ON s.value = K.Id", Keyset, true),
        new("DynamicApplyJson", "DYNAMIC", "SELECT K.Id FROM dbo.K CROSS APPLY OPENJSON(N'[1]') AS s", Keyset, true),
        new("DynamicJoinSeries", "DYNAMIC", "SELECT K.Id FROM dbo.K JOIN GENERATE_SERIES(1, 3) AS s ON s.value = K.Id", Keyset, true),
        new("DynamicSplitOverHeap", "DYNAMIC", "SELECT H.Id FROM dbo.H JOIN STRING_SPLIT('1,2', ',') AS s ON s.value = H.Id", Static, true),
        new("DynamicJoinValues", "DYNAMIC", "SELECT K.Id FROM dbo.K JOIN (VALUES (1)) AS v(Id) ON v.Id = K.Id", Dynamic, false),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.K (Id INT NOT NULL PRIMARY KEY);\nGO\n"
        + "CREATE TABLE dbo.H (Id INT NOT NULL);\nGO\n"
        + "CREATE TABLE dbo.HU (Id INT NOT NULL);\nGO\nCREATE UNIQUE INDEX UX_HU ON dbo.HU (Id);\nGO\n"
        + string.Concat(Cases.Select(c =>
            $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN DECLARE c CURSOR LOCAL {c.Options} FOR {c.Query}; OPEN c; CLOSE c; DEALLOCATE c; END\nGO\n"));

    protected override async Task SeedAsync() =>
        await ExecuteAsync("INSERT INTO dbo.K VALUES (1), (2), (3); INSERT INTO dbo.H VALUES (1), (2), (3); INSERT INTO dbo.HU VALUES (1), (2), (3);");

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsTheCursorExactlyWhereTheEngineCreatesAStaticOne(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var rows = await RowsAsync(
            $"DECLARE c CURSOR LOCAL {match.Options} FOR {match.Query}; OPEN c; DECLARE @r CURSOR; "
            + "EXEC sp_describe_cursor @cursor_return = @r OUTPUT, @cursor_source = N'local', @cursor_identity = N'c'; FETCH NEXT FROM @r;");
        var model = Convert.ToInt32(rows.Single()[4], System.Globalization.CultureInfo.InvariantCulture);

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<QueryAntiPatternFinding>()
            .Any(f => f.Kind == QueryAntiPatternFindingKind.CursorModelDowngraded && f.SourcePath.Contains($"P_{name}", StringComparison.Ordinal));

        Assert.Equal(match.Model, model);
        Assert.Equal(match.Flagged, flagged);
    }
}

public sealed class CursorModelDowngradeOnDockerTests : CursorModelDowngradeEngineAgreementTests
{
}

public sealed class CursorModelDowngradeOnLatestTests : CursorModelDowngradeEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
