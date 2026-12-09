using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternGroupByAllRereadsRuleId)]
public sealed class GroupByAllRereadsPairedOracleTests : RuleOracle
{
    private const string Setup = """
        CREATE TABLE dbo.T (G INT NOT NULL, S INT NOT NULL);
        GO
        INSERT dbo.T VALUES (1, 1), (2, 0);
        GO
        """;

    private const string Filtered = "group-by-all-with-a-filter";

    protected override IReadOnlyList<string> ScannerOnlyForms => [StatementForms.Procedure, StatementForms.View];

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((QueryAntiPatternFinding)finding) with { TableQualifiedName = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Filtered, Setup, "SELECT G, COUNT(*) AS C FROM dbo.T WHERE S = 1 GROUP BY ALL G;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("group-by-all-without-a-filter", Setup, "SELECT G, COUNT(*) AS C FROM dbo.T GROUP BY ALL G;"), Filtered),
    ];
}
