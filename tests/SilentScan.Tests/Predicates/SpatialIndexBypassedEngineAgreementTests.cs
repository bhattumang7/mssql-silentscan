using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1SpatialIndexBypassedRuleId)]
public abstract class SpatialIndexBypassedEngineAgreementTests : OracleTestFixture
{
    private static readonly Case[] Cases =
    [
        new("Intersects", "Shape.STIntersects(@p) = 1", true, false),
        new("IntersectsConstantFirst", "1 = Shape.STIntersects(@p)", false, true),
        new("DistanceBoundFirst", "5 > Shape.STDistance(@p)", false, true),
        new("DistanceBelow", "Shape.STDistance(@p) < 5", true, false),
        new("DistanceAtMost", "Shape.STDistance(@p) <= 5", true, false),
        new("ArgumentIntersects", "@p.STIntersects(Shape) = 1", true, false),
        new("ArgumentContains", "@p.STContains(Shape) = 1", true, false),
        new("ArgumentNotZero", "@p.STContains(Shape) <> 0", false, true),
        new("ArgumentDistance", "@p.STDistance(Shape) < 5", true, false),
        new("DisjointFalse", "Shape.STDisjoint(@p) = 0", false, true),
        new("IntersectsNotZero", "Shape.STIntersects(@p) <> 0", false, true),
        new("IntersectsAboveZero", "Shape.STIntersects(@p) > 0", false, true),
        new("DistanceAbove", "Shape.STDistance(@p) > 5", false, false),
        new("IntersectsFalse", "Shape.STIntersects(@p) = 0", false, false),
        new("RescuedBySupportedConjunct", "Shape.STIntersects(@p) <> 0 AND Shape.STIntersects(@p) = 1", true, false),
        new("NullOnInvalidIntersects", "Shape.NullOnInvalid().STIntersects(@p) = 1", true, false),
        new("NullOnInvalidIntersectsNotZero", "Shape.NullOnInvalid().STIntersects(@p) <> 0", false, true),
        new("GeographyOverlaps", "Geo.STOverlaps(@g) = 1", false, false, true),
        new("GeographyOverlapsNotZero", "Geo.STOverlaps(@g) <> 0", false, false, true),
        new("GeographyIntersectsNotZero", "Geo.STIntersects(@g) <> 0", false, true, true),
    ];

    private sealed record Case(string Name, string Predicate, bool IndexUsable, bool Reported, bool IsGeography = false);

    private const string Parameters = "@p GEOMETRY, @g GEOGRAPHY";

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.S (Id INT NOT NULL PRIMARY KEY, Shape GEOMETRY NULL, Unindexed GEOMETRY NULL, Geo GEOGRAPHY NULL);\nGO\n"
        + "CREATE SPATIAL INDEX SIX_S ON dbo.S (Shape) USING GEOMETRY_AUTO_GRID WITH (BOUNDING_BOX = (0, 0, 100, 100));\nGO\n"
        + "CREATE SPATIAL INDEX SIX_G ON dbo.S (Geo);\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} {Parameters} AS SELECT Id FROM dbo.S WHERE {c.Predicate};\nGO\n"))
        + $"CREATE PROCEDURE dbo.P_NoSpatialIndex {Parameters} AS SELECT Id FROM dbo.S WHERE Unindexed.STDisjoint(@p) = 0;\nGO\n";

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsARewritablePredicateExactlyWhereTheSpatialIndexCannotServeIt(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        await using var connection = await OpenConnectionAsync();
        var hint = match.IsGeography ? "SIX_G" : "SIX_S";
        var error = await SqlErrorNumberAsync(
            connection,
            $"DECLARE @p GEOMETRY = geometry::STGeomFromText('POINT(1 1)', 0), @g GEOGRAPHY = geography::Point(1, 1, 4326); SELECT Id FROM dbo.S WITH (INDEX({hint})) WHERE {match.Predicate};");
        Assert.Equal(match.IndexUsable, error is null);

        Assert.Equal(match.Reported, (await ReportedProceduresAsync()).Contains($"dbo.P_{name}"));
    }

    [Fact]
    public async Task ColumnWithoutASpatialIndexIsNotReported()
    {
        Assert.DoesNotContain("dbo.P_NoSpatialIndex", await ReportedProceduresAsync());
    }

    private async Task<HashSet<string>> ReportedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        return report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>()
            .Where(f => f.Kind == SargabilityFindingKind.SpatialIndexBypassed)
            .Select(f => f.Location.SourcePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}

public sealed class SpatialIndexBypassedOnDockerTests : SpatialIndexBypassedEngineAgreementTests
{
}

public sealed class SpatialIndexBypassedOnLatestTests : SpatialIndexBypassedEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
