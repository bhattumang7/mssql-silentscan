using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskStringBuiltinNullForLiteralRuleId)]
public sealed class StringBuiltinNullForLiteralPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("negative-space-count", Module("SPACE(-1)"), Statement),
        new("negative-replicate-count", Module("REPLICATE(S, -2)"), Statement),
        new("stuff-start-zero", Module("STUFF(S, 0, 1, 'x')"), Statement),
        new("stuff-negative-length", Module("STUFF(S, 1, -1, 'x')"), Statement),
        new("stuff-start-beyond-literal", Module("STUFF('abc', 4, 0, 'x')"), Statement),
        new("stuff-start-far-beyond-literal", Module("STUFF('abc', 9, 1, 'x')"), Statement),
        new("stuff-start-beyond-declared-length", Module("STUFF(S, 21, 0, 'x')"), Statement),
        new("stuff-start-beyond-declared-length-lob-replacement", Module("STUFF(S, 25, 1, CAST('x' AS VARCHAR(MAX)))"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("zero-replicate-count", Module("REPLICATE(S, 0)"), Statement), "negative-space-count", OwnSetup: true),
        new(new("stuff-start-one", Module("STUFF(S, 1, 0, 'x')"), Statement), "negative-space-count", OwnSetup: true),
        new(new("stuff-start-at-literal-end", Module("STUFF('abc', 3, 0, 'x')"), Statement), "negative-space-count", OwnSetup: true),
        new(new("stuff-start-at-declared-length", Module("STUFF(S, 20, 0, 'x')"), Statement), "negative-space-count", OwnSetup: true),
        new(new("stuff-start-beyond-max-column", Module("STUFF(M, 21, 0, 'x')"), Statement), "negative-space-count", OwnSetup: true),
        new(new("null-coalesced", Module("COALESCE(STUFF(S, 0, 1, 'x'), S)"), Statement), "negative-space-count", OwnSetup: true),
        new(new("null-handled", Module("ISNULL(STUFF(S, 0, 1, 'x'), S)"), Statement), "negative-space-count", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, S VARCHAR(20) NOT NULL, M VARCHAR(MAX) NULL);\nGO\nINSERT INTO dbo.T (I, S) VALUES (1, 'abc'), (2, 'def');\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
