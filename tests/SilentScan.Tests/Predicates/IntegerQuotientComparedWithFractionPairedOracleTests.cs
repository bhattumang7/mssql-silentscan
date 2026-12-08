using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskIntegerQuotientComparedWithFractionRuleId)]
public sealed class IntegerQuotientComparedWithFractionPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("quotient-greater-than-half", Module("Hits / Tries > 0.5"), Statement),
        new("literal-on-the-left", Module("0.5 < Hits / Tries"), Statement),
        new("between-fractions", Module("Hits / Tries BETWEEN 0.5 AND 1.5"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("whole-literal", Module("Hits / Tries >= 1.0"), Statement), "quotient-greater-than-half", OwnSetup: true),
        new(new("decimal-operand", Module("D / Tries > 0.5"), Statement), "quotient-greater-than-half", OwnSetup: true),
        new(new("integer-literal", Module("Hits / Tries >= 1"), Statement), "quotient-greater-than-half", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, Hits INT NOT NULL, Tries INT NOT NULL, D DECIMAL(10,2) NOT NULL);\nGO\nINSERT INTO dbo.T (I, Hits, Tries, D) VALUES (1, 3, 4, 3), (2, 1, 4, 1), (3, 5, 4, 5);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I FROM dbo.T WHERE {expression} ORDER BY I;\nEND\nGO\n";
}
