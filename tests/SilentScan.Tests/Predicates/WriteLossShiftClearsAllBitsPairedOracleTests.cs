using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossShiftClearsAllBitsRuleId)]
public sealed class WriteLossShiftClearsAllBitsPairedOracleTests : RuleOracle
{
    private const string Firing = "shift-reaches-width";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Firing, "TINYINT = 1", "LEFT_SHIFT(@v, 8)"),
        Case("operator-form", "SMALLINT = 1", "@v << 16", Firing),
        Case("negative-count", "INT = 1", "RIGHT_SHIFT(@v, -32)", Firing),
        Case("wide-integer", "BIGINT = 1", "@v >> 64", Firing),
        Case("binary-value", "BINARY(2) = 0x0102", "@v << 16", Firing),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(Case("count-below-width", "TINYINT = 1", "LEFT_SHIFT(@v, 7)"), Firing, OwnSetup: true),
    ];

    private static OracleCase Case(string name, string declaration, string expression, string? proves = null) =>
        new(name, $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @v {declaration}; SELECT {expression} AS V; END\nGO\n", "EXEC dbo.P;", proves);
}
