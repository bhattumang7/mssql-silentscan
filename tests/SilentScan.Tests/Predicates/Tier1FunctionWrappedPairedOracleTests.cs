using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1FunctionWrappedColumnRuleId)]
public sealed class Tier1FunctionWrappedPairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, X VARCHAR(30) NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
        GO
        CREATE INDEX IX_T_X ON dbo.T (X);
        GO
        INSERT INTO dbo.T (Id, X)
        SELECT n, 'k' + CAST(n AS VARCHAR(10))
        FROM (SELECT TOP (60000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS INT) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS numbers;
        GO
        """;

    private const string Wrapped = "wrapped-column-predicate";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = null },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Wrapped, Setup, "SELECT Id FROM dbo.T WHERE LTRIM(X) = 'k5';"),
        new("wrapped-column-like", Setup, "SELECT Id FROM dbo.T WHERE RTRIM(X) LIKE 'k5%';", Wrapped),
        new("right-wrapped-column", Setup, "SELECT Id FROM dbo.T WHERE RIGHT(X, 3) = '555';", Wrapped),
        new("right-wrapped-column-in-list", Setup, "SELECT Id FROM dbo.T WHERE RIGHT(X, 3) IN ('555', '666');", Wrapped),
        new("left-wrapped-column-in-list", Setup, "SELECT Id FROM dbo.T WHERE LEFT(X, 3) IN ('k55', 'k66');", Wrapped),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("residual-beside-a-key-seek", Setup, "SELECT Id FROM dbo.T WHERE Id = 5 AND LTRIM(X) = 'k5';"), Wrapped),
        new(new("bare-column-like-prefix", Setup, "SELECT Id FROM dbo.T WHERE X LIKE 'k5%';", "bare-column-like-prefix"), "wrapped-column-like"),
        new(new("right-residual-beside-a-key-seek", Setup, "SELECT Id FROM dbo.T WHERE Id = 5 AND RIGHT(X, 3) = '555';", "residual-beside-a-key-seek"), "right-wrapped-column"),
        new(new("left-residual-beside-a-key-seek", Setup, "SELECT Id FROM dbo.T WHERE Id = 5 AND LEFT(X, 3) IN ('k55', 'k66');", "residual-beside-a-key-seek"), "left-wrapped-column-in-list"),
        new(new("right-matching-indexed-computed-column", RightComputedSetup, "SELECT Id FROM dbo.T WHERE RIGHT(X, 3) = '555';", "matching-indexed-computed-column"), "right-wrapped-column", OwnSetup: true),
        new(new("right-matching-indexed-computed-column-in-list", RightComputedSetup, "SELECT Id FROM dbo.T WHERE RIGHT(X, 3) IN ('555', '666');", "matching-indexed-computed-column"), "right-wrapped-column-in-list", OwnSetup: true),
        new(new("iif-eq-one-stripped", Setup, "SELECT Id FROM dbo.T WHERE IIF(X = 'k5', 1, 0) = 1;"), Wrapped),
        new(new("iif-ne-zero-stripped", Setup, "SELECT Id FROM dbo.T WHERE IIF(X = 'k5', 1, 0) <> 0;"), Wrapped),
        new(new("residual-beside-is-not-distinct-from-seek", Setup, "SELECT Id FROM dbo.T WHERE Id IS NOT DISTINCT FROM 5 AND LTRIM(X) = 'k5';"), Wrapped),
    ];

    private const string RightComputedSetup = Setup + "\n" + """
        ALTER TABLE dbo.T ADD XRight AS RIGHT(X, 3);
        GO
        CREATE INDEX IX_T_XRight ON dbo.T (XRight);
        GO
        """;
}
