using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskColonFractionReadAsMillisecondsRuleId)]
public sealed class ColonFractionReadAsMillisecondsPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("one-digit-after-a-colon", Module("CAST('10:11:12:5' AS TIME(3))"), Statement),
        new("two-digits-into-datetime2", Module("CAST('2024-01-01 10:11:12:50' AS DATETIME2(3))"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("fraction-after-a-period", Module("CAST('10:11:12.5' AS TIME(3))"), Statement), "one-digit-after-a-colon", OwnSetup: true),
        new(new("three-digits-after-a-colon", Module("CAST('10:11:12:500' AS TIME(3))"), Statement), "one-digit-after-a-colon", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL);\nGO\nINSERT INTO dbo.T (I) VALUES (1);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
