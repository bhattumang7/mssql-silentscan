using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskFormatReturnsNullRuleId)]
public sealed class FormatStringValidityEngineAgreementTests
{
    private const string Atoms = "hHmsfFdyMtzKg\\%'\":. xDXNCREGcr015#/-STuUoO";

    private static readonly (string Type, string Value, SqlTypeCategory Category)[] Samples =
    [
        ("tinyint", "5", SqlTypeCategory.TinyInt),
        ("smallint", "5", SqlTypeCategory.SmallInt),
        ("int", "5", SqlTypeCategory.Int),
        ("bigint", "5", SqlTypeCategory.BigInt),
        ("decimal(10,2)", "5.5", SqlTypeCategory.Decimal),
        ("money", "5.5", SqlTypeCategory.Money),
        ("smallmoney", "5.5", SqlTypeCategory.SmallMoney),
        ("float", "5.5", SqlTypeCategory.Float),
        ("real", "5.5", SqlTypeCategory.Real),
        ("date", "'2024-03-05'", SqlTypeCategory.Date),
        ("datetime", "'2024-03-05T14:05:09'", SqlTypeCategory.DateTime),
        ("smalldatetime", "'2024-03-05T14:05:00'", SqlTypeCategory.SmallDateTime),
        ("datetime2(3)", "'2024-03-05T14:05:09.123'", SqlTypeCategory.DateTime2),
        ("datetimeoffset(3)", "'2024-03-05T14:05:09.123+05:30'", SqlTypeCategory.DateTimeOffset),
        ("time(3)", "'14:05:09.123'", SqlTypeCategory.Time),
    ];

    public static TheoryData<string, string, SqlTypeCategory> Types()
    {
        var data = new TheoryData<string, string, SqlTypeCategory>();
        foreach (var sample in Samples)
        {
            data.Add(sample.Type, sample.Value, sample.Category);
        }

        return data;
    }

    private static List<string> Corpus()
    {
        var formats = new SortedSet<string>(StringComparer.Ordinal) { string.Empty };
        foreach (var atom in Atoms)
        {
            formats.Add(atom.ToString());
            foreach (var repeat in new[] { 2, 3, 7, 8, 9 })
            {
                formats.Add(new string(atom, repeat));
            }

            foreach (var digits in new[] { "0", "2", "5", "12", "100", "001" })
            {
                formats.Add(atom + digits);
            }

            foreach (var other in Atoms)
            {
                formats.Add(string.Concat(atom, other));
                formats.Add(string.Concat(atom, other, atom));
            }
        }

        return [.. formats];
    }

    [Theory]
    [MemberData(nameof(Types))]
    public async Task ScannerModelMatchesTheEngineForEveryFormat(string type, string value, SqlTypeCategory category)
    {
        var corpus = Corpus();
        foreach (var options in new[] { SqlServerOptions.LocalDocker, SqlServerOptions.LocalDockerLatest })
        {
            var nullFormats = new HashSet<int>();
            await using var connection = new SqlConnection(options.BuildConnectionString("tempdb"));
            await connection.OpenAsync();
            for (var offset = 0; offset < corpus.Count; offset += 500)
            {
                var chunk = corpus.Skip(offset).Take(500).Select((format, index) => $"({offset + index}, N'{format.Replace("'", "''", StringComparison.Ordinal)}')");
                var sql = new StringBuilder()
                    .Append(CultureInfo.InvariantCulture, $"DECLARE @x {type} = {value}; SELECT k FROM (VALUES {string.Join(",", chunk)}) q(k, f) WHERE FORMAT(@x, f) IS NULL;")
                    .ToString();
                await using var command = new SqlCommand(sql, connection);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    nullFormats.Add(reader.GetInt32(0));
                }
            }

            var disagreements = corpus
                .Select((format, index) => (format, index))
                .Where(pair => FormatStringValidity.ReturnsNull(category, pair.format) != nullFormats.Contains(pair.index))
                .Select(pair => pair.format)
                .Take(20)
                .ToList();
            Assert.True(disagreements.Count == 0, $"{type} on {options.Host}: {string.Join(" | ", disagreements)}");
        }
    }
}
