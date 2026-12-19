using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskRepeatedNextValueInOneRowRuleId)]
public sealed class RepeatedNextValueInOneRowPairedOracleTests : RuleOracle
{
    private const string Fired = "same-sequence-twice-in-a-row";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("DECLARE @t TABLE (A INT, B INT);\nINSERT INTO @t SELECT NEXT VALUE FOR dbo.S, NEXT VALUE FOR dbo.S;\nSELECT CASE WHEN A = B THEN 1 ELSE 0 END AS Same FROM @t;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("different-sequences-in-a-row", Module("DECLARE @t TABLE (A INT, B INT);\nINSERT INTO @t SELECT NEXT VALUE FOR dbo.S, NEXT VALUE FOR dbo.U;\nSELECT CASE WHEN A = B THEN 1 ELSE 0 END AS Same FROM @t;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE SEQUENCE dbo.S AS INT START WITH 100;\nGO\nCREATE SEQUENCE dbo.U AS INT START WITH 5000;\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
