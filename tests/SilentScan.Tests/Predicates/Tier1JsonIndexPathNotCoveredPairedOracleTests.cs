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

    private const string ListedElement = Table + "CREATE JSON INDEX IXJ ON dbo.T (D) FOR ('$.t[0]');\nGO\n";

    private const string ListedStrict = Table + "CREATE JSON INDEX IXJ ON dbo.T (D) FOR ('strict $.a');\nGO\n";

    private const string ListedQuoted = Table + "CREATE JSON INDEX IXJ ON dbo.T (D) FOR ('$.\"a\"');\nGO\n";

    private const string Whole = Table + "CREATE JSON INDEX IXJ ON dbo.T (D);\nGO\n";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((SargabilityFinding)finding) with { ColumnName = "Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Contains, Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$.b') = 1;"),
        new("value-collated-with-the-database-default", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7' COLLATE DATABASE_DEFAULT, '$.b') = 1;", Contains),
        new("strict-mode-queried-path", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', 'strict $.a') = 1;", Contains),
        new("last-element-subscript", ListedElement, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, '7', '$.t[last]') = 1;", Contains),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("listed-path", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$.a') = 1;"), Contains),
        new(new("quoted-name-for-a-plain-listed-name", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$.\"a\"') = 1;"), Contains),
        new(new("plain-name-for-a-quoted-listed-name", ListedQuoted, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$.a') = 1;"), Contains, OwnSetup: true),
        new(new("path-differing-from-a-listed-path-only-in-letter-case", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$.A') = 1;"), Contains),
        new(new("whitespace-inside-the-path", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$ .a') = 1;"), Contains),
        new(new("mode-keyword-without-a-space", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', 'lax$.a') = 1;"), Contains),
        new(new("leading-zeros-in-a-subscript", ListedElement, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, '7', '$.t[00]') = 1;"), Contains, OwnSetup: true),
        new(new("single-element-range", ListedElement, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, '7', '$.t[0 to 0]') = 1;"), Contains, OwnSetup: true),
        new(new("strict-mode-listed-path", ListedStrict, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$.a') = 1;"), Contains, OwnSetup: true),
        new(new("index-over-the-whole-document", Whole, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7', '$.b') = 1;"), Contains, OwnSetup: true),
        new(new("omitted-path-whole-index", Whole, "SELECT Id, Pad FROM dbo.T WHERE JSON_CONTAINS(D, 'k7') = 1;"), Contains, OwnSetup: true),
        new(new("returning-varchar-vs-nvarchar-literal", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_VALUE(D, '$.b' RETURNING VARCHAR(10)) = N'k7';"), Contains),
        new(new("returning-varchar-shorter-than-literal", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_VALUE(D, '$.b' RETURNING VARCHAR(3)) = 'abcd';"), Contains),
        new(new("like-variable-pattern", Listed, "SELECT Id, Pad FROM dbo.T WHERE JSON_VALUE(D, '$.b') LIKE CAST(@@SPID AS VARCHAR(10));"), Contains),
    ];
}
