using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WindowFrameLargeRowsFrameRuleId)]
public sealed class LargeRowsFramePairedOracleTests : RuleOracle
{
    private const string Fired = "large-rows-frame";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((WindowFrameFinding)finding) with { SourcePath = "dbo.Other" },
        finding => ((WindowFrameFinding)finding) with { RewritableFragmentText = "ROWS 7 PRECEDING" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Fired, Module("ROWS 20000 PRECEDING"), Statement),
        new("reversed-following-offset", Module("ROWS BETWEEN 10000 FOLLOWING AND UNBOUNDED FOLLOWING"), Statement, Fired),
        new("lag-with-a-variable-offset", Module("ROWS 1 PRECEDING").Replace("SUM(V) OVER (ORDER BY I ROWS 1 PRECEDING)", "LAG(V, @n) OVER (ORDER BY I)", StringComparison.Ordinal).Replace("BEGIN\n", "BEGIN\nDECLARE @n INT = 1;\n", StringComparison.Ordinal), Statement, Fired),
        new("lead-with-a-distant-offset", Module("ROWS 1 PRECEDING").Replace("SUM(V) OVER (ORDER BY I ROWS 1 PRECEDING)", "LEAD(V, 10000) OVER (ORDER BY I)", StringComparison.Ordinal), Statement, Fired),
        new("both-bounds-preceding", Module("ROWS BETWEEN 20000 PRECEDING AND 10000 PRECEDING"), Statement, Fired),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("lag-with-a-constant-offset", Module("ROWS 1 PRECEDING").Replace("SUM(V) OVER (ORDER BY I ROWS 1 PRECEDING)", "LAG(V, 2 + 3) OVER (ORDER BY I)", StringComparison.Ordinal), Statement), Fired, OwnSetup: true),
        new(new("small-rows-frame", Module("ROWS 9998 PRECEDING"), Statement), Fired, OwnSetup: true),
        new(new("reversed-preceding-offset-in-memory", Module("ROWS BETWEEN 9999 PRECEDING AND UNBOUNDED FOLLOWING"), Statement, "small-rows-frame"), Fired, OwnSetup: true),
    ];

    private static string Module(string frame) =>
        "CREATE TABLE dbo.T (I INT NOT NULL PRIMARY KEY, V INT NOT NULL);\nGO\nINSERT INTO dbo.T (I, V) VALUES (1, 1), (2, 2), (3, 3);\nGO\n"
        + $"CREATE PROCEDURE dbo.P AS BEGIN\nSELECT I, SUM(V) OVER (ORDER BY I {frame}) AS S FROM dbo.T;\nEND\nGO\n";
}
