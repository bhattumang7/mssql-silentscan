using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class CostingDegreeOfParallelismOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(CostingDegreeOfParallelismOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync("CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, V INT NOT NULL);", _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    public static TheoryData<int, string, int?> Cases() => new()
    {
        { 0, string.Empty, null },
        { 0, "OPTION (MAXDOP 0)", 0 },
        { 0, "OPTION (MAXDOP 1)", 1 },
        { 0, "OPTION (MAXDOP 2)", 2 },
        { 0, "OPTION (MAXDOP 3)", 3 },
        { 0, "OPTION (MAXDOP 64)", 64 },
        { 2, string.Empty, null },
        { 2, "OPTION (MAXDOP 0)", 0 },
        { 2, "OPTION (MAXDOP 4)", 4 },
        { 1, string.Empty, null },
        { 1, "OPTION (MAXDOP 0)", 0 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task CostingDegreeOfParallelism_MatchesShowplanEstimatedAvailableDegreeOfParallelism(int scopedMaxDop, string hint, int? hintValue)
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        await ExecuteAsync(connectionString, $"ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = {scopedMaxDop};");
        try
        {
            var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
            var ours = CostModelContext.From(catalog, statementMaxDop: hintValue).EffectiveDop;
            var engine = await EstimatedAvailableDegreeOfParallelismAsync(connectionString, $"SELECT V FROM dbo.T {hint};");

            Assert.Equal(engine, ours);
        }
        finally
        {
            await ExecuteAsync(connectionString, "ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 0;");
        }
    }

    [Fact]
    public async Task CostingDegreeOfParallelism_TraceFlag8687LimitsSchedulerCountToOne()
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 8687 };

        var ours = CostModelContext.From(catalog).EffectiveDop;
        var engine = await EstimatedAvailableDegreeOfParallelismAsync(connectionString, "SELECT V FROM dbo.T OPTION (QUERYTRACEON 8687);");
        var unrestricted = await EstimatedAvailableDegreeOfParallelismAsync(connectionString, "SELECT V FROM dbo.T;");

        Assert.Equal(engine, ours);
        Assert.Equal(1, engine);
        Assert.NotEqual(unrestricted, engine);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> EstimatedAvailableDegreeOfParallelismAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET SHOWPLAN_XML ON;";
            await on.ExecuteNonQueryAsync();
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            var xml = (string)(await command.ExecuteScalarAsync())!;
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var properties = XDocument.Parse(xml).Descendants(ns + "OptimizerHardwareDependentProperties").First();
            return int.Parse(properties.Attribute("EstimatedAvailableDegreeOfParallelism")!.Value, CultureInfo.InvariantCulture);
        }
        finally
        {
            await using var off = connection.CreateCommand();
            off.CommandText = "SET SHOWPLAN_XML OFF;";
            await off.ExecuteNonQueryAsync();
        }
    }
}
