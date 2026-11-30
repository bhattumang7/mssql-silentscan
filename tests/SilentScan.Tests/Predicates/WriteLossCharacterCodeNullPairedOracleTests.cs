using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossCharacterCodeNullRuleId)]
public sealed class WriteLossCharacterCodeNullPairedOracleTests : RuleOracle
{
    private const string Firing = "code-outside-range";

    private const string Supplementary = "supplementary-without-support";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "12345" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        Case(Firing, "CHAR(256)"),
        Case("negative-code", "NCHAR(-1)", Firing),
        Case(Supplementary, "NCHAR(65536)"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(Case("code-in-range", "CHAR(65)"), Firing, finding => ((WriteLossFinding)finding) with { ColumnName = "65" }, OwnSetup: true),
        new(Case("code-in-basic-plane", "NCHAR(65535)"), Supplementary, finding => ((WriteLossFinding)finding) with { ColumnName = "65535" }, OwnSetup: true),
    ];

    private static OracleCase Case(string name, string expression, string? proves = null) =>
        new(name, $"CREATE PROCEDURE dbo.P AS BEGIN SELECT {expression} AS V; END\nGO\n", "EXEC dbo.P;", proves);
}
