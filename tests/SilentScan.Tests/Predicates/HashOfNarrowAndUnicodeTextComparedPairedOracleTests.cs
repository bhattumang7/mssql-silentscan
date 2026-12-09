using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskHashOfNarrowAndUnicodeTextComparedRuleId)]
public sealed class HashOfNarrowAndUnicodeTextComparedPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("narrow-hash-equals-unicode-hash", Module("HASHBYTES('SHA2_256', A) = HASHBYTES('SHA2_256', B)"), Statement),
        new("unicode-literal-hashed", Module("HASHBYTES('SHA2_256', N'x') = HASHBYTES('SHA2_256', A)"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("hash-compared-with-a-constant", Module("HASHBYTES('SHA2_256', A) = 0x00"), Statement), "narrow-hash-equals-unicode-hash", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, A VARCHAR(20) NOT NULL, B NVARCHAR(20) NOT NULL, C VARCHAR(20) NOT NULL);\nGO\nINSERT INTO dbo.T (I, A, B, C) VALUES (1, 'x', N'x', 'x'), (2, 'y', N'z', 'y');\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I FROM dbo.T WHERE {expression} ORDER BY I;\nEND\nGO\n";
}
