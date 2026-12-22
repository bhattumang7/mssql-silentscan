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

    private static readonly string[] Statements =
    [
        "SELECT Id FROM dbo.t WHERE cv = 'a'",
        "SELECT Id FROM dbo.t WHERE cv <> 'a'",
        "SELECT Id FROM dbo.t WHERE ci = 5",
        "SELECT Id FROM dbo.t WHERE cn = N'a'",
        "SELECT Id FROM dbo.t WHERE cv = N'a'",
        "SELECT Id FROM dbo.t WHERE cv < 'a'",
        "SELECT Id FROM dbo.t WHERE cv >= 'a'",
        "SELECT Id FROM dbo.t WHERE cv BETWEEN 'a' AND 'b'",
        "SELECT Id FROM dbo.t WHERE rv = 'a'",
        "SELECT Id FROM dbo.t WHERE cv = 'a' AND Id = 1",
        "SELECT Id FROM dbo.t WHERE cv = NULL",
        "SELECT Id FROM dbo.t WHERE NULL <> cv",
        "SELECT Id FROM dbo.t WHERE cv = NULL AND cv = 'a'",
        "SELECT Id FROM dbo.t WHERE cv = NULL AND cv = @v",
        "SELECT Id FROM dbo.t WHERE cv = NULL OR Id = 1",
        "SELECT Id FROM dbo.t WHERE cv = 'a' OR Id = 1",
        "SELECT Id FROM dbo.t WHERE NOT (cv = 'a')",
        "SELECT Id FROM dbo.t WHERE cv = 'a' AND cv = @v",
        "SELECT Id FROM dbo.t WHERE cv = 'a' AND cv < 'b'",
        "SELECT Id FROM dbo.t WHERE cv = @v",
        "SELECT Id FROM dbo.t WHERE cv < @v",
        "SELECT Id FROM dbo.t WHERE cn = @v",
        "SELECT Id FROM dbo.t WHERE cv IN ('a')",
        "SELECT Id FROM dbo.t WHERE cv IN ('a', 'b')",
        "SELECT Id FROM dbo.t WHERE cv LIKE 'a%'",
        "SELECT Id FROM dbo.t WHERE cv = 'a' ORDER BY Id",
        "SELECT TOP 1 Id FROM dbo.t WHERE cv = 'a'",
        "SELECT Id FROM dbo.t WITH (NOLOCK) WHERE cv = 'a'",
        "DELETE dbo.t WHERE cv = 'a'",
        "SELECT Id FROM dbo.t WHERE Id = 1",
        "SELECT Id FROM dbo.t WHERE cv NOT LIKE 'a%'",
        "SELECT Id FROM dbo.t WHERE cv LIKE @v",
        "SELECT Id FROM dbo.t WHERE cv NOT LIKE @v",
        "SELECT Id FROM dbo.t WHERE cv LIKE @v ESCAPE '!'",
        "SELECT Id FROM dbo.t WHERE cn LIKE @v",
        "SELECT Id FROM dbo.t WHERE ci LIKE @v",
        "SELECT Id FROM dbo.t WHERE cv NOT IN ('a')",
        "SELECT Id FROM dbo.t WHERE cv NOT BETWEEN 'a' AND 'b'",
        "SELECT Id FROM dbo.t WHERE cv <> @v",
    ];

    [Fact]
    public async Task Scan_ReportsTheEngineErrorsOfBatchesMixingLiteralsAndVariables()
    {
        var batches = new List<string>();
        foreach (var first in Statements)
        {
            batches.Add(first);
            foreach (var second in Statements)
            {
                batches.Add(first + ";\n" + second);
            }
        }

        var random = new Random(4242);
        for (var count = 0; count < 600; count++)
        {
            batches.Add(string.Join(";\n", Enumerable.Range(0, 3 + count % 3).Select(_ => Statements[random.Next(Statements.Length)])));
        }

        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        var mismatches = new List<string>();
        var skipped = 0;
        foreach (var body in batches)
        {
            var query = "DECLARE @v nvarchar(20);\n" + body + ";";
            var engine = new List<int>();
            try
            {
                await using var command = new SqlCommand(query, connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (SqlException exception)
            {
                engine.AddRange(exception.Errors.Cast<SqlError>().Select(e => e.Number));
            }

            var (tool, unknown) = ToolErrors(query);
            if (unknown)
            {
                skipped++;
                continue;
            }

            if (!engine.SequenceEqual(tool))
            {
                mismatches.Add($"{body.Replace("SELECT Id FROM dbo.t WHERE ", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal)} => engine [{string.Join(",", engine)}], tool [{string.Join(",", tool)}]");
            }
        }

        Assert.True(mismatches.Count == 0 && skipped == 0, $"{mismatches.Count} of {batches.Count - skipped} ({skipped} not modelled): " + string.Join(System.Environment.NewLine, mismatches.Take(30)));
    }

    private static (List<int> Errors, bool Unknown) ToolErrors(string query)
    {
        var ddl = Keys + Table(EncryptedValueHex()).Replace("CREATE TABLE t", "CREATE TABLE dbo.t", StringComparison.Ordinal);
        var parsed = SqlScriptParser.ParseText("fixture.sql", ddl + "\nGO\n" + query);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        var extraction = TypedPredicateExtractor.Extract(parsed, catalog, LineageResolver.Resolve(catalog, [parsed]));
        var errors = extraction.TypedFindings.Where(f => f.EngineErrorNumber is not null).OrderBy(f => f.Line).ThenBy(f => f.ColumnPosition).Select(f => f.EngineErrorNumber!.Value).ToList();
        var unknown = extraction.TypedFindings.Any(f => f.UnknownReason == "encrypted-column-statement-not-modelled");
        return (errors, unknown);
    }
}
