using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskToDateTimeOffsetRelabelsRuleId)]
public sealed class ToDateTimeOffsetRelabelsPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("offset-value-relabelled", Module("TODATETIMEOFFSET(O, '+05:00')"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("offset-added-to-a-local-value", Module("TODATETIMEOFFSET(D, '+05:00')"), Statement), "offset-value-relabelled", OwnSetup: true),
    ];

    private static string Module(string expression) =>
        "CREATE TABLE dbo.T (I INT NOT NULL, O DATETIMEOFFSET NOT NULL, D DATETIME2 NOT NULL);\nGO\nINSERT INTO dbo.T (I, O, D) VALUES (1, '2024-01-01 10:00 +00:00', '2024-01-01 10:00');\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, {expression} AS V FROM dbo.T ORDER BY I;\nEND\nGO\n";
}
