using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using SilentScan.Verify;

namespace SilentScan.Tests.Support;

public sealed class ClrServerSettings
{
    public const string Collection = "CLR server settings";

    private static readonly SqlServerOptions[] Servers = [SqlServerOptions.LocalDocker, SqlServerOptions.LocalDockerLatest];

    private readonly byte[] _assembly;

    private readonly string _name;

    private readonly List<(SqlServerOptions Server, bool WasEnabled, bool AddedTrust)> _changed = [];

    public ClrServerSettings(string file)
    {
        _name = Path.GetFileNameWithoutExtension(file);
        _assembly = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "clr", file));
    }

    public string CreateAssembly => $"CREATE ASSEMBLY {_name} FROM 0x{Convert.ToHexString(_assembly)} WITH PERMISSION_SET = SAFE;";

    private string Hash => Convert.ToHexString(SHA512.HashData(_assembly));

    public async Task EnableAsync()
    {
        foreach (var server in Servers)
        {
            var enabled = await ScalarAsync(server, "SELECT CAST(value_in_use AS INT) FROM sys.configurations WHERE name = N'clr enabled';") == 1;
            var trusted = await ScalarAsync(server, $"SELECT COUNT(*) FROM sys.trusted_assemblies WHERE hash = 0x{Hash};") != 0;
            _changed.Add((server, enabled, !trusted));
            await ExecuteAsync(server, "EXEC sys.sp_configure N'clr enabled', 1; RECONFIGURE;");
            if (!trusted)
            {
                await ExecuteAsync(server, $"EXEC sys.sp_add_trusted_assembly @hash = 0x{Hash}, @description = N'{_name}';");
            }
        }
    }

    public async Task RestoreAsync()
    {
        foreach (var (server, wasEnabled, addedTrust) in _changed)
        {
            if (addedTrust)
            {
                await ExecuteAsync(server, $"EXEC sys.sp_drop_trusted_assembly @hash = 0x{Hash};");
            }

            if (!wasEnabled)
            {
                await ExecuteAsync(server, "EXEC sys.sp_configure N'clr enabled', 0; RECONFIGURE;");
            }
        }
    }

    private static async Task<int> ScalarAsync(SqlServerOptions server, string sql)
    {
        await using var connection = new SqlConnection(server.BuildConnectionString());
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(SqlServerOptions server, string sql)
    {
        await using var connection = new SqlConnection(server.BuildConnectionString());
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
