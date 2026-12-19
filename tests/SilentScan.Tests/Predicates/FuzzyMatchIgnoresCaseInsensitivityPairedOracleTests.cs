using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskFuzzyMatchIgnoresCaseInsensitivityRuleId)]
public sealed class FuzzyMatchIgnoresCaseInsensitivityPairedOracleTests : RuleOracle
{
    private const string Fired = "case-insensitive-column-compared";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((ControlFlowRiskFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((ControlFlowRiskFinding)finding) with { RewritableFragmentText = "NEVER" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("SELECT EDIT_DISTANCE(A, 'ABC') AS V FROM dbo.T;"), Statement),
        new("jaro-winkler-similarity", Module("SELECT JARO_WINKLER_SIMILARITY(A, 'ABC') AS V FROM dbo.T;"), Statement, Fired),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("case-sensitive-column-compared", Module("SELECT EDIT_DISTANCE(B, 'ABC') AS V FROM dbo.T;"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string statement) =>
        "ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = ON;\nGO\nCREATE TABLE dbo.T (A VARCHAR(20) COLLATE Latin1_General_100_CI_AS NOT NULL, B VARCHAR(20) COLLATE Latin1_General_100_CS_AS NOT NULL);\nGO\nINSERT INTO dbo.T (A, B) VALUES ('abc', 'abc');\nGO\nCREATE PROCEDURE dbo.P AS BEGIN\n" + statement + "\nEND\nGO\n";
}
