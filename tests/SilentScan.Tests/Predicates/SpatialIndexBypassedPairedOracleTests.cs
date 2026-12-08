using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1SpatialIndexBypassedRuleId)]
public sealed class SpatialIndexBypassedPairedOracleTests : RuleOracle
{
    private const string NotZero = "result-compared-as-not-zero";

    private const string NotZeroPredicate = "Shape.STIntersects(geometry::Point(1, 1, 0)) <> 0";

    private const string Setup = """
        CREATE TABLE dbo.S (Id INT NOT NULL PRIMARY KEY, Shape GEOMETRY NOT NULL, Unindexed GEOMETRY NOT NULL);
        GO
        WITH n AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT INTO dbo.S (Id, Shape, Unindexed) SELECT r, geometry::Point(r % 100, (r / 100) % 100, 0), geometry::Point(r % 100, (r / 100) % 100, 0) FROM n;
        GO
        CREATE SPATIAL INDEX SIX_S ON dbo.S (Shape) USING GEOMETRY_AUTO_GRID WITH (BOUNDING_BOX = (0, 0, 100, 100));
        GO
        UPDATE STATISTICS dbo.S WITH ROWCOUNT = 10000000, PAGECOUNT = 1000000;
        GO
        """;

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = null },
        finding => ((SargabilityFinding)finding) with { ColumnName = "Unindexed" },
        finding => ((SargabilityFinding)finding) with { Detail = null },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(NotZero, Setup, $"SELECT Id FROM dbo.S WHERE {NotZeroPredicate};"),
        new("constant-written-first", Setup, "SELECT Id FROM dbo.S WHERE 1 = Shape.STIntersects(geometry::Point(1, 1, 0));"),
        new("disjoint-equal-zero", Setup, "SELECT Id FROM dbo.S WHERE Shape.STDisjoint(geometry::Point(1, 1, 0)) = 0;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(
            new("column-without-a-spatial-index", Setup, "SELECT Id FROM dbo.S WHERE Unindexed.STIntersects(geometry::Point(1, 1, 0)) <> 0;"),
            NotZero,
            finding => ((SargabilityFinding)finding) with
            {
                ColumnName = "Unindexed",
                PredicateFragmentText = "Unindexed.STIntersects(geometry::Point(1, 1, 0)) <> 0",
                Detail = "Unindexed.STIntersects(geometry::Point(1, 1, 0)) = 1",
            }),
    ];
}
