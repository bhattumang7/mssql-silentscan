using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRandSequentialSeedRuleId)]
public sealed class RandSequentialSeedPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("rand-of-an-integer-column", Module("RAND(I)"), Statement),
        new("rand-of-a-shifted-column", Module("RAND(I * 7 + 1)"), Statement),
        new("rand-of-row-number", Module("RAND(ROW_NUMBER() OVER (ORDER BY I))"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("rand-of-a-checksum", Module("RAND(CHECKSUM(HASHBYTES('SHA2_256', S)))"), Statement), "rand-of-an-integer-column", OwnSetup: true),
        new(new("rand-of-a-constant", Module("RAND(42)"), Statement), "rand-of-an-integer-column", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, S VARCHAR(20) NOT NULL);\nGO\nINSERT INTO dbo.T (I, S) VALUES (1, 'a'), (2, 'b'), (3, 'c');\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
