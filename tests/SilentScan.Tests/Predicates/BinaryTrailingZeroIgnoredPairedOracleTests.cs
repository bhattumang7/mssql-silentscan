using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskBinaryTrailingZeroIgnoredRuleId)]
public sealed class BinaryTrailingZeroIgnoredPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("trailing-zero-binary-comparison", Module("SELECT CASE WHEN 0x01 = 0x0100 THEN 1 ELSE 0 END AS V;"), Statement),
        new("empty-vs-zero-binary-comparison", Module("SELECT CASE WHEN 0x00 = 0x THEN 1 ELSE 0 END AS V;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("distinct-binary-content", Module("SELECT CASE WHEN 0x01 = 0x02 THEN 1 ELSE 0 END AS V;"), Statement), "trailing-zero-binary-comparison", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
