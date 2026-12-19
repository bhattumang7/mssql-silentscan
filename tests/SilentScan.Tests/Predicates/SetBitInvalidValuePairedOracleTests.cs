using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSetBitInvalidValueRuleId)]
public sealed class SetBitInvalidValuePairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    private const string Firing = "bit-value-other-than-zero-or-one-on-binary";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, Module("SELECT SET_BIT(0x00, 0, 2) AS V;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("bit-value-of-zero-or-one", Module("SELECT SET_BIT(0x00, 0, 1) AS V;"), Statement), Firing, OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
