using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Optimizer;

public sealed class TableMetadataAccessorDatabase : IAsyncLifetime
{
    private const string Script = """
        CREATE TABLE dbo.plain(id int);
        CREATE TABLE dbo.enabled_trigger(id int);
        CREATE TABLE dbo.disabled_trigger(id int);
        CREATE TABLE dbo.replication_trigger(id int);
        CREATE TABLE dbo.after_trigger(id int);
        GO
        CREATE VIEW dbo.view_trigger AS SELECT id FROM dbo.plain;
        GO
        CREATE TRIGGER dbo.tr_enabled ON dbo.enabled_trigger INSTEAD OF INSERT AS RETURN;
        GO
        CREATE TRIGGER dbo.tr_disabled ON dbo.disabled_trigger INSTEAD OF INSERT AS RETURN;
        GO
        CREATE TRIGGER dbo.tr_replication ON dbo.replication_trigger INSTEAD OF INSERT NOT FOR REPLICATION AS RETURN;
        GO
        CREATE TRIGGER dbo.tr_after ON dbo.after_trigger AFTER INSERT AS RETURN;
        GO
        CREATE TRIGGER dbo.tr_view ON dbo.view_trigger INSTEAD OF INSERT AS RETURN;
        GO
        DISABLE TRIGGER dbo.tr_disabled ON dbo.disabled_trigger;
        GO
        CREATE SYNONYM dbo.alias FOR dbo.plain;
        """;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private string database = "";

    public string ConnectionString { get; private set; } = "";

    public DatabaseCatalog Catalog { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        database = await BlankDatabasePool.Shared.RentAsync(Options, null, null);
        await new ScriptDeployer(Options).DeployAsync(Script, database);
        ConnectionString = Options.BuildConnectionString(database);
        Catalog = await new LiveCatalogReader(ConnectionString).ReadAsync();
    }

    public async Task DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await BlankDatabasePool.Shared.ReturnAsync(database);
    }
}

[Trait("Category", "Oracle")]
public sealed class TableMetadataAccessorOracleTests(TableMetadataAccessorDatabase database)
    : IClassFixture<TableMetadataAccessorDatabase>
{
    private const int PartialInsteadOfTriggers = 5316;

    [Theory]
    [InlineData("plain", false)]
    [InlineData("enabled_trigger", true)]
    [InlineData("disabled_trigger", false)]
    [InlineData("replication_trigger", true)]
    [InlineData("after_trigger", false)]
    [InlineData("view_trigger", true)]
    public async Task AnInsteadOfInsertTriggerIsFoundWhereTheEngineSeesOne(string name, bool expected)
    {
        var access = new ScannedCatalogAccess(database.Catalog);
        var table = new TableBinding();
        CatalogObjectAttach.Attach(table, access, access.FindObject($"dbo.{name}"), false, _ => 0);

        var raised = await ErrorNumber(
            $"MERGE dbo.{name} AS t USING (SELECT 1 AS id) AS s ON t.id = s.id "
            + "WHEN MATCHED THEN UPDATE SET id = s.id WHEN NOT MATCHED THEN INSERT (id) VALUES (s.id);");

        Assert.Equal(expected, table.HasInsteadOfInsertTrigger(false));
        Assert.Equal(expected ? PartialInsteadOfTriggers : 0, raised);
    }

    [Theory]
    [InlineData("SELECT 1 FROM dbo.alias, dbo.plain;", 0)]
    [InlineData("SELECT 1 FROM dbo.plain, dbo.alias;", 0)]
    [InlineData("SELECT 1 FROM dbo.alias, dbo.alias;", 1013)]
    [InlineData("SELECT 1 FROM dbo.plain, dbo.plain;", 1013)]
    public async Task TheEngineGivesASynonymItsOwnIdentityInTheFromClause(string sql, int number) =>
        Assert.Equal(number, await ErrorNumber(sql));

    private async Task<int> ErrorNumber(string sql)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        try
        {
            await command.ExecuteNonQueryAsync();
            return 0;
        }
        catch (SqlException exception)
        {
            return exception.Number;
        }
    }
}
