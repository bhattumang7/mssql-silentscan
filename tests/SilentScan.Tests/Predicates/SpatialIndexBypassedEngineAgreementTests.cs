using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1SpatialIndexBypassedRuleId)]
public abstract class SpatialIndexBypassedEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Predicate, bool IndexUsable, bool Reported);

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
    ];

    private const string Parameter = "@p GEOMETRY";

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.S (Id INT NOT NULL PRIMARY KEY, Shape GEOMETRY NULL, Unindexed GEOMETRY NULL);\nGO\n"
        + "CREATE SPATIAL INDEX SIX_S ON dbo.S (Shape) USING GEOMETRY_AUTO_GRID WITH (BOUNDING_BOX = (0, 0, 100, 100));\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} {Parameter} AS SELECT Id FROM dbo.S WHERE {c.Predicate};\nGO\n"))
        + $"CREATE PROCEDURE dbo.P_NoSpatialIndex {Parameter} AS SELECT Id FROM dbo.S WHERE Unindexed.STDisjoint(@p) = 0;\nGO\n";

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsARewritablePredicateExactlyWhereTheSpatialIndexCannotServeIt(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        await using var connection = await OpenConnectionAsync();
        var error = await SqlErrorNumberAsync(
            connection,
            $"DECLARE {Parameter} = geometry::STGeomFromText('POINT(1 1)', 0); SELECT Id FROM dbo.S WITH (INDEX(SIX_S)) WHERE {match.Predicate};");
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
