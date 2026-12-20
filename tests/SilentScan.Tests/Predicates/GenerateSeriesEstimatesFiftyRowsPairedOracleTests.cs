using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskGenerateSeriesEstimatesFiftyRowsRuleId)]
public sealed class GenerateSeriesEstimatesFiftyRowsPairedOracleTests : RuleOracle
{
    private const string Fired = "series-bounded-by-a-local-variable";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("DECLARE @n INT = 100000;\nSELECT COUNT(*) AS C FROM GENERATE_SERIES(1, @n) AS g JOIN dbo.T AS t ON t.A = g.value;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("series-bounded-by-literals", Module("DECLARE @n INT = 100000;\nSELECT COUNT(*) AS C FROM GENERATE_SERIES(1, 100000) AS g JOIN dbo.T AS t ON t.A = g.value;"), Statement), Fired, OwnSetup: true),
        new(new("series-recompiled-with-the-variable-value", Module("DECLARE @n INT = 100000;\nSELECT COUNT(*) AS C FROM GENERATE_SERIES(1, @n) AS g JOIN dbo.T AS t ON t.A = g.value OPTION (RECOMPILE);"), Statement), Fired, OwnSetup: true, MinimumCompatibilityLevel: 170),
    ];

    private static string Module(string statement) =>
        "CREATE TABLE dbo.T (A INT NOT NULL, P CHAR(100) NOT NULL DEFAULT 'x');\nGO\nINSERT INTO dbo.T (A) SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects x CROSS JOIN sys.all_objects y;\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
