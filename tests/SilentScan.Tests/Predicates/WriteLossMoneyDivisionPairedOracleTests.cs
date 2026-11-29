using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossMoneyDivisionRuleId)]
public sealed class WriteLossMoneyDivisionPairedOracleTests : RuleOracle
{
    private const string Firing = "money-divided-as-money";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src MONEY = 1; DECLARE @parts INT = 3; SELECT @src / @parts * @parts AS V; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("money-converted-before-dividing", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src MONEY = 1; DECLARE @parts INT = 3; SELECT CONVERT(DECIMAL(19,6), @src) / @parts * @parts AS V; END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
