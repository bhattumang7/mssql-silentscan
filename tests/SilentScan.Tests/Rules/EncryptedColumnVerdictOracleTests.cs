using System.Text;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class EncryptedColumnVerdictOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(EncryptedColumnVerdictOracleTests)}_{Guid.NewGuid():N}";

    private const string Keys = "CREATE COLUMN MASTER KEY cmk WITH (KEY_STORE_PROVIDER_NAME = 'MSSQL_CERTIFICATE_STORE', KEY_PATH = 'CurrentUser/My/0000000000000000000000000000000000000000'); ";

    private static string Table(string hex) =>
        $"CREATE COLUMN ENCRYPTION KEY cek WITH VALUES (COLUMN_MASTER_KEY = cmk, ALGORITHM = 'RSA_OAEP', ENCRYPTED_VALUE = 0x{hex}); " +
        "CREATE TABLE t (Id int PRIMARY KEY, " +
        $"cv varchar(20) COLLATE Latin1_General_BIN2 ENCRYPTED WITH ({Algorithm("DETERMINISTIC")}), " +
        $"ci int ENCRYPTED WITH ({Algorithm("DETERMINISTIC")}), " +
        $"cn nvarchar(20) COLLATE Latin1_General_BIN2 ENCRYPTED WITH ({Algorithm("DETERMINISTIC")}), " +
        $"rv varchar(20) COLLATE Latin1_General_BIN2 ENCRYPTED WITH ({Algorithm("RANDOMIZED")}));";

    private static string Algorithm(string kind) =>
        $"COLUMN_ENCRYPTION_KEY = cek, ENCRYPTION_TYPE = {kind}, ALGORITHM = 'AEAD_AES_256_CBC_HMAC_SHA_256'";

    private static string EncryptedValueHex()
    {
        var pathBytes = Encoding.Unicode.GetBytes("CurrentUser/My/0000000000000000000000000000000000000000");
        var value = new List<byte> { 1, (byte)pathBytes.Length, (byte)(pathBytes.Length >> 8), 0, 1 };
        value.AddRange(pathBytes);
        value.AddRange(Enumerable.Repeat((byte)0x11, 256));
        return Convert.ToHexString(value.ToArray());
    }

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        foreach (var statement in (Keys + Table(EncryptedValueHex())).Split("; ", StringSplitOptions.RemoveEmptyEntries))
        {
            await using var command = new SqlCommand(statement, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task Scan_ReportsTheEngineErrorForEveryColumnVariableAndOperatorCombination()
    {
        var columns = new[] { "cv", "ci", "cn", "rv" };
        var variables = new[] { "varchar(20)", "nvarchar(20)", "int", "bigint", "varchar(max)", "char(5)", "decimal(9,2)", "datetime" };
        var operators = new[] { "=", "<>", "<", "<=", ">", ">=", "LIKE" };
        var mismatches = new List<string>();
        var checkedCount = 0;
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        foreach (var column in columns)
        {
            foreach (var variable in variables)
            {
                foreach (var op in operators)
                {
                    var query = $"DECLARE @v {variable}; SELECT Id FROM dbo.t WHERE {column} {op} @v;";
                    var engine = 0;
                    try
                    {
                        await using var command = new SqlCommand(query, connection);
                        await command.ExecuteNonQueryAsync();
                    }
                    catch (SqlException exception)
                    {
                        engine = exception.Errors.Cast<SqlError>().Select(e => e.Number).FirstOrDefault();
                    }

                    var tool = ToolError(query);
                    checkedCount++;
                    if (engine != tool)
                    {
                        mismatches.Add($"{column} {op} @v {variable}: engine {engine}, tool {tool}");
                    }
                }
            }
        }

        Assert.True(mismatches.Count == 0, $"{mismatches.Count} of {checkedCount}: " + string.Join("; ", mismatches.Take(25)));
    }

    private static int ToolError(string query)
    {
        var ddl = Keys + Table(EncryptedValueHex()).Replace("CREATE TABLE t", "CREATE TABLE dbo.t", StringComparison.Ordinal);
        var parsed = SqlScriptParser.ParseText("fixture.sql", ddl + "\nGO\n" + query);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        var extraction = TypedPredicateExtractor.Extract(parsed, catalog, LineageResolver.Resolve(catalog, [parsed]));
        return extraction.TypedFindings.FirstOrDefault(f => f.EngineErrorNumber is not null)?.EngineErrorNumber ?? 0;
    }
}
