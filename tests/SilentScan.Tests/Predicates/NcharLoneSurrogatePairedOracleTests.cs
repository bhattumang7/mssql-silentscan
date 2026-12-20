using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskNcharLoneSurrogateRuleId)]
public sealed class NcharLoneSurrogatePairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("surrogate-code-point", Module("SELECT UNICODE(NCHAR(55296)) AS V;"), Statement),
        new("surrogate-hexadecimal-code-point", Module("SELECT UNICODE(NCHAR(0xD800)) AS V;"), Statement, "surrogate-code-point"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("valid-scalar-value", Module("SELECT UNICODE(NCHAR(65)) AS V;"), Statement), "surrogate-code-point", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
