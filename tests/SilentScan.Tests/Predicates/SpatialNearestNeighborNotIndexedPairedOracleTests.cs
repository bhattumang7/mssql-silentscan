using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1SpatialNearestNeighborNotIndexedRuleId)]
public sealed class SpatialNearestNeighborNotIndexedPairedOracleTests : RuleOracle
{
    private const string Unfiltered = "distance-sort-without-a-filter";

    private const string Distance = "Shape.STDistance(@p)";

    private const string Inline = "Shape.STDistance(geometry::Point(1, 1, 0))";

    private const string RuntimePoint = "Shape.STDistance(geometry::Point(CAST (NULLIF (@@SPID, 0) AS FLOAT), 1, 0))";

    private const string Setup = """
        CREATE TABLE dbo.S (Id INT NOT NULL PRIMARY KEY, Shape GEOMETRY NOT NULL);
        GO
        WITH n AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT INTO dbo.S (Id, Shape) SELECT r, geometry::Point((r % 1000) / 10.0, (r / 1000) % 100, 0) FROM n;
        GO
        CREATE SPATIAL INDEX SIX_S ON dbo.S (Shape) USING GEOMETRY_AUTO_GRID WITH (BOUNDING_BOX = (0, 0, 100, 100));
        GO
        UPDATE STATISTICS dbo.S WITH ROWCOUNT = 10000000, PAGECOUNT = 1000000;
        GO
        """;

    private static string Parameterized(string query) => $"EXEC sp_executesql N'{query}', N'@p geometry', @p = NULL;";

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { Detail = null },
        finding => ((SargabilityFinding)finding) with { ColumnName = "Id" },
        finding => ((SargabilityFinding)finding) with { Detail = "Shape.STDistance(@q)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Unfiltered, Setup, Parameterized($"SELECT TOP (5) Id FROM dbo.S ORDER BY {Distance};")),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("distance-filtered-for-null", Setup, Parameterized($"SELECT TOP (5) Id FROM dbo.S WHERE {Distance} IS NOT NULL ORDER BY {Distance};")), Unfiltered),
        new(new("distance-compared-with-not-equal", Setup, Parameterized($"SELECT TOP (5) Id FROM dbo.S WHERE {Distance} <> 0 ORDER BY {Distance};"), "distance-filtered-for-null"), Unfiltered),
        new(new("distance-between-bounds", Setup, Parameterized($"SELECT TOP (5) Id FROM dbo.S WHERE {Distance} BETWEEN 0 AND 100000 ORDER BY {Distance};"), "distance-filtered-for-null"), Unfiltered),
        new(new("negated-distance-comparison", Setup, Parameterized($"SELECT TOP (5) Id FROM dbo.S WHERE NOT {Distance} = 0 ORDER BY {Distance};"), "distance-filtered-for-null"), Unfiltered),
        new(new("descending-distance-sort", Setup, Parameterized($"SELECT TOP (5) Id FROM dbo.S ORDER BY {Distance} DESC;")), Unfiltered),
        new(
            new("distance-to-an-inline-value", Setup, $"SELECT TOP (5) Id FROM dbo.S ORDER BY {Inline};"),
            Unfiltered,
            finding => ((SargabilityFinding)finding) with { Detail = Inline }),
        new(
            new("runtime-point-without-filter", Setup, $"SELECT TOP (5) Id FROM dbo.S ORDER BY {RuntimePoint};"),
            Unfiltered,
            finding => ((SargabilityFinding)finding) with { Detail = RuntimePoint }),
    ];
}
