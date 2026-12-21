using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Verify;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class TableObjectKindsOracleTests
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    [Fact]
    public async Task Encode_ReproducesTheKindsOfEveryObjectTypeTheCatalogUses()
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(database: "master"));
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT DISTINCT type FROM sys.all_objects", connection);
        var seen = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                seen.Add(reader.GetString(0));
            }
        }

        Assert.NotEmpty(seen);
        var known = new Dictionary<string, ushort>
        {
            ["U"] = TableObjectKinds.UserTable,
            ["V"] = TableObjectKinds.View,
            ["IF"] = TableObjectKinds.InlineFunction,
            ["TF"] = TableObjectKinds.MultiStatementFunction,
            ["FT"] = TableObjectKinds.ClrFunction,
            ["IT"] = TableObjectKinds.InternalTable,
            ["S"] = TableObjectKinds.SystemTable,
            ["SQ"] = TableObjectKinds.ServiceQueue,
        };
        foreach (var type in seen.Select(t => t.Trim()).Where(known.ContainsKey))
        {
            Assert.Equal(known[type], TableObjectKinds.Encode(type));
        }

        Assert.Contains(seen, t => t.Trim() == "V");
        Assert.Contains(seen, t => t.Trim() == "IF");
    }
}
