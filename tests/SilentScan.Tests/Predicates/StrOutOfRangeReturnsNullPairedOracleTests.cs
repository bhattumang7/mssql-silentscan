using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskStrOutOfRangeReturnsNullRuleId)]
public sealed class StrOutOfRangeReturnsNullPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("out-of-range-length-or-decimal", Module("SELECT STR(1.5, 0) AS V;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("valid-length-and-decimal", Module("SELECT STR(1.5, 5) AS V;"), Statement), "out-of-range-length-or-decimal", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
