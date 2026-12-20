using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskPatindexNullTextReturnsZeroRuleId)]
public sealed class PatindexNullTextReturnsZeroPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("null-text-argument", Module("SELECT PATINDEX('%a%', CAST(NULL AS TEXT)) AS V;"), Statement),
        new("null-pattern-over-a-text-column", "CREATE TABLE dbo.T (V TEXT NULL);\nINSERT INTO dbo.T VALUES ('abc');\nGO\n" + Module("SELECT PATINDEX(NULL, V) AS V FROM dbo.T;"), Statement, "null-text-argument"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("null-ntext-or-varchar-max", Module("SELECT PATINDEX('%a%', CAST(NULL AS VARCHAR(MAX))) AS V;"), Statement), "null-text-argument", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
