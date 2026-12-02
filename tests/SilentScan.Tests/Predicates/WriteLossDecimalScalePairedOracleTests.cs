using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossDecimalScaleRuleId)]
public sealed class WriteLossDecimalScalePairedOracleTests : RuleOracle
{
    private const string Firing = "wide-decimal-operands";

    private const string AddedFiring = "wide-decimal-operands-added";

    private const string SubtractedFiring = "wide-decimal-operands-subtracted";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @a DECIMAL(38,10) = 1.0000000001; DECLARE @b DECIMAL(38,10) = 1.0000000001; SELECT @a * @b AS V; END\nGO\n", "EXEC dbo.P;"),
        new(AddedFiring, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @a DECIMAL(38,10) = 1.0000000001; DECLARE @b DECIMAL(38,2) = 1.01; SELECT @a + @b AS V; END\nGO\n", "EXEC dbo.P;"),
        new(SubtractedFiring, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @a DECIMAL(38,10) = 1.0000000001; DECLARE @b DECIMAL(38,2) = 1.01; SELECT @a - @b AS V; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("added-operands-that-fit", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @a DECIMAL(18,10) = 1.0000000001; DECLARE @b DECIMAL(18,2) = 1.01; SELECT @a + @b AS V; END\nGO\n", "EXEC dbo.P;"), AddedFiring, OwnSetup: true),
        new(new("added-operands-with-the-same-scale", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @a DECIMAL(38,10) = 1.0000000001; DECLARE @b DECIMAL(38,10) = 1.0000000001; SELECT @a + @b AS V; END\nGO\n", "EXEC dbo.P;"), AddedFiring, OwnSetup: true),
        new(new("operands-that-fit", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @a DECIMAL(18,10) = 1.0000000001; DECLARE @b DECIMAL(18,10) = 1.0000000001; SELECT @a * @b AS V; END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
