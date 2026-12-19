using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskStringAggNullSeparatorRuleId)]
public sealed class StringAggNullSeparatorPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("null-separator", Module("SELECT STRING_AGG(v, CAST(NULL AS VARCHAR(10))) AS V FROM (VALUES ('a'), ('b')) AS t(v);"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("non-null-separator", Module("SELECT STRING_AGG(v, ',') AS V FROM (VALUES ('a'), ('b')) AS t(v);"), Statement), "null-separator", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
