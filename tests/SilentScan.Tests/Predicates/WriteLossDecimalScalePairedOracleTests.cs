using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossDecimalScaleRuleId)]
public sealed class WriteLossDecimalScalePairedOracleTests : RuleOracle
{
    private const string Firing = "wide-decimal-operands";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @a DECIMAL(38,10) = 1.0000000001; DECLARE @b DECIMAL(38,10) = 1.0000000001; SELECT @a * @b AS V; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("operands-that-fit", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @a DECIMAL(18,10) = 1.0000000001; DECLARE @b DECIMAL(18,10) = 1.0000000001; SELECT @a * @b AS V; END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
