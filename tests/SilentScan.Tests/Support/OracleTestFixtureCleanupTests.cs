using Microsoft.Data.SqlClient;
using SilentScan.Verify;

namespace SilentScan.Tests.Support;

public sealed class OracleTestFixtureCleanupTests
{
    [Fact]
    public async Task InitializeAsync_WhenDeploymentFails_ReturnsTheDatabaseBlank()
    {
        var fixture = new FailingDeploymentFixture();
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(fixture.InitializeAsync);

            Assert.False(fixture.Pool.IsRented(fixture.ProvisionedName));
            Assert.Equal(0, await UserObjectCountAsync(fixture.ProvisionedName));
        }
        finally
        {
            await fixture.Pool.DropIdleAsync();
        }
    }

    [Fact]
    public async Task InitializeAsync_WhenSubclassSeedingFails_ReturnsTheDatabaseWithoutTheDeployedObjects()
    {
        var fixture = new FailingSeedFixture();
        try
        {
            await Assert.ThrowsAnyAsync<InvalidOperationException>(fixture.InitializeAsync);

            Assert.False(fixture.Pool.IsRented(fixture.ProvisionedName));
            Assert.Equal(0, await UserObjectCountAsync(fixture.ProvisionedName));
        }
        finally
        {
            await fixture.Pool.DropIdleAsync();
        }
    }

    [Fact]
    public async Task InitializeAsync_WhenSubclassSeedingSucceeds_SeedRunsAgainstTheDeployedDatabase()
    {
        var fixture = new SeededFixture();
        try
        {
            await fixture.InitializeAsync();
            try
            {
                Assert.Equal(1, await fixture.SeededRowCountAsync());
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }
        finally
        {
            await fixture.Pool.DropIdleAsync();
        }
    }

    [Fact]
    public async Task InitializeAsync_WhenDeploymentSucceeds_KeepsTheDeployedObjectsUntilDisposed()
    {
        var fixture = new SucceedingDeploymentFixture();
        try
        {
            await fixture.InitializeAsync();
            try
            {
                Assert.True(fixture.Pool.IsRented(fixture.ProvisionedName));
                Assert.Equal(1, await UserObjectCountAsync(fixture.ProvisionedName));
            }
            finally
            {
                await fixture.DisposeAsync();
            }

            Assert.False(fixture.Pool.IsRented(fixture.ProvisionedName));
            Assert.Equal(0, await UserObjectCountAsync(fixture.ProvisionedName));
        }
        finally
        {
            await fixture.Pool.DropIdleAsync();
        }
    }

    [Fact]
    public async Task InitializeAsync_OnAReusedDatabase_SeesNoCachedPlanFromTheEarlierTest()
    {
        var pool = new BlankDatabasePool();
        try
        {
            var earlier = new SharedPoolFixture(pool);
            await earlier.InitializeAsync();
            await earlier.RunProbeAsync();
            var earlierPlans = await earlier.CachedProbePlansAsync();
            var earlierName = earlier.ProvisionedName;
            await earlier.DisposeAsync();

            var later = new SharedPoolFixture(pool);
            await later.InitializeAsync();
            try
            {
                Assert.Equal(earlierName, later.ProvisionedName);
                Assert.True(earlierPlans > 0);
                Assert.Equal(0, await later.CachedProbePlansAsync());
            }
            finally
            {
                await later.DisposeAsync();
            }
        }
        finally
        {
            await pool.DropIdleAsync();
        }
    }

    private static async Task<int> UserObjectCountAsync(string databaseName)
    {
        await using var connection = new SqlConnection(SqlServerOptions.LocalDocker.BuildConnectionString(databaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0;", connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private abstract class PrivatePoolFixture : OracleTestFixture
    {
        public BlankDatabasePool Pool { get; } = new();

        public string ProvisionedName => DatabaseName;

        protected override BlankDatabasePool Databases => Pool;
    }

    private sealed class SharedPoolFixture(BlankDatabasePool pool) : OracleTestFixture
    {
        public string ProvisionedName => DatabaseName;

        protected override BlankDatabasePool Databases => pool;

        protected override string Ddl => "CREATE TABLE dbo.Fine (Id INT NOT NULL);";

        public Task RunProbeAsync() => ExecuteAsync("SELECT COUNT(*) FROM sys.objects WHERE name = N'cached_plan_probe';");

        public Task<int> CachedProbePlansAsync() => ScalarAsync<int>("""
            SELECT COUNT(*) FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS a
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS t
            WHERE a.attribute = 'dbid' AND CONVERT(int, a.value) = DB_ID()
              AND t.text LIKE N'%cached[_]plan[_]probe%' AND t.text NOT LIKE N'%dm[_]exec[_]query[_]stats%';
            """);
    }

    private sealed class FailingDeploymentFixture : PrivatePoolFixture
    {
        protected override string Ddl => "CREATE TABLE dbo.Broken (Id NOT_A_TYPE);";
    }

    private sealed class FailingSeedFixture : PrivatePoolFixture
    {
        protected override string Ddl => "CREATE TABLE dbo.Fine (Id INT NOT NULL);";

        protected override Task SeedAsync() => throw new InvalidOperationException("seed failed");
    }

    private sealed class SeededFixture : PrivatePoolFixture
    {
        protected override string Ddl => "CREATE TABLE dbo.Fine (Id INT NOT NULL);";

        public Task<int> SeededRowCountAsync() => ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Fine;");

        protected override Task SeedAsync() => ExecuteAsync("INSERT INTO dbo.Fine (Id) VALUES (1);");
    }

    private sealed class SucceedingDeploymentFixture : PrivatePoolFixture
    {
        protected override string Ddl => "CREATE TABLE dbo.Fine (Id INT NOT NULL);";
    }
}
