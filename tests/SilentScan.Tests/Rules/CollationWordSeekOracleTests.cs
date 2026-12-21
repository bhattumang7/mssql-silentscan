using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictRangeSeekRuleId)]
public sealed class CollationWordSeekOracleTests : IAsyncLifetime
{
    private const int ColumnsPerTable = 900;

    private const int Utf8Bit = 0x10000;

    private const int BinaryOneWord = 0x10008;

    private const int BinaryTwoWord = 0x808;

    private const int BinaryTwoBit = 0x800;

    private const int KeepsOnlyVersionMask = 0xff0fff;

    private const int FullyInsensitiveFlags = 0xf000;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(CollationWordSeekOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task KeepsSeekWhenComparedUnder_AgreesWithTheEngineCollationWordForEveryPair()
    {
        var words = await ReadCollationWordsAsync();
        var mismatches = new List<string>();
        foreach (var column in words)
        {
            var columnCollation = new Collation(column.Name);
            foreach (var applied in words)
            {
                if (string.Equals(StripUtf8(column.Name), StripUtf8(applied.Name), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var expected = column.Word == DerivedWord(applied.Word);
                var columnType = ConversionType.From(new SqlType(SqlTypeCategory.NVarChar, Length: 20, Collation: columnCollation));
                var appliedType = ConversionType.From(new SqlType(SqlTypeCategory.NVarChar, Length: 20, Collation: new Collation(applied.Name)));
                var actual = ConversionModel.ThroughConvert(columnType!.Value, appliedType!.Value) is { Seek: ConvertSeek.Dynamic or ConvertSeek.Kept };
                if (expected != actual && mismatches.Count < 40)
                {
                    mismatches.Add($"{column.Name} vs {applied.Name}: engine {expected}, tool {actual}");
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    private static int DerivedWord(int applied) =>
        (applied & Utf8Bit) != 0 ? BinaryOneWord
        : (applied & BinaryTwoBit) != 0 ? BinaryTwoWord
        : (applied & KeepsOnlyVersionMask) | FullyInsensitiveFlags;

    private static string StripUtf8(string name) =>
        name.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;

    private async Task<List<(string Name, int Word)>> ReadCollationWordsAsync()
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        var names = new List<string>();
        await using (var list = new SqlCommand("SELECT name FROM sys.fn_helpcollations() ORDER BY name", connection))
        await using (var reader = await list.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                names.Add(reader.GetString(0));
            }
        }

        var result = new List<(string Name, int Word)>();
        for (var start = 0; start < names.Count; start += ColumnsPerTable)
        {
            var chunk = names.Skip(start).Take(ColumnsPerTable).ToList();
            var table = $"dbo.Words{start / ColumnsPerTable}";
            var ddl = new StringBuilder($"CREATE TABLE {table} (");
            for (var i = 0; i < chunk.Count; i++)
            {
                ddl.Append(CultureInfo.InvariantCulture, $"{(i == 0 ? string.Empty : ", ")}c{i} nchar(1) COLLATE {chunk[i]}");
            }

            ddl.Append(')');
            await using (var create = new SqlCommand(ddl.ToString(), connection))
            {
                await create.ExecuteNonQueryAsync();
            }

            await using var read = new SqlCommand(
                $"SELECT sc.name, sc.collationid FROM sys.syscolumns sc WHERE sc.id = OBJECT_ID('{table}')", connection);
            await using var reader = await read.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                result.Add((chunk[int.Parse(reader.GetString(0)[1..], CultureInfo.InvariantCulture)], reader.GetInt32(1)));
            }
        }

        return result;
    }
}
