using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskUnicodeSurrogateSplitRuleId)]
public sealed class UnicodeSurrogateSplitPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("non-sc-surrogate-split", Module("SELECT UNICODE(N'\uD83D\uDE00' COLLATE Latin1_General_100_CI_AS) AS V;"), Statement),
        new("left-non-sc-surrogate-split", Module("SELECT UNICODE(LEFT(N'\uD83D\uDE00a' COLLATE Latin1_General_100_CI_AS, 1)) AS V;"), Statement),
        new("right-non-sc-surrogate-split", Module("SELECT UNICODE(RIGHT(N'a\uD83D\uDE00' COLLATE Latin1_General_100_CI_AS, 1)) AS V;"), Statement),
        new("substring-non-sc-surrogate-split", Module("SELECT UNICODE(SUBSTRING(N'\uD83D\uDE00a' COLLATE Latin1_General_100_CI_AS, 1, 1)) AS V;"), Statement),
        new("stuff-non-sc-surrogate-split", Module("SELECT UNICODE(SUBSTRING(STUFF(N'a\uD83D\uDE00b' COLLATE Latin1_General_100_CI_AS, 3, 1, N'X'), 2, 1)) AS V;"), Statement, "non-sc-surrogate-split"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("sc-collation", Module("SELECT UNICODE(N'\uD83D\uDE00' COLLATE Latin1_General_100_CI_AS_SC) AS V;"), Statement), "non-sc-surrogate-split", OwnSetup: true),
        new(new("cut-outside-the-pair", Module("SELECT UNICODE(SUBSTRING(N'ab\uD83D\uDE00' COLLATE Latin1_General_100_CI_AS, 1, 1)) AS V;"), Statement), "non-sc-surrogate-split", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
