using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskGenerateSeriesAlwaysEmptyRuleId)]
public sealed class GenerateSeriesAlwaysEmptyPairedOracleTests : RuleOracle
{
    private const string Fired = "step-away-from-stop";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("SELECT value FROM GENERATE_SERIES(10, 1, 1);"), Statement),
        new("descending-tinyint-bounds", Module("SELECT value FROM GENERATE_SERIES(CAST(5 AS TINYINT), CAST(1 AS TINYINT));"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("step-omitted", Module("SELECT value FROM GENERATE_SERIES(10, 1);"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
