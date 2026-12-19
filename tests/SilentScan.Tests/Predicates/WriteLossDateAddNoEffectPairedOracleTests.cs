using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossDateAddNoEffectRuleId)]
public sealed class WriteLossDateAddNoEffectPairedOracleTests : RuleOracle
{
    private const string Firing = "amount-finer-than-the-type";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @d DATETIME = '20240101';  SELECT DATEADD(millisecond, 1, @d) AS V; END\nGO\n", "EXEC dbo.P;"),
        new("time-full-day-wrap", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @d TIME(7) = '10:00:00'; SELECT DATEADD(hour, 24, @d) AS V; END\nGO\n", "EXEC dbo.P;", Proves: Firing),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("type-precise-enough", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @d DATETIME2(7) = '20240101'; SELECT DATEADD(millisecond, 1, @d) AS V; END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
