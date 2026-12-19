using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WindowFrameImplicitDefaultRangeFrameRuleId)]
public sealed class ImplicitDefaultRangeFramePairedOracleTests : RuleOracle
{
    private const string Fired = "order-by-without-frame";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WindowFrameFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((WindowFrameFinding)finding) with { RewritableFragmentText = "ROWS 7 PRECEDING" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module(""), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("explicit-rows-frame", Module("ROWS UNBOUNDED PRECEDING"), Statement), Fired, OwnSetup: true),
    ];

    private static string Module(string frame) =>
        "CREATE TABLE dbo.T (I INT NOT NULL PRIMARY KEY, V INT NOT NULL);\nGO\nINSERT INTO dbo.T (I, V) VALUES (1, 1), (2, 2), (3, 3);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, SUM(V) OVER (ORDER BY I {frame}) AS S FROM dbo.T;\nEND\nGO\n";
}
