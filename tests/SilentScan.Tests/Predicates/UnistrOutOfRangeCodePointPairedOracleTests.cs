using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskUnistrOutOfRangeCodePointRuleId)]
public sealed class UnistrOutOfRangeCodePointPairedOracleTests : RuleOracle
{
    private const string AboveMax = "code-point-above-max-unicode";

    private const string Statement = "EXEC dbo.P;";

    protected override int? MinimumCompatibilityLevel => 170;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "UNISTR(N'\\+10FFFF')" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(AboveMax, Module("UNISTR(N'\\+110000')"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("valid-supplementary-code-point", Module("UNISTR(N'\\+10FFFF')"), Statement), AboveMax, OwnSetup: true),
        new(new("bmp-code-point", Module("UNISTR(N'\\0041')"), Statement), AboveMax, OwnSetup: true),
    ];

    private static string Module(string expr) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT {expr} AS U;\nEND\nGO\n";
}
