using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskAggregateDecimalScaleCutRuleId)]
public sealed class AggregateDecimalScaleCutPairedOracleTests : RuleOracle
{
    private const string Added = "sums-of-different-scales-added";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "SUM(Never) + SUM(Never)" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Added, Module("SUM(Price) + SUM(Tax)"), Statement),
        new("sums-of-different-scales-subtracted", Module("SUM(Price) - SUM(Tax)"), Statement),
        new("sum-and-column-of-different-scales", Module("SUM(Price) + Tax", " GROUP BY Tax"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("sums-of-the-same-scale-added", Module("SUM(Price) + SUM(Price)"), Statement), Added, OwnSetup: true),
    ];

    private static string Module(string expression, string grouping = "") =>
        "CREATE TABLE dbo.T (Price DECIMAL(18,2) NOT NULL, Tax DECIMAL(18,4) NOT NULL);\nGO\n"
        + "INSERT INTO dbo.T (Price, Tax) VALUES (1.01, 1.0001), (32.50, 0.0000);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT {expression} AS V FROM dbo.T{grouping};\nEND\nGO\n";
}
