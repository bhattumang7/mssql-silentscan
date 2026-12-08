using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskOpaqueBytesCastToTextRuleId)]
public sealed class OpaqueBytesCastToTextPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("hash-cast-to-varchar", Module("CAST(HASHBYTES('SHA2_256', S) AS VARCHAR(64))"), Statement),
        new("hash-converted-to-nvarchar", Module("CONVERT(NVARCHAR(32), HASHBYTES('SHA2_256', S))"), Statement),
        new("rowversion-cast-to-varchar", Module("CAST(Rv AS VARCHAR(20))"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("hash-converted-with-hex-style", Module("CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', S), 2)"), Statement), "hash-cast-to-varchar", OwnSetup: true),
        new(new("binary-column-holding-text", Module("CAST(B AS VARCHAR(40))"), Statement), "hash-cast-to-varchar", OwnSetup: true),
        new(new("hash-cast-to-binary", Module("CAST(HASHBYTES('SHA2_256', S) AS BINARY(32))"), Statement), "hash-cast-to-varchar", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, S VARCHAR(20) NOT NULL, Rv ROWVERSION, B VARBINARY(40) NOT NULL);\nGO\nINSERT INTO dbo.T (I, S, B) VALUES (1, 'abc', 0x616263);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
