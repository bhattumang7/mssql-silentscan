using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1JsonIndexPathNotCoveredRuleId)]
public sealed class Tier1JsonIndexPathNotCoveredPairedOracleTests : RuleOracle
{
    private const string Contains = "containment-at-an-unlisted-path";

    private const string Table = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY CLUSTERED, D JSON NOT NULL, Pad CHAR(400) NOT NULL DEFAULT 'x');
        GO
        INSERT dbo.T (Id, D)
        SELECT n, CONCAT('{"a":"k', n, '","b":"k', n, '","t":[', n, ']}')
        FROM (SELECT TOP (50000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS INT) AS n FROM sys.all_columns x CROSS JOIN sys.all_columns y) numbers;
        GO

        """;

    private const string Listed = Table + "CREATE JSON INDEX IXJ ON dbo.T (D) FOR ('$.a');\nGO\n";

    private const string Whole = Table + "CREATE JSON INDEX IXJ ON dbo.T (D);\nGO\n";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((SargabilityFinding)finding) with { ColumnName = "Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Contains, Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$.b') = 1;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("listed-path", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$.a') = 1;"), Contains),
        new(new("index-over-the-whole-document", Whole, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$.b') = 1;"), Contains, OwnSetup: true),
        new(new("omitted-path-whole-index", Whole, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7') = 1;"), Contains, OwnSetup: true),
        new(new("returning-varchar-vs-nvarchar-literal", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_VALUE(D, '$.b' RETURNING VARCHAR(10)) = N'k7';"), Contains),
        new(new("returning-varchar-shorter-than-literal", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_VALUE(D, '$.b' RETURNING VARCHAR(3)) = 'abcd';"), Contains),
        new(new("like-variable-pattern", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_VALUE(D, '$.b') LIKE CAST(@@SPID AS VARCHAR(10));"), Contains),
    ];
}
