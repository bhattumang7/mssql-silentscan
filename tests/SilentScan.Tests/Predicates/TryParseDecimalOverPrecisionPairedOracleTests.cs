using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskTryParseDecimalOverPrecisionRuleId)]
public sealed class TryParseDecimalOverPrecisionPairedOracleTests : RuleOracle
{
    private const string Fired = "more-than-38-digits-into-a-decimal";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module(38), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("at-most-38-digits-into-a-decimal", Module(37), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(int fraction) =>
        "CREATE PROCEDURE dbo.P AS BEGIN\nSELECT TRY_PARSE('1." + new string('1', fraction) + "' AS DECIMAL(10,4)) AS V;\nEND\nGO\n";
}
