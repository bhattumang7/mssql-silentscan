using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1SpatialNearestNeighborTargetNotConstantRuleId)]
public sealed class SpatialNearestNeighborTargetNotConstantPairedOracleTests : RuleOracle
{
    private const string Inline = "inline-point-target";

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

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View, StatementForms.DynamicSql];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { Detail = null },
        finding => ((SargabilityFinding)finding) with { ColumnName = "Id" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Inline, Setup, "SELECT TOP (5) Id FROM dbo.S ORDER BY Shape.STDistance(geometry::Point(1, 1, 0));"),
        new("string-literal-target", Setup, "SELECT TOP (5) Id FROM dbo.S ORDER BY Shape.STDistance('POINT(1 1)');"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(
            new("spatial-variable-target", Setup, "EXEC sp_executesql N'SELECT TOP (5) Id FROM dbo.S ORDER BY Shape.STDistance(@p);', N'@p geometry', @p = NULL;"),
            Inline,
            finding => ((SargabilityFinding)finding) with { Detail = "Shape.STDistance(@p) as geometry" }),
    ];
}
