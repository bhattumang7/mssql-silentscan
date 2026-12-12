using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class OperatorCostModelParityOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(OperatorCostModelParityOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task OperatorCosts_MatchSqlServer2025Showplan()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Categories (
                CategoryId INT NOT NULL PRIMARY KEY CLUSTERED,
                CategoryName NVARCHAR(40) NOT NULL
            );
            GO
            CREATE TABLE dbo.Items (
                ItemId INT NOT NULL PRIMARY KEY CLUSTERED,
                CategoryId INT NOT NULL,
                SortValue INT NOT NULL,
                Payload CHAR(120) NOT NULL DEFAULT ('x')
            );
            GO
            WITH C AS (
                SELECT TOP (50) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Categories (CategoryId, CategoryName)
            SELECT n, CONCAT(N'Cat-', n) FROM C;
            GO
            WITH N AS (
                SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Items (ItemId, CategoryId, SortValue)
            SELECT n, ((n - 1) % 50) + 1, (n * 73) % 5000
            FROM N;
            GO
            UPDATE STATISTICS dbo.Categories WITH FULLSCAN;
            UPDATE STATISTICS dbo.Items WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var items = catalog.Find("dbo.Items")!;
        var categories = catalog.Find("dbo.Categories")!;
        var ctx = CostModelContext.From(catalog, statementMaxDop: 1);

        var itemsRows = (double)items.RowCount!.Value;
        var itemsPages = (double)items.DataPageCount!.Value;
        var catRows = (double)categories.RowCount!.Value;
        var catPages = (double)categories.DataPageCount!.Value;

        var scanPlan = await GetShowplanRootAsync(connectionString, "SELECT * FROM dbo.Items OPTION (MAXDOP 1);");
        var ourScan = OperatorCostModel.CostRangeScanOrSeek(itemsRows, itemsRows, itemsPages, isSeek: false, ctx);
        AssertClose("Clustered Scan IO", ourScan.IoCost, scanPlan.EstimateIo, 0.05);
        AssertClose("Clustered Scan CPU", ourScan.CpuCost, scanPlan.EstimateCpu, 0.05);
        AssertClose("Clustered Scan Subtree", ourScan.SubtreeCost, scanPlan.SubtreeCost, 0.05);

        var seekPlan = await GetShowplanRootAsync(connectionString, "SELECT * FROM dbo.Items WHERE ItemId = 42 OPTION (MAXDOP 1);");
        var ourSeek = OperatorCostModel.CostRangeScanOrSeek(1.0, itemsRows, itemsPages, isSeek: true, ctx);
        AssertClose("Clustered Seek IO", ourSeek.IoCost, seekPlan.EstimateIo, 0.01);
        AssertClose("Clustered Seek CPU", ourSeek.CpuCost, seekPlan.EstimateCpu, 0.01);
        AssertClose("Clustered Seek Subtree", ourSeek.SubtreeCost, seekPlan.SubtreeCost, 0.01);

        var sortPlan = await GetShowplanRootAsync(connectionString, "SELECT ItemId, SortValue, Payload FROM dbo.Items ORDER BY SortValue OPTION (MAXDOP 1);");
        var sortRowBytes = OperatorCostModel.EstimateAverageRowBytes(items, ["ItemId", "SortValue", "Payload"]);
        var ourSort = OperatorCostModel.CostSort(ourScan, itemsRows, sortRowBytes, ctx);
        AssertClose("Sort Local IO", ourSort.IoCost, sortPlan.EstimateIo, 0.05);
        AssertClose("Sort Local CPU", ourSort.CpuCost, sortPlan.EstimateCpu, 0.15);
        AssertClose("Sort Subtree", ourSort.SubtreeCost, sortPlan.SubtreeCost, 0.15);

        var hashPlan = await GetShowplanRootAsync(
            connectionString,
            "SELECT i.ItemId, c.CategoryName FROM dbo.Items i INNER JOIN dbo.Categories c ON i.CategoryId = c.CategoryId OPTION (HASH JOIN, MAXDOP 1);");
        var catScan = OperatorCostModel.CostRangeScanOrSeek(catRows, catRows, catPages, isSeek: false, ctx);
        var catRowBytes = OperatorCostModel.EstimateAverageRowBytes(categories, ["CategoryId", "CategoryName"]);
        var itemJoinBytes = OperatorCostModel.EstimateAverageRowBytes(items, ["ItemId", "CategoryId"]);
        var ourHash = OperatorCostModel.CostHashJoin(
            new JoinChildInput(catScan, catRows, catRowBytes),
            new JoinChildInput(ourScan, itemsRows, itemJoinBytes),
            itemsRows,
            ctx);
        AssertClose("Hash Join Subtree", ourHash.SubtreeCost, hashPlan.SubtreeCost, 0.20);
        if (hashPlan.EstimatedAvailableMemoryGrantKb is > 0)
        {
            AssertClose("AvailableMemoryGrantKb", ctx.AvailableMemoryBytes / 1024.0, hashPlan.EstimatedAvailableMemoryGrantKb.Value, 0.02);
        }

        var mergePlan = await GetShowplanRootAsync(
            connectionString,
            "SELECT i.ItemId, c.CategoryName FROM dbo.Items i INNER JOIN dbo.Categories c ON i.CategoryId = c.CategoryId OPTION (MERGE JOIN, MAXDOP 1);");
        var sortItems = OperatorCostModel.CostSort(ourScan, itemsRows, itemJoinBytes, ctx);
        var ourMerge = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(catScan, catRows, catRowBytes),
            new JoinChildInput(sortItems, itemsRows, itemJoinBytes),
            itemsRows,
            ctx);
        AssertClose("Merge Join Subtree", ourMerge.SubtreeCost, mergePlan.SubtreeCost, 0.20);

        var aggPlan = await GetShowplanRootAsync(connectionString, "SELECT COUNT(*) FROM dbo.Items OPTION (MAXDOP 1);");
        var ourAgg = OperatorCostModel.CostStreamAggregate(ourScan, itemsRows, 1.0, hasAggregateExpressions: true, ctx);
        AssertClose("StreamAgg Subtree", ourAgg.SubtreeCost, aggPlan.SubtreeCost, 0.10);
    }

    private static void AssertClose(string label, double actual, double expected, double relativeTolerance)
    {
        var diff = Math.Abs(actual - expected);
        var allowed = Math.Max(0.0005, expected * relativeTolerance);
        Assert.True(
            diff <= allowed,
            $"{label}: SilentScan={actual:F6}, SQLServer={expected:F6}, diff={diff:F6} > allowed={allowed:F6}");
    }

    private sealed record ShowplanRootMetrics(double EstimateIo, double EstimateCpu, double SubtreeCost, double? EstimatedAvailableMemoryGrantKb);

    private static async Task<ShowplanRootMetrics> GetShowplanRootAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        await using (var onCmd = connection.CreateCommand())
        {
            onCmd.CommandText = "SET SHOWPLAN_XML ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var xmlText = (string)(await cmd.ExecuteScalarAsync())!;
            var doc = XDocument.Parse(xmlText);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var queryPlan = doc.Descendants(ns + "QueryPlan").First();
            var rootRelOp = queryPlan.Elements(ns + "RelOp").First();
            var hwProps = queryPlan.Element(ns + "OptimizerHardwareDependentProperties");
            double? availGrantKb = hwProps?.Attribute("EstimatedAvailableMemoryGrant") is { } grantAttr
                ? double.Parse(grantAttr.Value, CultureInfo.InvariantCulture)
                : null;
            return new ShowplanRootMetrics(
                EstimateIo: double.Parse(rootRelOp.Attribute("EstimateIO")!.Value, CultureInfo.InvariantCulture),
                EstimateCpu: double.Parse(rootRelOp.Attribute("EstimateCPU")!.Value, CultureInfo.InvariantCulture),
                SubtreeCost: double.Parse(rootRelOp.Attribute("EstimatedTotalSubtreeCost")!.Value, CultureInfo.InvariantCulture),
                EstimatedAvailableMemoryGrantKb: availGrantKb);
        }
        finally
        {
            await using var offCmd = connection.CreateCommand();
            offCmd.CommandText = "SET SHOWPLAN_XML OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }
}
