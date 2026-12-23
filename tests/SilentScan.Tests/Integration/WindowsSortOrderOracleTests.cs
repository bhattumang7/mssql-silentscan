using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Verify;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class WindowsSortOrderOracleTests
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private static readonly string[] Values =
    [
        "", " ", "a", "A", "a ", "b", "B", "ab", "aB", "abc", "\u00e1", "\u00c1", "e", "\u00e9", "1", "2", "10", "a1",
        "a-b", "ab-", "-ab", "a'b", "a b", "co-op", "coop",
    ];

    [SortWeightsTheory]
    [InlineData("Latin1_General_CI_AS")]
    [InlineData("Latin1_General_100_CI_AS")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS")]
    public async Task StringOrderMatchesServer(string collation)
    {
        Assert.True(WindowsSortCompare.TryOptions(collation, out var options));
        var weights = ReadWeights(options.Version);
        var pairs = Values.SelectMany((left, index) => Values.Skip(index + 1).Select(right => (Left: left, Right: right))).ToList();

        var batch = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"DECLARE @t TABLE (i INT NOT NULL, a NVARCHAR(20) COLLATE {collation} NOT NULL, b NVARCHAR(20) COLLATE {collation} NOT NULL);");
        for (var i = 0; i < pairs.Count; i++)
        {
            batch.Append(
                CultureInfo.InvariantCulture,
                $"INSERT @t VALUES ({i}, N'{pairs[i].Left.Replace("'", "''", StringComparison.Ordinal)}', N'{pairs[i].Right.Replace("'", "''", StringComparison.Ordinal)}');");
        }

        batch.Append("SELECT i, CASE WHEN a < b THEN -1 WHEN a = b THEN 0 ELSE 1 END FROM @t ORDER BY i;");

        await using var connection = new SqlConnection(Options.BuildConnectionString(database: null));
        await connection.OpenAsync();
        await using var command = new SqlCommand(batch.ToString(), connection);
        await using var reader = await command.ExecuteReaderAsync();
        var mismatches = new List<string>();
        var read = 0;
        while (await reader.ReadAsync())
        {
            var (left, right) = pairs[reader.GetInt32(0)];
            var server = reader.GetInt32(1);
            read++;
            if (!WindowsSortCompare.TryCompare(weights, options, left, right, out var ours))
            {
                mismatches.Add($"'{left}' '{right}': server {server}, declined");
            }
            else if (ours != server)
            {
                mismatches.Add($"'{left}' '{right}': server {server}, ours {ours}");
            }
        }

        Assert.Equal(pairs.Count, read);
        Assert.True(mismatches.Count == 0, string.Join('\n', mismatches));
    }

    private static WindowsSortWeights ReadWeights(int version)
    {
        var directory = Environment.GetEnvironmentVariable(SortWeightsTheoryAttribute.Variable)!;
        var bytes = File.ReadAllBytes(Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"sortkeys{version}.bin")));
        var entries = new uint[WindowsSortWeights.CodeUnits];
        for (var i = 0; i < entries.Length; i++)
        {
            entries[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)));
        }

        return new WindowsSortWeights(entries);
    }
}

public sealed class SortWeightsTheoryAttribute : TheoryAttribute
{
    public const string Variable = "SILENTSCAN_SORT_WEIGHTS";

    public SortWeightsTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = "The vendor sort weights are not in the repository; set " + Variable + " to the folder that holds them.";
        }
    }
}
