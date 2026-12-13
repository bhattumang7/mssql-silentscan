using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace SilentScan.Verify.Deployment;

public sealed partial class DatabaseProvisioner
{
    private const int PinnedCompatibilityLevel = 160;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> CreationGates = new(StringComparer.Ordinal);

    private readonly SqlServerOptions _options;

    public DatabaseProvisioner(SqlServerOptions options)
    {
        _options = options;
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]{2,127}$")]
    private static partial Regex ValidCollationName();

    public const string CaseInsensitiveCatalogClause = " WITH CATALOG_COLLATION = SQL_Latin1_General_CP1_CI_AS";

    public async Task CreateFreshAsync(string databaseName, string? collationName = null, CancellationToken cancellationToken = default)
    {
        if (collationName is not null && !ValidCollationName().IsMatch(collationName.Replace(CaseInsensitiveCatalogClause, string.Empty, StringComparison.Ordinal)))
        {
            throw new ArgumentException($"'{collationName}' is not a safe SQL Server collation name.", nameof(collationName));
        }

        await using var connection = await OpenMasterConnectionAsync(databaseName, cancellationToken);

        var creationGate = CreationGates.GetOrAdd(_options.BuildConnectionString(database: null), static _ => new SemaphoreSlim(1, 1));
        await creationGate.WaitAsync(cancellationToken);
        try
        {
            await DropIfExistsCoreAsync(connection, databaseName, cancellationToken);
            var collateClause = collationName is null ? string.Empty : $" COLLATE {collationName}";
            await ExecuteAsync(connection, $"CREATE DATABASE [{databaseName}]{collateClause};", cancellationToken);
            try
            {
                var (currentLevel, queryStoreOn) = await ReadCreatedStateAsync(connection, databaseName, cancellationToken);
                if (currentLevel != PinnedCompatibilityLevel)
                {
                    await ExecuteAsync(connection, $"ALTER DATABASE [{databaseName}] SET COMPATIBILITY_LEVEL = {PinnedCompatibilityLevel};", cancellationToken);
                }

                if (queryStoreOn)
                {
                    await ExecuteAsync(connection, $"ALTER DATABASE [{databaseName}] SET QUERY_STORE = OFF;", cancellationToken);
                }
            }
            catch
            {
                await DropIfExistsCoreAsync(connection, databaseName, CancellationToken.None);
                throw;
            }
        }
        finally
        {
            creationGate.Release();
        }

        await ExecuteAsync(connection, $"EXEC [{databaseName}].sys.sp_addextendedproperty @name = N'{Oracle.HarnessDatabaseGuard.MarkerName}', @value = N'1';", cancellationToken);
    }

    private static async Task<(int CompatibilityLevel, bool QueryStoreOn)> ReadCreatedStateAsync(
        SqlConnection connection, string databaseName, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT compatibility_level, is_query_store_on FROM sys.databases WHERE name = @name;", connection);
        command.Parameters.AddWithValue("@name", databaseName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetByte(0), reader.GetBoolean(1));
    }

    public async Task SetCompatibilityLevelAsync(string databaseName, int compatibilityLevel, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMasterConnectionAsync(databaseName, cancellationToken);
        var (currentLevel, _) = await ReadCreatedStateAsync(connection, databaseName, cancellationToken);
        if (currentLevel == compatibilityLevel)
        {
            return;
        }

        await ExecuteAsync(connection, $"ALTER DATABASE [{databaseName}] SET COMPATIBILITY_LEVEL = {compatibilityLevel};", cancellationToken);
    }

    public async Task SetEstimatorAsync(string databaseName, bool legacyCardinalityEstimation, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMasterConnectionAsync(databaseName, cancellationToken);
        await ExecuteAsync(connection, $"USE [{databaseName}]; ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = {(legacyCardinalityEstimation ? "ON" : "OFF")};", cancellationToken);
    }

    public async Task SetParameterizationForcedAsync(string databaseName, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMasterConnectionAsync(databaseName, cancellationToken);
        await ExecuteAsync(connection, $"ALTER DATABASE [{databaseName}] SET PARAMETERIZATION FORCED;", cancellationToken);
    }

    public async Task AddMemoryOptimizedFilegroupAsync(string databaseName, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMasterConnectionAsync(databaseName, cancellationToken);

        await ExecuteAsync(connection, $"""
            DECLARE @dataDir NVARCHAR(260) = (
                SELECT LEFT(physical_name, LEN(physical_name) - CHARINDEX('/', REVERSE(physical_name)) + 1)
                FROM sys.master_files WHERE database_id = DB_ID(N'{databaseName}') AND file_id = 1);
            DECLARE @sql NVARCHAR(MAX) = N'
                ALTER DATABASE [{databaseName}] ADD FILEGROUP MemoryOptimizedFg CONTAINS MEMORY_OPTIMIZED_DATA;
                ALTER DATABASE [{databaseName}] ADD FILE (name=''MemoryOptimizedFile'', filename=''' + @dataDir + N'{databaseName}_mo'') TO FILEGROUP MemoryOptimizedFg;';
            EXEC sp_executesql @sql;
            """, cancellationToken);
    }

    public async Task DropIfExistsAsync(string databaseName, CancellationToken cancellationToken = default)
    {

        using var targetConnection = new SqlConnection(_options.BuildConnectionString(databaseName));
        SqlConnection.ClearPool(targetConnection);

        await using var connection = await OpenMasterConnectionAsync(databaseName, cancellationToken);

        await DropIfExistsCoreAsync(connection, databaseName, cancellationToken);
    }

    private async Task<SqlConnection> OpenMasterConnectionAsync(string databaseName, CancellationToken cancellationToken)
    {

        if (!SilentScan.Core.Common.SqlIdentifier.IsValidSimpleIdentifier(databaseName))
        {
            throw new ArgumentException($"'{databaseName}' is not a safe SQL identifier for a disposable database name.", nameof(databaseName));
        }

        var connection = new SqlConnection(_options.BuildConnectionString(database: null));
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static Task DropIfExistsCoreAsync(SqlConnection connection, string databaseName, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, $"""
            IF DB_ID(N'{databaseName}') IS NOT NULL
            BEGIN
                IF DATABASEPROPERTYEX(N'{databaseName}', 'Status') = N'ONLINE'
                    ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{databaseName}];
            END
            """, cancellationToken);

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
