using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossFormatMinutesRuleId)]
public sealed class WriteLossFormatMinutesPairedOracleTests : RuleOracle
{
    private const string Firing = "lowercase-month-in-a-date-pattern";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src DATE = '2024-03-15'; SELECT FORMAT(@src, 'yyyy-mm-dd') AS V; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("uppercase-month-in-a-date-pattern", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src DATE = '2024-03-15'; SELECT FORMAT(@src, 'yyyy-MM-dd') AS V; END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
