using Microsoft.Data.SqlClient;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Support;

[Collection("ServerLevelConfiguration")]
public sealed class BlankDatabasePoolTests
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDocker;

    private const string ManyKindsOfObject = """
        EXEC(N'CREATE SCHEMA s');
        CREATE TYPE s.Code FROM INT;
        CREATE TYPE s.Rows AS TABLE (Id INT NOT NULL);
        CREATE SEQUENCE s.Seq AS INT START WITH 1;
        EXEC(N'CREATE TABLE s.Parent (Id INT NOT NULL PRIMARY KEY, C s.Code NULL)');
        CREATE TABLE dbo.Child (Id INT IDENTITY(1, 1) NOT NULL, ParentId INT NOT NULL REFERENCES s.Parent (Id));
        CREATE TABLE dbo.History (Id INT NOT NULL PRIMARY KEY, F DATETIME2 GENERATED ALWAYS AS ROW START NOT NULL, T DATETIME2 GENERATED ALWAYS AS ROW END NOT NULL, PERIOD FOR SYSTEM_TIME (F, T)) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.HistoryLog));
        EXEC(N'CREATE FUNCTION s.One() RETURNS INT WITH SCHEMABINDING AS BEGIN RETURN 1 END');
        EXEC(N'CREATE VIEW s.Inner1 WITH SCHEMABINDING AS SELECT s.One() AS V FROM s.Parent');
        EXEC(N'CREATE VIEW dbo.Outer1 WITH SCHEMABINDING AS SELECT V FROM s.Inner1');
        EXEC(N'CREATE PROCEDURE dbo.P AS SELECT Id FROM dbo.Child');
        EXEC(N'CREATE TRIGGER dbo.ChildInsert ON dbo.Child AFTER INSERT AS RETURN');
        EXEC(N'CREATE TRIGGER BlockDrops ON DATABASE FOR DROP_TABLE AS ROLLBACK');
        CREATE SYNONYM dbo.Alias1 FOR dbo.Child;
        CREATE PARTITION FUNCTION Pf (INT) AS RANGE LEFT FOR VALUES (1);
        CREATE PARTITION SCHEME Ps AS PARTITION Pf ALL TO ([PRIMARY]);
        CREATE USER Reader WITHOUT LOGIN;
        CREATE ROLE Readers;
        ALTER ROLE Readers ADD MEMBER Reader;
        GRANT SELECT ON dbo.Child TO Readers;
        INSERT INTO s.Parent (Id) VALUES (1);
        SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0;
        """;

    [Fact]
    public async Task ReturnedDatabase_IsReusedForItsKeyWithEveryUserObjectGone()
    {
        var pool = new BlankDatabasePool();
        try
        {
            var first = await pool.RentAsync(Options, null, 130);
            Assert.True(await ScalarAsync(first, ManyKindsOfObject) > 0);
            await pool.ReturnAsync(first);

            var otherLevel = await pool.RentAsync(Options, null, 140);
            var second = await pool.RentAsync(Options, null, 130);

            Assert.Equal(first, second);
            Assert.NotEqual(first, otherLevel);
            Assert.Equal(0, await ScalarAsync(second, """
                SELECT (SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0)
                    + (SELECT COUNT(*) FROM sys.types WHERE is_user_defined = 1)
                    + (SELECT COUNT(*) FROM sys.triggers)
                    + (SELECT COUNT(*) FROM sys.partition_functions)
                    + (SELECT COUNT(*) FROM sys.schemas WHERE schema_id BETWEEN 5 AND 16383)
                    + (SELECT COUNT(*) FROM sys.database_principals WHERE principal_id > 4 AND is_fixed_role = 0);
                """));

            await pool.ReturnAsync(second);
            await pool.ReturnAsync(otherLevel);
        }
        finally
        {
            await pool.DropIdleAsync();
        }
    }

    [Theory]
    [InlineData("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 150;", "compatibility_level", 130)]
    [InlineData("ALTER DATABASE CURRENT SET PARAMETERIZATION FORCED;", "is_parameterization_forced", 0)]
    [InlineData("ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;", "is_auto_create_stats_on", 1)]
    [InlineData("ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS ON (INCREMENTAL = ON);", "is_auto_create_stats_incremental_on", 0)]
    [InlineData("ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;", "is_auto_update_stats_on", 1)]
    [InlineData("ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS_ASYNC ON;", "is_auto_update_stats_async_on", 0)]
    [InlineData("ALTER DATABASE CURRENT SET QUERY_STORE = ON; ALTER DATABASE CURRENT SET QUERY_STORE (OPERATION_MODE = READ_WRITE);", "is_query_store_on", 0)]
    public async Task OptionATestChanged_IsPutBackAndTheDatabaseReused(string change, string column, int original)
    {
        var pool = new BlankDatabasePool();
        try
        {
            var changed = await pool.RentAsync(Options, null, 130);
            Assert.Equal(original, await ScalarAsync(changed, $"SELECT CAST({column} AS INT) FROM sys.databases WHERE database_id = DB_ID();"));
            await ScalarAsync(changed, change + " SELECT 0;");
            Assert.NotEqual(original, await ScalarAsync(changed, $"SELECT CAST({column} AS INT) FROM sys.databases WHERE database_id = DB_ID();"));
            await pool.ReturnAsync(changed);

            var reused = await pool.RentAsync(Options, null, 130);

            Assert.Equal(changed, reused);
            Assert.Equal(original, await ScalarAsync(reused, $"SELECT CAST({column} AS INT) FROM sys.databases WHERE database_id = DB_ID();"));

            await pool.ReturnAsync(reused);
        }
        finally
        {
            await pool.DropIdleAsync();
        }
    }

    [Theory]
    [InlineData("ALTER DATABASE CURRENT SET TRUSTWORTHY ON;")]
    [InlineData("ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 2;")]
    [InlineData("EXEC sys.sp_addextendedproperty @name = N'Left', @value = N'behind';")]
    public async Task ChangeTheCleanupCannotUndo_DropsTheDatabaseInsteadOfReusingIt(string change)
    {
        var pool = new BlankDatabasePool();
        try
        {
            var changed = await pool.RentAsync(Options, null, 160);
            await ScalarAsync(changed, change + " SELECT 0;");
            await pool.ReturnAsync(changed);

            var untouched = await pool.RentAsync(Options, null, 160);
            await pool.ReturnAsync(untouched);
            var reused = await pool.RentAsync(Options, null, 160);

            Assert.False(await ExistsAsync(changed));
            Assert.NotEqual(changed, untouched);
            Assert.Equal(untouched, reused);

            await pool.ReturnAsync(reused);
        }
        finally
        {
            await pool.DropIdleAsync();
        }
    }

    [Fact]
    public async Task FirstRent_DropsPoolDatabasesLeftByAProcessThatIsGone()
    {
        var orphan = $"{BlankDatabasePool.NamePrefix}{int.MaxValue}_{Guid.NewGuid():N}";
        var live = $"{BlankDatabasePool.NamePrefix}{Environment.ProcessId}_{Guid.NewGuid():N}";
        var provisioner = new DatabaseProvisioner(Options);
        await provisioner.CreateFreshAsync(orphan);
        await provisioner.CreateFreshAsync(live);
        var pool = new BlankDatabasePool();
        try
        {
            await pool.ReturnAsync(await pool.RentAsync(Options, null, 160));

            Assert.False(await ExistsAsync(orphan));
            Assert.True(await ExistsAsync(live));
        }
        finally
        {
            await pool.DropIdleAsync();
            await provisioner.DropIfExistsAsync(orphan);
            await provisioner.DropIfExistsAsync(live);
        }
    }

    [Fact]
    public async Task DropIfExists_RemovesADatabaseAKilledRunLeftRestoring()
    {
        var name = $"SilentScanRestoring_{Guid.NewGuid():N}";
        var provisioner = new DatabaseProvisioner(Options);
        await provisioner.CreateFreshAsync(name);
        await ScalarAsync("master", $"""
            BACKUP DATABASE [{name}] TO DISK = N'SilentScanRestoring.bak' WITH INIT;
            RESTORE DATABASE [{name}] FROM DISK = N'SilentScanRestoring.bak' WITH NORECOVERY, REPLACE;
            SELECT 0;
            """);

        await provisioner.DropIfExistsAsync(name);

        Assert.False(await ExistsAsync(name));
    }

    private static async Task<bool> ExistsAsync(string database) =>
        await ScalarAsync("master", $"SELECT COUNT(*) FROM sys.databases WHERE name = N'{database}';") == 1;

    private static async Task<int> ScalarAsync(string database, string sql)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(database));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }
}
