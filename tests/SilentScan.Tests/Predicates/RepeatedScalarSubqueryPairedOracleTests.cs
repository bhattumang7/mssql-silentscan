using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRepeatedScalarSubqueryRuleId)]
public sealed class RepeatedScalarSubqueryPairedOracleTests : RuleOracle
{
    private const string Fired = "same-aggregate-subquery-twice";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("SELECT (SELECT SUM(B) FROM dbo.T) AS X, (SELECT SUM(B) FROM dbo.T) AS Y;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("different-aggregate-subqueries", Module("SELECT (SELECT SUM(B) FROM dbo.T) AS X, (SELECT SUM(A) FROM dbo.T) AS Y;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE TABLE dbo.T (A INT NOT NULL, B INT NOT NULL, P CHAR(100) NOT NULL DEFAULT 'x');\nGO\nINSERT INTO dbo.T (A, B) SELECT TOP (50000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_objects x CROSS JOIN sys.all_objects y;\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
