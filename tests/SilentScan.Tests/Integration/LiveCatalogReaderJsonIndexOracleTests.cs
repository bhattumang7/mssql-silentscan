using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class LiveCatalogReaderJsonIndexOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(LiveCatalogReaderJsonIndexOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task ReadAsync_JsonIndex_IsFlaggedAndCarriesItsPaths()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Listed (Id INT NOT NULL PRIMARY KEY CLUSTERED, D JSON NOT NULL);
            GO
            CREATE JSON INDEX IXJ_Listed ON dbo.Listed (D) FOR ('$.a', '$.b');
            GO
            CREATE TABLE dbo.Whole (Id INT NOT NULL PRIMARY KEY CLUSTERED, D JSON NOT NULL);
            GO
            CREATE JSON INDEX IXJ_Whole ON dbo.Whole (D);
            """,
            _databaseName);

        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(_databaseName)).ReadAsync();

        var listed = Assert.Single(catalog.Find("dbo.Listed")!.Indexes, i => i.Name == "IXJ_Listed");
        var whole = Assert.Single(catalog.Find("dbo.Whole")!.Indexes, i => i.Name == "IXJ_Whole");

        Assert.True(listed.IsJsonIndex);
        Assert.True(whole.IsJsonIndex);
        Assert.Equal(["$.a", "$.b"], listed.JsonPaths!.Order(StringComparer.Ordinal));
        Assert.Equal(["$"], whole.JsonPaths!);
        Assert.Equal(["D"], listed.KeyColumns);
        Assert.Equal(SqlTypeCategory.Json, catalog.Find("dbo.Listed")!.FindColumn("D", catalog.IdentifierComparer)?.Type?.Category);
    }
}
