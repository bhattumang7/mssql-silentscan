using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskTertiaryWeightsAlwaysNullRuleId)]
public sealed class TertiaryWeightsAlwaysNullPairedOracleTests : RuleOracle
{
    private const string Fired = "collation-without-tertiary-weights";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("SELECT TERTIARY_WEIGHTS(A) AS V FROM dbo.T;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("collation-with-tertiary-weights", Module("SELECT TERTIARY_WEIGHTS(B) AS V FROM dbo.T;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "CREATE TABLE dbo.T (A VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, B VARCHAR(20) COLLATE SQL_Latin1_General_Pref_CP1_CI_AS NOT NULL);\nGO\nINSERT INTO dbo.T (A, B) VALUES ('Abc', 'Abc');\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
