using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskHashBytesUnknownAlgorithmRuleId)]
public sealed class HashBytesUnknownAlgorithmPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("sha256-without-the-digit-two", Module("HASHBYTES('SHA256', S)"), Statement),
        new("sha2-384", Module("HASHBYTES('SHA2_384', S)"), Statement),
        new("hyphenated-name", Module("HASHBYTES(N'SHA-256', S)"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("sha2-256", Module("HASHBYTES('SHA2_256', S)"), Statement), "sha256-without-the-digit-two", OwnSetup: true),
        new(new("lower-case-sha2-512", Module("HASHBYTES('sha2_512', S)"), Statement), "sha256-without-the-digit-two", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, S VARCHAR(20) NOT NULL);\nGO\nINSERT INTO dbo.T (I, S) VALUES (1, 'a'), (2, 'b');\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
