using System.Globalization;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialNonParallelizableIntrinsicRuleId)]
public abstract class ForcedSerialSessionContextEngineAgreementTests : OracleTestFixture
{
    private const string IntrinsicReason = "NonParallelizableIntrinsicFunction";

    private const int FirstParallelLevel = 150;

    private const int FirstLevelParsingUseHint = 130;

    private static readonly (string Name, string Hint, int? HintLevel)[] Shapes =
    [
        ("Plain", string.Empty, null),
        ("HintedAboveThreshold", " OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'))", 150),
        ("HintedBelowThreshold", " OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110'))", 110),
    ];

    protected override string Ddl => FullDdl;

    protected abstract int[] Levels { get; }

    private static string FullDdl =>
        "CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');\nGO\n"
        + "INSERT INTO dbo.Big (Id, Grp) SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 100 FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;\nGO\n"
        + string.Concat(Shapes.Select(s => $"CREATE PROCEDURE dbo.P_{s.Name} AS BEGIN {Query(s.Hint)} END\nGO\n"));

    private static string Query(string hint) =>
        $"SELECT Grp, COUNT_BIG(*) AS Cnt FROM dbo.Big AS a WHERE CAST(SESSION_CONTEXT(N'k') AS INT) IS NULL AND a.Id IN (SELECT Id FROM dbo.Big WHERE Grp > 0) GROUP BY Grp{hint};";

    [Fact]
    public async Task ScannerFlagsSessionContextExactlyWhereTheEnginePlansTheQuerySerial()
    {
        var failures = new List<string>();
        foreach (var level in Levels)
        {
            await ExecuteAsync($"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {level.ToString(CultureInfo.InvariantCulture)};");
            var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, level);
            foreach (var shape in Shapes.Where(s => s.HintLevel is null || level >= FirstLevelParsingUseHint))
            {
                var plan = await PlanInSessionAsync(string.Empty, Query(shape.Hint));
                var reason = plan.Descendants().Where(e => e.Name.LocalName == "QueryPlan").Select(e => (string?)e.Attribute("NonParallelPlanReason")).FirstOrDefault(r => r is not null);
                var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ForcedSerialFinding>()
                    .Any(f => f.Kind == ForcedSerialFindingKind.NonParallelizableIntrinsic && f.SourcePath == $"dbo.P_{shape.Name}");
                var expectSerial = (shape.HintLevel ?? level) < FirstParallelLevel;
                if (reason != (expectSerial ? IntrinsicReason : null) || flagged != expectSerial)
                {
                    failures.Add($"level {level} {shape.Name}: engine reason '{reason}', scanner {(flagged ? "flags" : "is silent")}, expected {(expectSerial ? "serial" : "parallel")}");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}

public sealed class ForcedSerialSessionContextOnDockerTests : ForcedSerialSessionContextEngineAgreementTests
{
    protected override int[] Levels => [110, 140, 150, 160];
}

public sealed class ForcedSerialSessionContextOnLatestTests : ForcedSerialSessionContextEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override int[] Levels => [110, 140, 150, 170];
}
