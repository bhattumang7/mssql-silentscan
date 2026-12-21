using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Verify;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class CollationCodePageOracleTests
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    [Fact]
    public async Task CodePageOfCollation_AgreesWithTheEngineForEveryCollation()
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(database: null));
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT name, CONVERT(int, COLLATIONPROPERTY(name, 'CodePage')) FROM sys.fn_helpcollations()", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var mismatches = new List<string>();
        var checkedCount = 0;
        while (await reader.ReadAsync())
        {
            var name = reader.GetString(0);
            var codePage = reader.GetInt32(1);
            Assert.True(CollationWords.TryGet(name, out var word));
            checkedCount++;
            if (CollationClassification.CodePageOfCollation(word) != codePage)
            {
                mismatches.Add($"{name}: engine {codePage}, tool {CollationClassification.CodePageOfCollation(word)}");
            }
        }

        Assert.Equal(CollationWords.Count, checkedCount);
        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches.Take(30)));
    }
}
