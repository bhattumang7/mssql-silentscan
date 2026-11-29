using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossDateAddFractionRuleId)]
public sealed class WriteLossDateAddFractionPairedOracleTests : RuleOracle
{
    private const string Firing = "fractional-number-of-days";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @d DATETIME = '20240101'; DECLARE @n DECIMAL(5,2) = 1.5; SELECT DATEADD(day, @n, @d) AS V; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("whole-number-of-days", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @d DATETIME = '20240101'; DECLARE @n INT = 2; SELECT DATEADD(day, @n, @d) AS V; END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
