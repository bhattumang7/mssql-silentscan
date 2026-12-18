using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRaiserrorLowSeverityLeavesErrorZeroRuleId)]
public sealed class RaiserrorLowSeverityLeavesErrorZeroPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("low-severity-without-seterror", Module("RAISERROR('w', 10, 1);\nSELECT @@ERROR AS V;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("seterror-given", Module("RAISERROR('w', 10, 1) WITH SETERROR;\nSELECT @@ERROR AS V;"), Statement), "low-severity-without-seterror", OwnSetup: true),
        new(new("no-error-check-after", Module("RAISERROR('w', 10, 1);\nSELECT 1 AS V;"), Statement), "low-severity-without-seterror", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
