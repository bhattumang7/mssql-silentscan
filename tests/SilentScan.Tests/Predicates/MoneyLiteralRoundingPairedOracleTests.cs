using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskMoneyLiteralRoundingRuleId)]
public sealed class MoneyLiteralRoundingPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("more-than-four-decimal-places", Module("SELECT $1.23456 AS V;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("four-decimal-places", Module("SELECT $1.2345 AS V;"), Statement), "more-than-four-decimal-places", OwnSetup: true),
        new(new("trailing-zeros-only", Module("SELECT $1.23450 AS V;"), Statement), "more-than-four-decimal-places", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
