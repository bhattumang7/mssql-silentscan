using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRegexpLikeUnicodePatternOnVarCharRuleId)]
public sealed class RegexpLikeUnicodePatternOnVarCharPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("unicode-pattern-on-varchar", Module("SELECT CASE WHEN REGEXP_LIKE(CAST('' AS VARCHAR(20)), N'^a\u4E2D') THEN 1 ELSE 0 END AS V;"), Statement),
        new("varchar-variable-input", Module("DECLARE @v VARCHAR(20) = '';\nSELECT CASE WHEN REGEXP_LIKE(@v, N'^a\u4E2D') THEN 1 ELSE 0 END AS V;"), Statement, "unicode-pattern-on-varchar"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("nvarchar-input", Module("SELECT CASE WHEN REGEXP_LIKE(CAST(N'' AS NVARCHAR(20)), N'^a\u4E2D') THEN 1 ELSE 0 END AS V;"), Statement), "unicode-pattern-on-varchar", OwnSetup: true),
        new(new("pattern-characters-held-by-the-code-page", Module("SELECT CASE WHEN REGEXP_LIKE(CAST('' AS VARCHAR(20)), N'^a\u20AC') THEN 1 ELSE 0 END AS V;"), Statement), "unicode-pattern-on-varchar", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
