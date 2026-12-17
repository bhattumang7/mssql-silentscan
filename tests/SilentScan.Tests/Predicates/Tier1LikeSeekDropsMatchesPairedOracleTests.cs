using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1LikeSeekDropsMatchesRuleId)]
public sealed class Tier1LikeSeekDropsMatchesPairedOracleTests : RuleOracle
{
    private const string EmptyNegatedSet = "empty-negated-set";

    private const string Setup = """
        CREATE TABLE dbo.T (Name VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL);
        GO
        CREATE INDEX IX_T_Name ON dbo.T (Name);
        GO
        INSERT INTO dbo.T (Name) VALUES ('ab'), ('ac'), ('a^'), ('a'), ('b'), ('ax'), ('a-'), ('a]'), ('a^b'), ('axb'), ('a^x'), ('ab^'), ('a b'), ('abc'), ('a^]'), ('ab]'), ('xa]'), ('abx]');
        GO
        INSERT INTO dbo.T (Name) SELECT TOP (2000) CONCAT('k', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))) FROM sys.all_columns;
        GO
        """;

    private static string Counting(string pattern) =>
        $"SELECT COUNT(*) AS Matches FROM dbo.T WHERE Name LIKE '{pattern}';";

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((SargabilityFinding)finding) with { TableQualifiedName = "dbo.Other" },
        finding => ((SargabilityFinding)finding) with { PredicateFragmentText = null },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(EmptyNegatedSet, Setup, Counting("a[^]")),
        new("empty-negated-set-in-the-middle", Setup, Counting("a[^]b"), EmptyNegatedSet),
        new("empty-negated-set-before-a-wildcard", Setup, Counting("a[^]%"), EmptyNegatedSet),
        new("empty-negated-set-before-a-closing-bracket", Setup, Counting("a[^]]"), EmptyNegatedSet),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("empty-set-before-an-empty-negated-set", Setup, Counting("[]a][^]")), EmptyNegatedSet),
        new(new("negated-member", Setup, Counting("a[^a]")), EmptyNegatedSet),
    ];
}
