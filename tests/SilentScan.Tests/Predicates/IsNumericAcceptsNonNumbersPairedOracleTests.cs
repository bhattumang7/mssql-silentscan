using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskIsNumericAcceptsNonNumbersRuleId)]
public sealed class IsNumericAcceptsNonNumbersPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("filter-keeps-isnumeric-rows", Module("ISNUMERIC(S) = 1"), Statement),
        new("literal-first", Module("1 = ISNUMERIC(S)"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("numeric-column", Module("ISNUMERIC(N) = 1"), Statement), "filter-keeps-isnumeric-rows", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, S VARCHAR(10) NOT NULL, N INT NOT NULL);\nGO\nINSERT INTO dbo.T (I, S, N) VALUES (1, '12', 12), (2, '$', 0), (3, '.', 0), (4, 'ab', 0);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I FROM dbo.T WHERE {expression} ORDER BY I;\nEND\nGO\n";
}
