using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSetTextSizeSilentCapRuleId)]
public sealed class SetTextSizeSilentCapPairedOracleTests : RuleOracle
{
    private const string Fired = "textsize-zero";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "SET TEXTSIZE 7" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("0"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("textsize-unlimited", Module("-1"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string size) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\nSET TEXTSIZE {size};\nSELECT REPLICATE(CAST('a' AS VARCHAR(MAX)), 10000) AS V;\nEND\nGO\n";
}
