using Microsoft.Data.SqlClient;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Optimizer;

public sealed class SynonymBindingDatabase : IAsyncLifetime
{
    private const string Script = """
        CREATE TABLE dbo.plain(id int);
        GO
        CREATE SYNONYM dbo.alias FOR dbo.plain;
        GO
        CREATE SYNONYM dbo.chained FOR dbo.alias;
        GO
        CREATE SYNONYM dbo.dangling FOR dbo.nothing;
        """;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private string database = "";

    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        database = await BlankDatabasePool.Shared.RentAsync(Options, null, null);
        await new ScriptDeployer(Options).DeployAsync(Script, database);
        ConnectionString = Options.BuildConnectionString(database);
    }

    public async Task DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await BlankDatabasePool.Shared.ReturnAsync(database);
    }
}

[Trait("Category", "Oracle")]
public sealed class SynonymBindingOracleTests(SynonymBindingDatabase database) : IClassFixture<SynonymBindingDatabase>
{
    [Theory]
    [InlineData("SELECT 1 FROM dbo.alias;", 0)]
    [InlineData("SELECT 1 FROM dbo.nothing;", 208)]
    [InlineData("SELECT 1 FROM dbo.dangling;", 5313)]
    [InlineData("SELECT 1 FROM dbo.chained;", 470)]
    [InlineData("SELECT 1 FROM dbo.plain (noexpand);", 8171)]
    [InlineData("SELECT 1 FROM dbo.plain WITH (SNAPSHOT);", 367)]
    public async Task TheEngineRaisesTheNumberOfTheTableReference(string sql, int number)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var raised = 0;
        try
        {
            await command.ExecuteNonQueryAsync();
        }
        catch (SqlException exception)
        {
            raised = exception.Number;
        }

        Assert.Equal(number, raised);
    }
}
