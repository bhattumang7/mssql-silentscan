using SilentScan.Core.Predicates;
using SilentScan.Live;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.OrAcrossColumnsWithOuterReferenceRuleId)]
public abstract class OrAcrossColumnsEngineAgreementTests : OracleTestFixture
{
    private const string Spool = "Table Spool";

    private sealed record Shape(string Name, string Body, bool Fires, string[] SeeksOnOrders, bool? ReadsUnderSpool = null);

    private static readonly string[] NoSeek = [];

    private static readonly string[] BothArms = ["BuyerId", "SellerId"];

    private static readonly Shape[] Shapes =
    [
        new("JoinOn", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;", true, NoSeek, true),
        new("JoinOnInnerTableFirst", "SELECT a.AccountId, o.OrderId FROM dbo.Orders AS o JOIN dbo.Accounts AS a ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;", true, NoSeek, true),
        new("LeftJoinNullSupplyingTable", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a LEFT JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;", true, NoSeek, true),
        new("RightJoinNullSupplyingTable", "SELECT a.AccountId, o.OrderId FROM dbo.Orders AS o RIGHT JOIN dbo.Accounts AS a ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;", true, NoSeek, true),
        new("ParenthesizedCondition", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON (o.BuyerId = a.AccountId OR o.SellerId = a.AltId);", true, NoSeek, true),
        new("OneConstantArm", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = 7;", true, NoSeek, true),
        new("VariableArm", "DECLARE @p INT = 7; SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = @p + 100000;", true, NoSeek, true),
        new("ThreeArmsWithARepeatedColumn", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.BuyerId = a.AltId OR o.SellerId = a.AltId;", true, NoSeek, true),
        new("BetweenAndInArms", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId BETWEEN a.AccountId AND a.AltId OR o.SellerId IN (a.AccountId, a.AltId);", true, NoSeek, true),
        new("InequalityArm", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId < a.AccountId OR o.SellerId = a.AltId;", true, NoSeek, true),
        new("UnindexedConjunctBesideTheOr", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.Pad = 'x' AND (o.BuyerId = a.AccountId OR o.SellerId = a.AltId);", true, NoSeek, true),
        new("ThreeTableChain", "SELECT o.OrderId FROM dbo.Regions AS r JOIN dbo.Accounts AS a ON a.AccountId = r.RegionId JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = r.RegionId;", true, NoSeek, true),
        new("SelfJoinOnTwoColumns", "SELECT x.OrderId, y.OrderId FROM dbo.Orders AS x JOIN dbo.Orders AS y ON y.BuyerId = x.Memo OR y.SellerId = x.OrderId;", true, NoSeek, true),
        new("CrossApply", "SELECT a.AccountId, x.OrderId FROM dbo.Accounts AS a CROSS APPLY (SELECT o.OrderId FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId) AS x;", true, NoSeek, true),
        new("CrossApplyWholeRow", "SELECT a.AccountId, x.Pad FROM dbo.Accounts AS a CROSS APPLY (SELECT o.Pad FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId) AS x;", true, NoSeek, true),
        new("CorrelatedExists", "SELECT a.AccountId FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId);", true, NoSeek, true),
        new("CorrelatedExistsWithUnindexedConjunct", "SELECT a.AccountId FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.Memo > 5 AND (o.BuyerId = a.AccountId OR o.SellerId = a.AltId));", true, NoSeek, true),
        new("CorrelatedExistsBesideAnotherConjunct", "SELECT a.AccountId FROM dbo.Accounts AS a WHERE a.Tier = 1 AND EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId);", true, NoSeek, true),
        new("SelfJoinOnTheKeyOfTheOtherAlias", "SELECT x.OrderId, y.OrderId FROM dbo.Orders AS x JOIN dbo.Orders AS y ON y.BuyerId = x.OrderId OR y.SellerId = x.OrderId;", false, ["OrderId"], false),
        new("SameOuterKeyColumnSmallOuterTable", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = a.AccountId;", false, NoSeek, true),
        new("SameOuterKeyColumnLargeOuterTable", "SELECT c.CustomerId, o.OrderId FROM dbo.Customers AS c JOIN dbo.Orders AS o ON o.BuyerId = c.CustomerId OR o.SellerId = c.CustomerId;", false, NoSeek, false),
        new("ArmIsAConjunctionOfComparisons", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON (o.BuyerId = a.AccountId AND o.Memo > 0) OR o.SellerId = a.AltId;", false, NoSeek, true),
        new("SameColumnArms","SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.BuyerId = a.AltId;", false, ["BuyerId"]),
        new("InListOnOneColumn", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId IN (a.AccountId, a.AltId);", false, ["BuyerId"]),
        new("NullArmOnTheSameColumn", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.Ref = a.AccountId OR o.Ref IS NULL;", false, ["Ref"]),
        new("UncorrelatedConstants", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = 5 OR o.SellerId = 7;", false, BothArms),
        new("UncorrelatedVariables", "DECLARE @p INT = 5; DECLARE @q INT = 7; SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = @p OR o.SellerId = @q;", false, BothArms),
        new("UnindexedArmColumn", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.Memo = a.AccountId;", false, NoSeek, true),
        new("ArmComparedWithConversion", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerCode = a.CodeN OR o.SellerId = a.AltId;", false, NoSeek, true),
        new("NegatedExists", "SELECT a.AccountId FROM dbo.Accounts AS a WHERE NOT EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId);", false, BothArms),
        new("ExistsOrExists", "SELECT a.AccountId FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId) OR EXISTS (SELECT 1 FROM dbo.Orders AS p WHERE p.SellerId = a.AltId);", false, BothArms),
        new("ExistsBesideAnotherDisjunct", "SELECT a.AccountId FROM dbo.Accounts AS a WHERE a.Tier = 2 OR EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId);", false, BothArms),
        new("ExistsInTheSelectList", "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId) THEN 1 ELSE 0 END FROM dbo.Accounts AS a;", false, BothArms),
        new("OuterApply", "SELECT a.AccountId, x.OrderId FROM dbo.Accounts AS a OUTER APPLY (SELECT o.OrderId FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId) AS x;", false, BothArms),
        new("ApplyWithTopAndOrderBy", "SELECT a.AccountId, x.OrderId FROM dbo.Accounts AS a CROSS APPLY (SELECT TOP (1) o.OrderId FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId ORDER BY o.OrderId) AS x;", false, BothArms),
        new("ApplyWithAggregate", "SELECT a.AccountId, x.N FROM dbo.Accounts AS a CROSS APPLY (SELECT COUNT(*) AS N FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId) AS x;", false, BothArms),
        new("UnionOfTwoJoins", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId UNION SELECT a.AccountId, p.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS p ON p.SellerId = a.AltId;", false, BothArms),
        new("InlineForceSeekHint", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o WITH (FORCESEEK) ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;", false, BothArms),
        new("InlineIndexHint", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o WITH (INDEX(IX_Orders_Buyer)) ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;", false, NoSeek),
        new("InlineForceScanHint", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o WITH (FORCESCAN) ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;", false, NoSeek),
        new("QueryLevelTableHint", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId OPTION (TABLE HINT(o, FORCESEEK));", false, BothArms),
        new("PreservedSideOfLeftJoin", "SELECT a.AccountId, o.OrderId FROM dbo.Orders AS o LEFT JOIN dbo.Accounts AS a ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;", false, NoSeek),
        new("PreservedSideOfRightJoin", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a RIGHT JOIN dbo.Orders AS o ON o.BuyerId = a.AccountId OR o.SellerId = a.AltId;", false, NoSeek),
        new("SeekableConjunctOnTheKey", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.OrderId = a.AccountId AND (o.BuyerId = a.AccountId OR o.SellerId = a.AltId);", false, ["OrderId"], false),
        new("SeekableConjunctInExists", "SELECT a.AccountId FROM dbo.Accounts AS a WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE o.OrderId = a.AccountId AND (o.BuyerId = a.AccountId OR o.SellerId = a.AltId));", false, ["OrderId"], false),
        new("EqualityJoinKeyBesideTheOr", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.Memo = a.AltId AND (o.BuyerId = a.AccountId OR o.SellerId = a.AltId);", false, NoSeek),
        new("ArmsAreConjunctions", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON (o.BuyerId = a.AccountId AND o.Memo > 0) OR o.SellerId = a.AltId;", false, NoSeek),
        new("ArmComparesForInequality", "SELECT a.AccountId, o.OrderId FROM dbo.Accounts AS a JOIN dbo.Orders AS o ON o.BuyerId <> a.AccountId OR o.SellerId = a.AltId;", false, NoSeek),
        new("ApplyWithDistinct", "SELECT a.AccountId, x.OrderId FROM dbo.Accounts AS a CROSS APPLY (SELECT DISTINCT o.OrderId FROM dbo.Orders AS o WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId) AS x;", false, NoSeek),
        new("ApplyOverTwoTables", "SELECT a.AccountId, x.OrderId FROM dbo.Accounts AS a CROSS APPLY (SELECT o.OrderId FROM dbo.Orders AS o JOIN dbo.Regions AS r ON r.RegionId = o.Memo WHERE o.BuyerId = a.AccountId OR o.SellerId = a.AltId) AS x;", false, NoSeek),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        """
        CREATE TABLE dbo.Accounts (AccountId INT NOT NULL PRIMARY KEY, AltId INT NOT NULL, Tier INT NOT NULL, CodeN NVARCHAR(20) NOT NULL);
        CREATE TABLE dbo.Regions (RegionId INT NOT NULL PRIMARY KEY, Label VARCHAR(20) NOT NULL);
        CREATE TABLE dbo.Customers (CustomerId INT NOT NULL PRIMARY KEY);
        CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, BuyerId INT NOT NULL, SellerId INT NOT NULL, Memo INT NOT NULL, Ref INT NULL, BuyerCode VARCHAR(20) NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x', Flag INT NOT NULL DEFAULT 0);
        CREATE INDEX IX_Orders_Flag ON dbo.Orders (Flag) WHERE Flag = 1;
        CREATE INDEX IX_Orders_Buyer ON dbo.Orders (BuyerId);
        CREATE INDEX IX_Orders_Seller ON dbo.Orders (SellerId);
        CREATE INDEX IX_Orders_Ref ON dbo.Orders (Ref);
        CREATE INDEX IX_Orders_Code ON dbo.Orders (BuyerCode);
        GO
        INSERT INTO dbo.Accounts (AccountId, AltId, Tier, CodeN)
        SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) + 1, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 3,
            CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS NVARCHAR(20))
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        INSERT INTO dbo.Regions (RegionId, Label)
        SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 'r' FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        INSERT INTO dbo.Customers (CustomerId)
        SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        INSERT INTO dbo.Orders (OrderId, BuyerId, SellerId, Memo, Ref, BuyerCode)
        SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
            20001 - ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 100 + 1,
            CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 2 = 0 THEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) END,
            CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS VARCHAR(20))
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        GO

        """
        + string.Concat(Shapes.Select(s => $"CREATE PROCEDURE dbo.P_{s.Name} AS BEGIN {s.Body} END\nGO\n"));

    [Fact]
    public async Task ScannerFiresExactlyWhereTheRealPlanScansTheTableUnderASpoolInsteadOfSeekingEachArm()
    {
        var result = await LiveScanRunner.RunAsync(Options.BuildConnectionString(DatabaseName));
        var flagged = result.Report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<OrAcrossColumnsFinding>()
            .Select(f => f.SourcePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var failures = new List<string>();
        foreach (var shape in Shapes)
        {
            var plan = await PlanInSessionAsync(string.Empty, shape.Body);
            var seeks = ShowPlan.SeekedColumns(plan, "Orders");

            if (flagged.Contains($"dbo.P_{shape.Name}") != shape.Fires)
            {
                failures.Add($"{shape.Name}: scanner fired = {!shape.Fires}, expected {shape.Fires}");
            }

            if (!seeks.SetEquals(shape.SeeksOnOrders))
            {
                failures.Add($"{shape.Name}: the plan seeks [{string.Join(", ", seeks.Order())}] on Orders, expected [{string.Join(", ", shape.SeeksOnOrders.Order())}]");
            }

            if (shape.ReadsUnderSpool is { } spool && ShowPlan.HasPhysicalOp(plan, Spool) != spool)
            {
                failures.Add($"{shape.Name}: the plan {(spool ? "has no" : "has a")} {Spool}");
            }
        }

        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }
}

public sealed class OrAcrossColumnsOnDockerTests : OrAcrossColumnsEngineAgreementTests
{
}

public sealed class OrAcrossColumnsOnLatestTests : OrAcrossColumnsEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
