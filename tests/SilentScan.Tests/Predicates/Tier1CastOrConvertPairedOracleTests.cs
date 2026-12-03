using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
public sealed class Tier1CastOrConvertPairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, X INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        GO
        CREATE INDEX IX_T_X ON dbo.T (X);
        GO
        INSERT INTO dbo.T (Id, X)
        SELECT n, n
        FROM (SELECT TOP (60000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS INT) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS numbers;
        GO
        """;

    private const string Wrapped = "wrapped-column-predicate";

    private const string NonLiteralStyle = "convert-with-a-variable-style";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = null },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Wrapped, Setup, "SELECT Id FROM dbo.T WHERE CAST(X AS VARCHAR(10)) = '5';"),
        new(NonLiteralStyle, Setup, "SELECT Id FROM dbo.T WHERE CONVERT(BIGINT, Id, X - X) = 5;"),
        new(UnindexedComputed, UnindexedComputedSetup, "SELECT Id FROM dbo.T WHERE CAST(X AS BIGINT) = 5;"),
    ];

    private const string UnindexedComputed = "cast-matches-computed-column-without-leading-index";

    private const string UnindexedComputedSetup = Setup + "\n" + """
        ALTER TABLE dbo.T ADD XB AS CAST(X AS BIGINT);
        GO
        """;

    private const string IndexedComputedSetup = UnindexedComputedSetup + "\n" + """
        CREATE INDEX IX_T_XB ON dbo.T (XB);
        GO
        """;

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("residual-beside-a-key-seek", Setup, "SELECT Id FROM dbo.T WHERE Id = 5 AND CAST(X AS VARCHAR(10)) = '5';"), Wrapped),
        new(new("literal-style-convert", Setup, "SELECT Id FROM dbo.T WHERE CONVERT(BIGINT, Id, 0) = 5;"), Wrapped),
        new(new("constant-expression-style-convert", Setup, "SELECT Id FROM dbo.T WHERE CONVERT(BIGINT, Id, 100 + 21) = 5;"), Wrapped),
        new(new("matching-indexed-computed-column", IndexedComputedSetup, "SELECT Id FROM dbo.T WHERE CAST(X AS BIGINT) = 5;"), UnindexedComputed, OwnSetup: true),
    ];
}
