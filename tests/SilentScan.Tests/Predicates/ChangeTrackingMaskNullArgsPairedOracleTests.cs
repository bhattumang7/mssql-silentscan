using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskChangeTrackingMaskNullArgsRuleId)]
public sealed class ChangeTrackingMaskNullArgsPairedOracleTests : RuleOracle
{
    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NeverWritten()" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new("null-column-id-or-mask", Module("SELECT CHANGE_TRACKING_IS_COLUMN_IN_MASK(CAST(NULL AS INT), 0x0000000001000000) AS V;"), Statement),
        new("unknown-column-name", "CREATE TABLE dbo.T (Id INT NOT NULL);\nGO\n" + Module("SELECT CHANGE_TRACKING_IS_COLUMN_IN_MASK(COLUMNPROPERTY(OBJECT_ID('dbo.T'), 'Missing', 'ColumnId'), 0x0000000001000000) AS V;"), Statement, "null-column-id-or-mask"),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("non-null-arguments", Module("SELECT CHANGE_TRACKING_IS_COLUMN_IN_MASK(1, 0x0000000001000000) AS V;"), Statement), "null-column-id-or-mask", OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nEND\nGO\n";
}
