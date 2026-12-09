using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Support;

public sealed class BlankDatabasePool
{
    public const string NamePrefix = "SilentScanPool_";

    private const string DatabaseRow = "SELECT * FROM sys.databases WHERE database_id = DB_ID() FOR JSON PATH, INCLUDE_NULL_VALUES;";

    private const string InsideFingerprint = """
        SELECT CONCAT(
            (SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0), N'|',
            (SELECT COUNT(*) FROM sys.triggers WHERE parent_class = 0), N'|',
            (SELECT COUNT(*) FROM sys.schemas), N'|',
            (SELECT COUNT(*) FROM sys.database_principals), N'|',
            (SELECT COUNT(*) FROM sys.types WHERE is_user_defined = 1), N'|',
            (SELECT COUNT(*) FROM sys.xml_schema_collections), N'|',
            (SELECT COUNT(*) FROM sys.assemblies), N'|',
            (SELECT COUNT(*) FROM sys.partition_functions), N'|',
            (SELECT COUNT(*) FROM sys.partition_schemes), N'|',
            (SELECT COUNT(*) FROM sys.fulltext_catalogs), N'|',
            (SELECT COUNT(*) FROM sys.symmetric_keys), N'|',
            (SELECT COUNT(*) FROM sys.asymmetric_keys), N'|',
            (SELECT COUNT(*) FROM sys.column_master_keys), N'|',
            (SELECT COUNT(*) FROM sys.column_encryption_keys), N'|',
            (SELECT COUNT(*) FROM sys.database_scoped_credentials), N'|',
            (SELECT COUNT(*) FROM sys.plan_guides), N'|',
            (SELECT COUNT(*) FROM sys.fulltext_stoplists), N'|',
            (SELECT COUNT(*) FROM sys.registered_search_property_lists), N'|',
            (SELECT COUNT(*) FROM sys.services), N'|',
            (SELECT COUNT(*) FROM sys.service_contracts), N'|',
            (SELECT COUNT(*) FROM sys.service_message_types), N'|',
            (SELECT COUNT(*) FROM sys.certificates), N'|',
            (SELECT COUNT(*) FROM sys.extended_properties), N'|',
            (SELECT COUNT(*) FROM sys.database_permissions), N'|',
            (SELECT COUNT(*) FROM sys.database_role_members), N'|',
            (SELECT COUNT(*) FROM sys.change_tracking_databases WHERE database_id = DB_ID()), N'|',
            (SELECT COUNT(*) FROM sys.dm_database_encryption_keys WHERE database_id = DB_ID()), N'|',
            (SELECT CONCAT(desired_state, N':', actual_state) FROM sys.database_query_store_options), N'|',
            (SELECT file_id, type, name, data_space_id FROM sys.database_files ORDER BY file_id FOR JSON PATH), N'|',
            (SELECT data_space_id, type, name, is_default, is_read_only FROM sys.filegroups ORDER BY data_space_id FOR JSON PATH), N'|',
            (SELECT configuration_id, CONVERT(nvarchar(100), value) AS value, CONVERT(nvarchar(100), value_for_secondary) AS value_for_secondary FROM sys.database_scoped_configurations ORDER BY configuration_id FOR JSON PATH, INCLUDE_NULL_VALUES));
        """;

    private const string DropUserObjects = """
        SET NOCOUNT ON;
        SET LOCK_TIMEOUT 5000;
        DECLARE @pass int = 0, @found int = 1, @statement nvarchar(max);
        WHILE @pass < 8 AND @found > 0
        BEGIN
            DECLARE drops CURSOR LOCAL STATIC FOR
            SELECT d.statement FROM (
                SELECT 0 AS step, N'EXEC sys.sp_control_plan_guide N''DROP'', ' + QUOTENAME(name, '''') AS statement
                FROM sys.plan_guides
                UNION ALL
                SELECT 1 AS step, N'DROP TRIGGER ' + QUOTENAME(name) + N' ON DATABASE' AS statement
                FROM sys.triggers WHERE parent_class = 0 AND is_ms_shipped = 0
                UNION ALL
                SELECT 2, N'DROP SECURITY POLICY ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name)
                FROM sys.security_policies
                UNION ALL
                SELECT 3, N'ALTER TABLE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N' SET (SYSTEM_VERSIONING = OFF)'
                FROM sys.tables WHERE temporal_type = 2
                UNION ALL
                SELECT 4, N'ALTER TABLE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(name)
                FROM sys.foreign_keys
                UNION ALL
                SELECT 5, N'DROP FULLTEXT INDEX ON ' + QUOTENAME(OBJECT_SCHEMA_NAME(object_id)) + N'.' + QUOTENAME(OBJECT_NAME(object_id))
                FROM sys.fulltext_indexes
                UNION ALL
                SELECT 6, N'DROP ' + CASE
                        WHEN type = 'V' THEN N'VIEW '
                        WHEN type IN ('P', 'PC') THEN N'PROCEDURE '
                        WHEN type IN ('FN', 'IF', 'TF', 'FS', 'FT') THEN N'FUNCTION '
                        WHEN type = 'AF' THEN N'AGGREGATE '
                        WHEN type = 'SN' THEN N'SYNONYM '
                        WHEN type = 'SO' THEN N'SEQUENCE '
                        ELSE N'TABLE '
                    END + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name)
                FROM sys.objects
                WHERE is_ms_shipped = 0 AND parent_object_id = 0 AND type IN ('V', 'P', 'PC', 'FN', 'IF', 'TF', 'FS', 'FT', 'AF', 'SN', 'SO', 'U')
                UNION ALL
                SELECT 7, N'DROP TYPE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name)
                FROM sys.types WHERE is_user_defined = 1
                UNION ALL
                SELECT 8, N'DROP XML SCHEMA COLLECTION ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name)
                FROM sys.xml_schema_collections WHERE schema_id <> SCHEMA_ID(N'sys')
                UNION ALL
                SELECT 9, N'DROP PARTITION SCHEME ' + QUOTENAME(name) FROM sys.partition_schemes
                UNION ALL
                SELECT 10, N'DROP PARTITION FUNCTION ' + QUOTENAME(name) FROM sys.partition_functions
                UNION ALL
                SELECT 11, N'DROP FULLTEXT CATALOG ' + QUOTENAME(name) FROM sys.fulltext_catalogs
                UNION ALL
                SELECT 12, N'DROP ASSEMBLY ' + QUOTENAME(name) FROM sys.assemblies WHERE is_user_defined = 1
                UNION ALL
                SELECT 13, N'DROP SCHEMA ' + QUOTENAME(name) FROM sys.schemas WHERE schema_id BETWEEN 5 AND 16383
                UNION ALL
                SELECT 14, N'ALTER ROLE ' + QUOTENAME(USER_NAME(role_principal_id)) + N' DROP MEMBER ' + QUOTENAME(USER_NAME(member_principal_id))
                FROM sys.database_role_members WHERE member_principal_id > 4
                UNION ALL
                SELECT 15, N'DROP USER ' + QUOTENAME(name) FROM sys.database_principals WHERE type IN ('S', 'U') AND principal_id > 4
                UNION ALL
                SELECT 16, N'DROP ROLE ' + QUOTENAME(name) FROM sys.database_principals WHERE type = 'R' AND is_fixed_role = 0 AND principal_id > 4
            ) AS d
            ORDER BY d.step;
            OPEN drops;
            SET @found = @@CURSOR_ROWS;
            FETCH NEXT FROM drops INTO @statement;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                BEGIN TRY
                    EXEC sys.sp_executesql @statement;
                END TRY
                BEGIN CATCH
                    IF XACT_STATE() <> 0 ROLLBACK;
                END CATCH;
                FETCH NEXT FROM drops INTO @statement;
            END
            CLOSE drops;
            DEALLOCATE drops;
            SET @pass += 1;
        END
        """;

    private const string RestoreScopedConfigurations = """
        IF EXISTS (SELECT 1 FROM sys.database_scoped_configurations WHERE name = N'LEGACY_CARDINALITY_ESTIMATION' AND LOWER(CAST(value AS NVARCHAR(60))) IN (N'1', N'on'))
            ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = OFF;
        IF EXISTS (SELECT 1 FROM sys.database_scoped_configurations WHERE name = N'QUERY_OPTIMIZER_HOTFIXES' AND LOWER(CAST(value AS NVARCHAR(60))) IN (N'1', N'on'))
            ALTER DATABASE SCOPED CONFIGURATION SET QUERY_OPTIMIZER_HOTFIXES = OFF;
        """;

    private static readonly SemaphoreSlim SweepGate = new(1, 1);

    private static readonly string[] VolatileDatabaseColumns = ["log_reuse_wait", "log_reuse_wait_desc"];

    private readonly ConcurrentDictionary<(string Server, string? Collation, int? CompatibilityLevel), ConcurrentBag<PooledBlank>> _idle = new();

    private readonly ConcurrentDictionary<string, PooledBlank> _rented = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, Lazy<Task>> _sweeps = new(StringComparer.Ordinal);

    private readonly bool _memoryOptimized;

    public BlankDatabasePool(bool memoryOptimized = false) => _memoryOptimized = memoryOptimized;

    public static BlankDatabasePool Shared { get; } = DroppedOnExit(new BlankDatabasePool());

    public static BlankDatabasePool MemoryOptimized { get; } = DroppedOnExit(new BlankDatabasePool(memoryOptimized: true));

    private static BlankDatabasePool DroppedOnExit(BlankDatabasePool pool)
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => pool.DropIdleAsync().GetAwaiter().GetResult();
        return pool;
    }

    public int IdleCount => _idle.Values.Sum(bag => bag.Count);

    public bool IsRented(string databaseName) => _rented.ContainsKey(databaseName);

    public int RentedCount => _rented.Count;

    public async Task<string> RentAsync(SqlServerOptions options, string? collation, int? compatibilityLevel, CancellationToken cancellationToken = default)
    {
        await _sweeps.GetOrAdd(options.BuildConnectionString(database: null), _ => new Lazy<Task>(() => SweepOrphansAsync(options))).Value;
        var key = (options.BuildConnectionString(database: null), collation, compatibilityLevel);
        var blank = _idle.TryGetValue(key, out var bag) && bag.TryTake(out var idle)
            ? idle
            : await CreateAsync(options, collation, compatibilityLevel, cancellationToken);
        _rented[blank.Name] = blank;
        return blank.Name;
    }

    public async Task ReturnAsync(string databaseName)
    {
        if (!_rented.TryRemove(databaseName, out var blank))
        {
            throw new InvalidOperationException($"'{databaseName}' was not rented from this pool.");
        }

        if (await TryCleanAsync(blank))
        {
            _idle.GetOrAdd((blank.Options.BuildConnectionString(database: null), blank.Collation, blank.CompatibilityLevel), _ => []).Add(blank);
            return;
        }

        await DropAsync(blank.Options, blank.Name, CancellationToken.None);
    }

    public async Task DropIdleAsync()
    {
        foreach (var bag in _idle.Values)
        {
            while (bag.TryTake(out var blank))
            {
                await DropAsync(blank.Options, blank.Name, CancellationToken.None);
            }
        }
    }

    private async Task<PooledBlank> CreateAsync(SqlServerOptions options, string? collation, int? compatibilityLevel, CancellationToken cancellationToken)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"{NamePrefix}{Environment.ProcessId}_{Guid.NewGuid():N}");
        var provisioner = new DatabaseProvisioner(options);
        await provisioner.CreateFreshAsync(name, collation, cancellationToken);
        try
        {
            if (compatibilityLevel is { } level)
            {
                await provisioner.SetCompatibilityLevelAsync(name, level, cancellationToken);
            }

            if (_memoryOptimized)
            {
                await provisioner.AddMemoryOptimizedFilegroupAsync(name, cancellationToken);
                await using var elevating = await OpenAsync(options, null, cancellationToken);
                await ExecuteAsync(elevating, $"ALTER DATABASE [{name}] SET MEMORY_OPTIMIZED_ELEVATE_TO_SNAPSHOT = ON;", cancellationToken);
            }

            await using var master = await OpenAsync(options, null, cancellationToken);
            return new PooledBlank(options, name, collation, compatibilityLevel, await ReadFingerprintAsync(options, name, cancellationToken), await ReadOptionsAsync(master, name, cancellationToken));
        }
        catch
        {
            await DropAsync(options, name, CancellationToken.None);
            throw;
        }
    }

    private static async Task<bool> TryCleanAsync(PooledBlank blank)
    {
        await using (var master = await OpenAsync(blank.Options, null, CancellationToken.None))
        await using (var command = new SqlCommand("SELECT CONCAT(state_desc, N' ', user_access_desc) FROM sys.databases WHERE name = @name;", master))
        {
            command.Parameters.AddWithValue("@name", blank.Name);
            if (await command.ExecuteScalarAsync() is not "ONLINE MULTI_USER")
            {
                return false;
            }
        }

        await using (var connection = await OpenAsync(blank.Options, blank.Name, CancellationToken.None))
        {
            await ExecuteAsync(connection, DropUserObjects, CancellationToken.None);
            await ExecuteAsync(connection, RestoreScopedConfigurations, CancellationToken.None);
        }

        await using (var master = await OpenAsync(blank.Options, null, CancellationToken.None))
        {
            await RestoreOptionsAsync(master, blank.Name, blank.OriginalOptions);
        }

        return string.Equals(await ReadFingerprintAsync(blank.Options, blank.Name, CancellationToken.None), blank.Fingerprint, StringComparison.Ordinal);
    }

    private const string RestorableOptions = """
        SELECT compatibility_level, is_parameterization_forced, is_auto_create_stats_on, is_auto_create_stats_incremental_on,
               is_auto_update_stats_on, is_auto_update_stats_async_on, is_query_store_on
        FROM sys.databases WHERE name = @name;
        """;

    private static async Task<DatabaseOptions> ReadOptionsAsync(SqlConnection master, string name, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(RestorableOptions, master);
        command.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 128).Value = name;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new DatabaseOptions(
            reader.GetByte(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetBoolean(4), reader.GetBoolean(5), reader.GetBoolean(6));
    }

    private static async Task RestoreOptionsAsync(SqlConnection master, string name, DatabaseOptions original)
    {
        var current = await ReadOptionsAsync(master, name, CancellationToken.None);
        var database = $"[{name}]";
        static string OnOff(bool on) => on ? "ON" : "OFF";
        var statements = new List<string>();
        if (current.CompatibilityLevel != original.CompatibilityLevel)
        {
            statements.Add($"ALTER DATABASE {database} SET COMPATIBILITY_LEVEL = {original.CompatibilityLevel.ToString(CultureInfo.InvariantCulture)};");
        }

        if (current.ParameterizationForced != original.ParameterizationForced)
        {
            statements.Add($"ALTER DATABASE {database} SET PARAMETERIZATION {(original.ParameterizationForced ? "FORCED" : "SIMPLE")};");
        }

        if (current.AutoCreateStatistics != original.AutoCreateStatistics || current.AutoCreateStatisticsIncremental != original.AutoCreateStatisticsIncremental)
        {
            statements.Add($"ALTER DATABASE {database} SET AUTO_CREATE_STATISTICS {OnOff(original.AutoCreateStatistics)}{(original.AutoCreateStatistics ? $" (INCREMENTAL = {OnOff(original.AutoCreateStatisticsIncremental)})" : string.Empty)};");
        }

        if (current.AutoUpdateStatistics != original.AutoUpdateStatistics)
        {
            statements.Add($"ALTER DATABASE {database} SET AUTO_UPDATE_STATISTICS {OnOff(original.AutoUpdateStatistics)};");
        }

        if (current.AutoUpdateStatisticsAsync != original.AutoUpdateStatisticsAsync)
        {
            statements.Add($"ALTER DATABASE {database} SET AUTO_UPDATE_STATISTICS_ASYNC {OnOff(original.AutoUpdateStatisticsAsync)};");
        }

        if (current.QueryStore && !original.QueryStore)
        {
            statements.Add($"ALTER DATABASE {database} SET QUERY_STORE CLEAR ALL; ALTER DATABASE {database} SET QUERY_STORE = OFF;");
        }

        if (statements.Count > 0)
        {
            await ExecuteAsync(master, string.Join('\n', statements), CancellationToken.None);
        }
    }

    private static async Task<string> ReadFingerprintAsync(SqlServerOptions options, string name, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(options, name, cancellationToken);
        string row;
        await using (var command = new SqlCommand(DatabaseRow, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            var json = new System.Text.StringBuilder();
            while (await reader.ReadAsync(cancellationToken))
            {
                json.Append(reader.GetString(0));
            }

            var database = JsonNode.Parse(json.ToString())!.AsArray().Single()!.AsObject();
            foreach (var column in VolatileDatabaseColumns)
            {
                database.Remove(column);
            }

            row = database.ToJsonString();
        }

        await using var inside = new SqlCommand(InsideFingerprint, connection);
        return row + "\n" + (string)(await inside.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task SweepOrphansAsync(SqlServerOptions options)
    {
        await SweepGate.WaitAsync();
        try
        {
            await DropOrphansAsync(options);
        }
        finally
        {
            SweepGate.Release();
        }
    }

    private static async Task DropOrphansAsync(SqlServerOptions options)
    {
        var cancellationToken = CancellationToken.None;
        var orphans = new List<string>();
        await using (var master = await OpenAsync(options, null, cancellationToken))
        await using (var command = new SqlCommand("SELECT name FROM sys.databases WHERE name LIKE @prefix;", master))
        {
            command.Parameters.AddWithValue("@prefix", NamePrefix.Replace("_", "[_]", StringComparison.Ordinal) + "%");
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetString(0);
                var owner = name[NamePrefix.Length..].Split('_')[0];
                if (int.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && !IsRunning(pid))
                {
                    orphans.Add(name);
                }
            }
        }

        foreach (var orphan in orphans)
        {
            await DropAsync(options, orphan, cancellationToken);
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static Task DropAsync(SqlServerOptions options, string name, CancellationToken cancellationToken) =>
        new DatabaseProvisioner(options).DropIfExistsAsync(name, cancellationToken);

    private static async Task<SqlConnection> OpenAsync(SqlServerOptions options, string? database, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(options.BuildConnectionString(database));
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record PooledBlank(SqlServerOptions Options, string Name, string? Collation, int? CompatibilityLevel, string Fingerprint, DatabaseOptions OriginalOptions);

    private sealed record DatabaseOptions(
        byte CompatibilityLevel,
        bool ParameterizationForced,
        bool AutoCreateStatistics,
        bool AutoCreateStatisticsIncremental,
        bool AutoUpdateStatistics,
        bool AutoUpdateStatisticsAsync,
        bool QueryStore);
}
