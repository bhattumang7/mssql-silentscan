using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskDistinctAggregatesReadInputTwiceRuleId)]
public sealed class DistinctAggregatesReadInputTwicePairedOracleTests : RuleOracle
{
    private const string Fired = "two-distinct-columns";

    private const string Statement = "EXEC dbo.P;";

    protected override int? MaximumCompatibilityLevel => 140;

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("SELECT COUNT(DISTINCT A) AS A, COUNT(DISTINCT B) AS B FROM dbo.T;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("one-distinct-column", Module("SELECT COUNT(DISTINCT A) AS A, SUM(DISTINCT A) AS B FROM dbo.T;"), Statement), Fired, OwnSetup: true),
        new(new("filtered-input-spooled-once", Module("SELECT COUNT(DISTINCT A) AS A, COUNT(DISTINCT B) AS B FROM dbo.T WHERE P <> 'y';"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE TABLE dbo.T (A INT NOT NULL, B INT NOT NULL, P CHAR(100) NOT NULL DEFAULT 'x');\nGO\nINSERT INTO dbo.T (A, B) SELECT TOP (50000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 1000 FROM sys.all_objects x CROSS JOIN sys.all_objects y;\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
