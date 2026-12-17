using System.Text;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

public abstract class DateAddUnchangedGridOracleTests : OracleTestFixture
{
    private static readonly string[] Parts = ["NANOSECOND", "MICROSECOND", "MILLISECOND", "SECOND"];

    private static readonly long[] Amounts =
    [
        1, 2, 5, 49, 50, 51, 99, 100, 101, 149, 150, 151, 249, 250, 251, 499, 500, 501, 999, 1000, 1001,
        4999, 5000, 5001, 29, 30, 31, 15, 45, 60, 29997, 29998, 29999, 30000, 30001, 30002, 30003, 5000000, 5000001, 50000, 500000, 50000000, 500000000,
    ];

    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    private static IEnumerable<(string SqlType, SqlType Type)> Types()
    {
        yield return ("SMALLDATETIME", new SqlType(SqlTypeCategory.SmallDateTime));
        yield return ("DATETIME", new SqlType(SqlTypeCategory.DateTime));
        for (var scale = 0; scale <= 7; scale++)
        {
            yield return ($"DATETIME2({scale})", new SqlType(SqlTypeCategory.DateTime2, Scale: scale));
            yield return ($"TIME({scale})", new SqlType(SqlTypeCategory.Time, Scale: scale));
            yield return ($"DATETIMEOFFSET({scale})", new SqlType(SqlTypeCategory.DateTimeOffset, Scale: scale));
        }
    }

    [Fact]
    public async Task LeavesTheValueUnchanged_AgreesWithTheEngineOnEveryTypePartAndSignedAmount()
    {
        var mismatches = new List<string>();
        foreach (var (sqlType, type) in Types())
        {
            var cases = new List<(string Part, long Amount)>();
            var sql = new StringBuilder($"DECLARE @v {sqlType} = CAST('2024-06-15 12:00:00' AS {sqlType});\n");
            foreach (var part in type.Category is SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime ? Parts[2..] : Parts)
            {
                foreach (var magnitude in Amounts)
                {
                    foreach (var amount in new[] { magnitude, -magnitude })
                    {
                        cases.Add((part, amount));
                        sql.Append(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"SELECT CASE WHEN DATEADD({part}, {amount}, @v) = @v THEN 1 ELSE 0 END;\n"));
                    }
                }
            }

            await using var connection = await OpenConnectionAsync();
            await using var command = new Microsoft.Data.SqlClient.SqlCommand(sql.ToString(), connection) { CommandTimeout = 120 };
            await using var reader = await command.ExecuteReaderAsync();
            foreach (var (part, amount) in cases)
            {
                Assert.True(await reader.ReadAsync());
                var engineUnchanged = reader.GetInt32(0) == 1;
                await reader.NextResultAsync();
                var predicted = DateAddArithmetic.LeavesTheValueUnchanged(part, amount, type);
                if (predicted != engineUnchanged)
                {
                    mismatches.Add($"{sqlType} {part} {amount}: scanner {predicted}, engine {engineUnchanged}");
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }
}

[Trait("Category", "Oracle")]
public sealed class DateAddUnchangedGridOnDefaultInstanceOracleTests : DateAddUnchangedGridOracleTests;

[Trait("Category", "Oracle")]
public sealed class DateAddUnchangedGridOnLatestInstanceOracleTests : DateAddUnchangedGridOracleTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
