using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskAggregateNotPushedIntoColumnstoreScanRuleId)]
public sealed class AggregateNotPushedIntoColumnstoreScanPairedOracleTests : RuleOracle
{
    private const string Fired = "ineligible-aggregate-over-columnstore";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("SELECT SUM(F) AS S FROM dbo.T;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("eligible-aggregate-over-columnstore", Module("SELECT SUM(N) AS S FROM dbo.T;"), Statement), Fired, OwnSetup: true),
        new(new("filter-already-keeps-rows-above-the-scan", Module("SELECT SUM(F) AS S FROM dbo.T WHERE N + N > 3;"), Statement), Fired, OwnSetup: true),
        new(new("grouping-expression-already-keeps-rows-above-the-scan", Module("SELECT SUM(F) AS S FROM dbo.T GROUP BY N % 2;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE TABLE dbo.T (N BIGINT NOT NULL, F FLOAT NOT NULL);\nGO\nINSERT INTO dbo.T (N, F) SELECT TOP (300000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_objects x CROSS JOIN sys.all_objects y CROSS JOIN sys.all_objects z;\nGO\nCREATE CLUSTERED COLUMNSTORE INDEX CCI ON dbo.T WITH (MAXDOP = 1);\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
