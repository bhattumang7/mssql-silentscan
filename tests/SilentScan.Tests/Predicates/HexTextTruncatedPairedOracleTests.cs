using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskHexTextTruncatedRuleId)]
public sealed class HexTextTruncatedPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("sha256-into-half-the-length", Module("CONVERT(VARCHAR(32), HASHBYTES('SHA2_256', S), 2)"), Statement),
        new("binary-column-with-prefix-style", Module("CONVERT(CHAR(32), B, 1)"), Statement),
        new("nvarchar-target", Module("CONVERT(NVARCHAR(30), B, 2)"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("sha256-into-the-full-length", Module("CONVERT(CHAR(64), HASHBYTES('SHA2_256', S), 2)"), Statement), "sha256-into-half-the-length", OwnSetup: true),
        new(new("max-target", Module("CONVERT(VARCHAR(MAX), B, 1)"), Statement), "sha256-into-half-the-length", OwnSetup: true),
        new(new("prefix-style-with-room", Module("CONVERT(CHAR(34), B, 1)"), Statement), "sha256-into-half-the-length", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, S VARCHAR(20) NOT NULL, B BINARY(16) NOT NULL);\nGO\nINSERT INTO dbo.T (I, S, B) VALUES (1, 'abc', 0x0102030405060708090A0B0C0D0E0F10);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
