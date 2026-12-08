using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskIntegerQuotientRoundedRuleId)]
public sealed class IntegerQuotientRoundedPairedOracleTests : RuleOracle
{
    private const string CeilingOfQuotient = "ceiling-of-an-integer-quotient";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "Never" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(CeilingOfQuotient, Module("CEILING(a / b)"), Statement),
        new("round-of-an-integer-quotient", Module("ROUND(a / b, 0)"), Statement),
        new("ceiling-of-a-scaled-integer-quotient", Module("CEILING(a / b * 10)"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("ceiling-of-a-decimal-quotient", Module("CEILING(a * 1.0 / b)"), Statement), CeilingOfQuotient, OwnSetup: true),
        new(new("ceiling-of-the-add-divisor-minus-one-idiom", Module("CEILING((a + b - 1) / b)"), Statement), CeilingOfQuotient, OwnSetup: true),
        new(new("floor-of-an-integer-quotient", Module("FLOOR(a / b)"), Statement), CeilingOfQuotient, OwnSetup: true),
        new(new("round-to-a-negative-length", Module("ROUND(a / b, -1)"), Statement), CeilingOfQuotient, OwnSetup: true),
        new(new("round-in-truncation-mode", Module("ROUND(a / b, 0, 1)"), Statement), CeilingOfQuotient, OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (a INT NOT NULL, b INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (a, b) VALUES (7, 2), (1, 3);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT {expression} AS V FROM dbo.T ORDER BY a;\nEND\nGO\n";
}
