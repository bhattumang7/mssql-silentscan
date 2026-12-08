using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossPowerResultRuleId)]
public sealed class WriteLossPowerResultPairedOracleTests : RuleOracle
{
    private const string Firing = "integer-base-fractional-result";

    private const string LiteralBase = "literal-base";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Firing, "INT = 2", "POWER(@base, -1)"),
        Case(LiteralBase, "INT = 2", "POWER(2, 0.5)", Firing),
        Case("whole-decimal-base", "DECIMAL(19, 0) = 2", "POWER(@base, -1)"),
        Case("scaled-decimal-base", "DECIMAL(10, 2) = 3", "POWER(@base, -1)"),
        Case("decimal-literal-base", "INT = 2", "POWER(10.0, -2)", "whole-decimal-base"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(Case("whole-positive-exponent", "INT = 2", "POWER(@base, 3)"), Firing, OwnSetup: true),
        new(Case("approximate-base", "FLOAT = 2", "POWER(@base, -1)"), Firing, OwnSetup: true),
        new(
            Case("literal-base-whole-result", "INT = 2", "POWER(4, 0.5)"),
            LiteralBase,
            finding => ((WriteLossFinding)finding) with { ColumnName = "4" },
            OwnSetup: true),
    ];

    private static OracleCase Case(string name, string declaration, string expression, string? proves = null) =>
        new(name, $"CREATE PROCEDURE dbo.P AS BEGIN DECLARE @base {declaration}; SELECT {expression} AS V; END\nGO\n", "EXEC dbo.P;", proves);
}
