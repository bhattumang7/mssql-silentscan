using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskUnpivotDropsNullRowsRuleId)]
public sealed class UnpivotDropsNullRowsPairedOracleTests : RuleOracle
{
    private const string Fired = "unpivot-of-a-nullable-column";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "dbo.Never" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("NULL"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("unpivot-of-not-null-columns", Module("NOT NULL"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string nullability) =>
        $"CREATE TABLE dbo.T (Id INT NOT NULL, A INT {nullability}, B INT {nullability});\nGO\n"
        + $"INSERT INTO dbo.T (Id, A, B) VALUES (1, 1, 2), (2, 3, {(nullability == "NULL" ? "NULL" : "4")});\nGO\n"
        + "CREATE PROCEDURE dbo.P AS BEGIN\nSELECT Id, Name, Score FROM dbo.T UNPIVOT (Score FOR Name IN (A, B)) AS u ORDER BY Id, Name;\nEND\nGO\n";
}
