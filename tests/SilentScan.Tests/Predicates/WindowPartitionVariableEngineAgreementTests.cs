using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Live;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WindowPartitionVariableBelowCompat160RuleId)]
public abstract class WindowPartitionVariableEngineAgreementTests : OracleTestFixture
{
    private sealed record Shape(string Name, string Body, bool Fires, bool SeeksAccount);

    private const string Rn = "ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY HappenedAt)";

    private const string Declare = "DECLARE @a INT = 7; ";

    private const string InnerSelect = "SELECT EventId, AccountId, Other, " + Rn + " AS Position";

    private const string Inner = InnerSelect + " FROM dbo.Events";

    private static readonly Shape[] Shapes =
    [
        new("DerivedTableVariable", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("DerivedTableVariableOnTheLeft", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n WHERE @a = n.AccountId AND n.Position = 1;", true, false),
        new("CteVariable", $"{Declare}WITH n AS ({Inner}) SELECT EventId FROM n WHERE AccountId = @a AND Position = 1;", true, false),
        new("RenamedPartitionColumn", $"{Declare}SELECT n.EventId FROM (SELECT EventId, AccountId AS Acc, {Rn} AS Position FROM dbo.Events) AS n WHERE n.Acc = @a AND n.Position = 1;", true, false),
        new("InnerFilterBesideTheWindow", $"{Declare}SELECT n.EventId FROM (SELECT EventId, AccountId, {Rn} AS Position FROM dbo.Events WHERE Other > 1) AS n WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("TwoWindowsSamePartition", $"{Declare}SELECT n.EventId FROM ({InnerSelect}, RANK() OVER (PARTITION BY AccountId ORDER BY Other) AS Rk FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1 AND n.Rk = 1;", true, false),
        new("PartitionByTwoColumns", $"{Declare}SELECT n.EventId FROM (SELECT EventId, AccountId, ROW_NUMBER() OVER (PARTITION BY AccountId, Other ORDER BY HappenedAt) AS Position FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("UnrelatedJoinBesideTheDerivedTable", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n CROSS JOIN (SELECT 1 AS J) AS m WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("UnrelatedJoinInsideTheDerivedTable", $"{Declare}SELECT n.EventId FROM ({InnerSelect} FROM dbo.Events CROSS JOIN (SELECT 1 AS J) AS m) AS n WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("UnrelatedJoinAtBothLevels", $"{Declare}SELECT n.EventId FROM ({InnerSelect} FROM dbo.Events CROSS JOIN (SELECT 1 AS J) AS m) AS n CROSS JOIN (SELECT 1 AS J) AS o WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("TableJoinBesideTheDerivedTable", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n CROSS JOIN dbo.Plain AS p WHERE n.AccountId = @a AND n.Position = 1 AND p.EventId = 1;", false, false),
        new("Literal", $"SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = 7 AND n.Position = 1;", false, true),
        new("CompatibilityHint160", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'));", false, true),
        new("CompatibilityHint150", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'));", true, false),
        new("OptionRecompile", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1 OPTION (RECOMPILE);", false, true),
        new("HotfixesHint", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1 OPTION (USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES'));", false, true),
        new("TraceFlag4199", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1 OPTION (QUERYTRACEON 4199);", false, true),
        new("OtherTraceFlag", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a AND n.Position = 1 OPTION (QUERYTRACEON 9481);", true, false),
        new("NtileWindow", $"{Declare}SELECT n.EventId FROM (SELECT EventId, AccountId, NTILE(4) OVER (PARTITION BY AccountId ORDER BY HappenedAt) AS Position FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("DenseRankWindow", $"{Declare}SELECT n.EventId FROM (SELECT EventId, AccountId, DENSE_RANK() OVER (PARTITION BY AccountId ORDER BY HappenedAt) AS Position FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("SumWindow", $"{Declare}SELECT n.EventId FROM (SELECT EventId, AccountId, SUM(Other) OVER (PARTITION BY AccountId) AS Position FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("LagWindow", $"{Declare}SELECT n.EventId FROM (SELECT EventId, AccountId, LAG(Other) OVER (PARTITION BY AccountId ORDER BY HappenedAt) AS Position FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("FilterOnNonPartitionColumn", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n WHERE n.Other = @a AND n.Position = 1;", false, false),
        new("SecondWindowPartitionsByOtherColumn", $"{Declare}SELECT n.EventId FROM ({InnerSelect}, RANK() OVER (PARTITION BY Other ORDER BY HappenedAt) AS Rk FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1 AND n.Rk = 1;", false, false),
        new("WindowOutputNotUsed", $"{Declare}SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @a;", false, true),
        new("UnusedSecondWindowOnAnotherColumn", $"{Declare}SELECT n.EventId FROM ({InnerSelect}, RANK() OVER (PARTITION BY Other ORDER BY HappenedAt) AS Rk FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1;", true, false),
        new("FilterInsideTheDerivedTable", $"{Declare}SELECT n.EventId FROM (SELECT EventId, AccountId, {Rn} AS Position FROM dbo.Events WHERE AccountId = @a) AS n WHERE n.Position = 1;", false, true),
        new("NarrowerIntegerVariable", $"DECLARE @s SMALLINT = 7; SELECT n.EventId FROM ({Inner}) AS n WHERE n.AccountId = @s AND n.Position = 1;", true, false),
        new("ColumnListRenamesThePartitionColumn", $"{Declare}SELECT n.A FROM ({Inner}) AS n (A, B, C, D) WHERE n.B = @a AND n.D = 1;", true, false),
        new("LiteralRangeBesideTheVariable", $"{Declare}SELECT n.EventId FROM (SELECT EventId, AccountId, ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY EventId) AS Position FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.AccountId < 3 AND n.Position = 1;", false, true),
        new("NoIndexOnThePartitionColumn", $"{Declare}SELECT n.EventId FROM (SELECT EventId, AccountId, ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY HappenedAt) AS Position FROM dbo.Plain) AS n WHERE n.AccountId = @a AND n.Position = 1;", false, false),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        """
        ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 150;
        GO
        CREATE TABLE dbo.Events (EventId INT NOT NULL PRIMARY KEY, AccountId INT NOT NULL, Other INT NOT NULL, HappenedAt DATETIME NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
        CREATE INDEX IX_Events_Account ON dbo.Events (AccountId);
        CREATE TABLE dbo.Plain (EventId INT NOT NULL PRIMARY KEY, AccountId INT NOT NULL, HappenedAt DATETIME NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
        GO
        INSERT INTO dbo.Events (EventId, AccountId, Other, HappenedAt)
        SELECT n, n % 2000 + 1, n % 50, DATEADD(MINUTE, n, '2020-01-01')
        FROM (SELECT TOP (60000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS INT) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS numbers;
        INSERT INTO dbo.Plain (EventId, AccountId, HappenedAt) SELECT EventId, AccountId, HappenedAt FROM dbo.Events;
        GO

        """
        + string.Concat(Shapes.Select(s => $"CREATE PROCEDURE dbo.P_{s.Name} AS BEGIN {s.Body} END\nGO\n"));

    [Fact]
    public async Task ScannerFiresExactlyWhereTheRealPlanLosesTheSeekOnThePartitionColumn()
    {
        var result = await LiveScanRunner.RunAsync(Options.BuildConnectionString(DatabaseName));
        var flagged = result.Report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<WindowPartitionVariableFinding>()
            .Select(f => f.SourcePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var failures = new List<string>();
        foreach (var shape in Shapes)
        {
            var plan = XDocument.Parse(await CaptureActualPlanAsync(shape.Body));
            var table = shape.Name == "NoIndexOnThePartitionColumn" ? "Plain" : "Events";
            if (ShowPlan.SeekedColumns(plan, table).Contains("AccountId") != shape.SeeksAccount)
            {
                failures.Add($"{shape.Name}: the plan {(shape.SeeksAccount ? "does not seek" : "seeks")} AccountId");
            }

            if (flagged.Contains($"dbo.P_{shape.Name}") != shape.Fires)
            {
                failures.Add($"{shape.Name}: scanner fired = {!shape.Fires}, expected {shape.Fires}");
            }
        }

        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    [Fact]
    public async Task DatabaseScopedOptimizerHotfixes_SilenceTheScannerExactlyWhenThePlanSeeks()
    {
        const string procedure = "dbo.P_DerivedTableVariable";
        var body = Shapes.Single(s => s.Name == "DerivedTableVariable").Body;
        var observed = new List<(bool Seeks, bool Flagged)>();
        foreach (var setting in new[] { "OFF", "ON" })
        {
            await ExecuteAsync($"ALTER DATABASE SCOPED CONFIGURATION SET QUERY_OPTIMIZER_HOTFIXES = {setting};");
            try
            {
                var plan = XDocument.Parse(await CaptureActualPlanAsync(body));
                var result = await LiveScanRunner.RunAsync(Options.BuildConnectionString(DatabaseName));
                var flagged = result.Report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<WindowPartitionVariableFinding>()
                    .Any(f => string.Equals(f.SourcePath, procedure, StringComparison.OrdinalIgnoreCase));
                observed.Add((ShowPlan.SeekedColumns(plan, "Events").Contains("AccountId"), flagged));
            }
            finally
            {
                await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET QUERY_OPTIMIZER_HOTFIXES = OFF;");
            }
        }

        Assert.Equal([(false, true), (true, false)], observed);
    }
}

public sealed class WindowPartitionVariableOnDockerTests : WindowPartitionVariableEngineAgreementTests
{
}

public sealed class WindowPartitionVariableOnLatestTests : WindowPartitionVariableEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
