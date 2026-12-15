using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossTemporalScaleNarrowingRuleId)]
public sealed class DateTimeToDateTime2ScaleByLevelOracleTests
{
    public static TheoryData<bool, int, int> Cases()
    {
        var data = new TheoryData<bool, int, int>();
        foreach (var latest in new[] { false, true })
        {
            var levels = latest ? new[] { 100, 120, 130, 140, 150, 160, 170 } : new[] { 100, 120, 130, 140, 150, 160 };
            foreach (var level in levels)
            {
                foreach (var scale in new[] { 2, 3, 4, 6, 7 })
                {
                    data.Add(latest, level, scale);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task DateTimeIntoDateTime2_IsReportedExactlyWhenTheEngineLosesTheValueAtThatLevel(bool latest, int level, int scale)
    {
        var options = latest ? SqlServerOptions.LocalDockerLatest : SqlServerOptions.LocalDocker;
        var database = await BlankDatabasePool.Shared.RentAsync(options, null, level);
        bool lost;
        try
        {
            await using var connection = new SqlConnection(options.BuildConnectionString(database));
            await connection.OpenAsync();
            await using var command = new SqlCommand(
                $"DECLARE @s DATETIME = '2024-01-01T00:00:00.003'; DECLARE @t DATETIME2({scale}) = @s; SELECT CASE WHEN CAST(@t AS DATETIME2(7)) = CAST(@s AS DATETIME2(7)) THEN 0 ELSE 1 END;",
                connection);
            lost = Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 1;
        }
        finally
        {
            await BlankDatabasePool.Shared.ReturnAsync(database);
        }

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            $"CREATE PROCEDURE dbo.P @s DATETIME AS BEGIN DECLARE @t DATETIME2({scale}) = @s; SELECT @t; END\nGO\n", options, level);

        Assert.Equal(lost, report.FindingsByRuleId.Values.SelectMany(g => g).OfType<WriteLossFinding>()
            .Any(f => f.Kind == WriteLossKind.TemporalScaleNarrowing));
    }
}
