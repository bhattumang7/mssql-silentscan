using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1SpatialNearestNeighborNotIndexedRuleId)]
public abstract class SpatialNearestNeighborEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Query, bool IndexUsable, bool Reported);

    private const string Distance = "Shape.STDistance(@p)";

    private static readonly Case[] Cases =
    [
        new("Unfiltered", $"SELECT TOP (5) Id FROM dbo.S {{hint}} ORDER BY {Distance}", false, true),
        new("NotNull", $"SELECT TOP (5) Id FROM dbo.S {{hint}} WHERE {Distance} IS NOT NULL ORDER BY {Distance}", true, false),
        new("Bounded", $"SELECT TOP (5) Id FROM dbo.S {{hint}} WHERE {Distance} < 50 ORDER BY {Distance}", true, false),
        new("ArgumentUnfiltered", "SELECT TOP (5) Id FROM dbo.S {hint} ORDER BY @p.STDistance(Shape)", false, true),
        new("ArgumentNotNull", "SELECT TOP (5) Id FROM dbo.S {hint} WHERE @p.STDistance(Shape) IS NOT NULL ORDER BY @p.STDistance(Shape)", true, false),
        new("SortedByAlias", $"SELECT TOP (5) Id, {Distance} AS D FROM dbo.S {{hint}} ORDER BY D", false, true),
        new("Descending", $"SELECT TOP (5) Id FROM dbo.S {{hint}} WHERE {Distance} IS NOT NULL ORDER BY {Distance} DESC", false, false),
        new("WithoutTop", $"SELECT Id FROM dbo.S {{hint}} WHERE {Distance} IS NOT NULL ORDER BY {Distance}", false, false),
        new("WhereReadsOtherMethod", $"SELECT TOP (5) Id FROM dbo.S {{hint}} WHERE Shape.STX > 0 ORDER BY {Distance}", false, true),
        new("WhereShapeIsNotNull", $"SELECT TOP (5) Id FROM dbo.S {{hint}} WHERE Shape IS NOT NULL ORDER BY {Distance}", false, true),
        new("WhereDistanceIsNull", $"SELECT TOP (5) Id FROM dbo.S {{hint}} WHERE {Distance} IS NULL ORDER BY {Distance}", false, true),
        new("JoinUnfiltered", $"SELECT TOP (5) s.Id FROM dbo.S s {{hint}} INNER JOIN dbo.S2 t ON t.Id = s.Id ORDER BY s.{Distance}", false, true),
        new("JoinNotNull", $"SELECT TOP (5) s.Id FROM dbo.S s {{hint}} INNER JOIN dbo.S2 t ON t.Id = s.Id WHERE s.{Distance} IS NOT NULL ORDER BY s.{Distance}", true, false),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.S (Id INT NOT NULL PRIMARY KEY, Shape GEOMETRY NOT NULL);\nGO\n"
        + "CREATE TABLE dbo.S2 (Id INT NOT NULL PRIMARY KEY);\nGO\n"
        + "CREATE SPATIAL INDEX SIX_S ON dbo.S (Shape) USING GEOMETRY_AUTO_GRID WITH (BOUNDING_BOX = (0, 0, 100, 100));\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} @p GEOMETRY AS {c.Query.Replace("{hint}", string.Empty, StringComparison.Ordinal)};\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsADistanceSortExactlyWhereTheMissingFilterKeepsTheIndexOut(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        await using var connection = await OpenConnectionAsync();
        var error = await SqlErrorNumberAsync(
            connection,
            $"DECLARE @p GEOMETRY = geometry::Point(1, 1, 0); {match.Query.Replace("{hint}", "WITH (INDEX(SIX_S))", StringComparison.Ordinal)};");
        Assert.Equal(match.IndexUsable, error is null);

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var reported = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>()
            .Any(f => f.Kind == SargabilityFindingKind.SpatialNearestNeighborNotIndexed && f.Location.SourcePath == $"dbo.P_{name}");

        Assert.Equal(match.Reported, reported);
    }
}

public sealed class SpatialNearestNeighborOnDockerTests : SpatialNearestNeighborEngineAgreementTests
{
}

public sealed class SpatialNearestNeighborOnLatestTests : SpatialNearestNeighborEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
