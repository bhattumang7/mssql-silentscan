using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossStrOutputRuleId)]
public sealed class WriteLossStrOutputPairedOracleTests : RuleOracle
{
    private const string Firing = "number-that-can-outgrow-the-requested-width";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WriteLossFinding)finding) with { ColumnName = "@other" },
        finding => ((WriteLossFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Firing, "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src BIGINT = 12345678901234567; SELECT STR(@src) AS V; END\nGO\n", "EXEC dbo.P;"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("number-converted-without-str", "CREATE PROCEDURE dbo.P AS BEGIN DECLARE @src BIGINT = 12345678901234567; SELECT CONVERT(VARCHAR(50), @src) AS V; END\nGO\n", "EXEC dbo.P;"), Firing, OwnSetup: true),
    ];
}
