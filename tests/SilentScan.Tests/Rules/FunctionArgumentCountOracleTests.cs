using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class FunctionArgumentCountOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(FunctionArgumentCountOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task FirstError_AgreesWithTheEngineForEveryArgumentCountOfAnInlineFunction()
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        var mismatches = new List<string>();
        for (var declared = 0; declared <= 3; declared++)
        {
            var parameters = string.Join(",", Enumerable.Range(0, declared).Select(index => $"@p{index} int"));
            await Run(connection, $"CREATE FUNCTION dbo.f{declared}({parameters}) RETURNS TABLE AS RETURN SELECT 1 x");
            for (var supplied = -1; supplied <= 4; supplied++)
            {
                var call = supplied < 0 ? $"dbo.f{declared}" : $"dbo.f{declared}({string.Join(",", Enumerable.Repeat("1", supplied))})";
                var engine = await Run(connection, $"SELECT * FROM {call}");
                var tool = FunctionArgumentCount.FirstError(declared, supplied < 0 ? null : supplied);
                if (engine != tool)
                {
                    mismatches.Add($"{call}: engine {engine}, tool {tool}");
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join("; ", mismatches));
    }

    private static async Task<int?> Run(SqlConnection connection, string text)
    {
        try
        {
            await using var command = new SqlCommand(text, connection);
            await command.ExecuteNonQueryAsync();
            return null;
        }
        catch (SqlException exception)
        {
            return exception.Number;
        }
    }
}
