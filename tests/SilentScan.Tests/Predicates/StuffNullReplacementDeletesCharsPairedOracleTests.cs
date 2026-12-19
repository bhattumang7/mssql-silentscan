using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskStuffNullReplacementDeletesCharsRuleId)]
public sealed class StuffNullReplacementDeletesCharsPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("null-replacement-literal", Module("SELECT STUFF('abcdef', 2, 3, NULL) AS V;"), Statement),
        new("typed-null-replacement", Module("SELECT STUFF('abcdef', 2, 3, CAST(NULL AS VARCHAR(10))) AS V;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("replacement-given", Module("SELECT STUFF('abcdef', 2, 3, 'X') AS V;"), Statement), "null-replacement-literal", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
