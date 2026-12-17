using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class LevelSemanticsEngineFactOracleTests : IAsyncLifetime
{
    private const int Legacy = 120;

    private const int Boundary = 130;

    private const string Null = "<null>";

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDocker;

    private readonly string _databaseName = $"{nameof(LevelSemanticsEngineFactOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    public static TheoryData<string, string, string, string> Observations => new()
    {
        { FindingRuleIds.ConvertNullStyleRuleId, "CONVERT(NVARCHAR(20), CONVERT(INT, '5', NULL))", "5", Null },
        { FindingRuleIds.ConvertNullStyleRuleId, "CONVERT(NVARCHAR(20), TRY_CONVERT(INT, '5', NULL))", "5", Null },
        { FindingRuleIds.ConvertNullStyleRuleId, "CONVERT(NVARCHAR(20), CONVERT(DATE, CAST('2020-01-02' AS DATETIME), NULL), 23)", "2020-01-02", Null },
        { FindingRuleIds.ConvertNullStyleRuleId, "CONVERT(NVARCHAR(20), CONVERT(VARCHAR(10), 5, NULL))", Null, Null },
        { FindingRuleIds.ConvertNullStyleRuleId, "CONVERT(NVARCHAR(20), CONVERT(DATE, '2020-01-02', NULL), 23)", Null, Null },
        { FindingRuleIds.ConvertNullStyleRuleId, "CONVERT(NVARCHAR(20), CONVERT(INT, '5', 1))", "5", "5" },
        { FindingRuleIds.ConvertNullStyleRuleId, "CONVERT(NVARCHAR(20), CONVERT(INT, CAST('5' AS VARCHAR(MAX)), NULL))", Null, Null },
        { FindingRuleIds.ConvertNullStyleRuleId, "CONVERT(NVARCHAR(20), CONVERT(DECIMAL(10, 2), CAST(N'5' AS NVARCHAR(MAX)), NULL))", Null, Null },
        { FindingRuleIds.ConvertNullStyleRuleId, "CONVERT(NVARCHAR(20), CONVERT(INT, CAST(0x05 AS VARBINARY(MAX)), NULL))", Null, Null },
        { FindingRuleIds.DatetimeSubsecondPartRuleId, "CONVERT(NVARCHAR(20), DATEPART(millisecond, CAST('2020-01-01T00:00:00.007' AS DATETIME)))", "7", "6" },
        { FindingRuleIds.DatetimeSubsecondPartRuleId, "CONVERT(NVARCHAR(20), DATEPART(microsecond, CAST('2020-01-01T00:00:00.007' AS DATETIME)))", "7000", "6666" },
        { FindingRuleIds.DatetimeSubsecondPartRuleId, "CONVERT(NVARCHAR(20), DATEPART(nanosecond, CAST('2020-01-01T00:00:00.007' AS DATETIME)))", "7000000", "6666666" },
        { FindingRuleIds.DatetimeSubsecondPartRuleId, "CONVERT(NVARCHAR(20), DATEPART(millisecond, CAST('2020-01-01T00:00:00.003' AS DATETIME)))", "3", "3" },
        { FindingRuleIds.DatetimeSubsecondPartRuleId, "CONVERT(NVARCHAR(20), DATEPART(millisecond, CAST('2020-01-01T00:00:00.010' AS DATETIME)))", "10", "10" },
        { FindingRuleIds.DatetimeSubsecondPartRuleId, "CONVERT(NVARCHAR(20), DATEDIFF(millisecond, CAST('2020-01-01T00:00:00.003' AS DATETIME), CAST('2020-01-01T00:00:00.010' AS DATETIME)))", "6", "7" },
        { FindingRuleIds.DatetimeSubsecondPartRuleId, "CONVERT(NVARCHAR(20), DATEDIFF_BIG(microsecond, CAST('2020-01-01T00:00:00.003' AS DATETIME), CAST('2020-01-01T00:00:00.010' AS DATETIME)))", "6000", "6667" },
        { FindingRuleIds.DatetimeSubsecondPartRuleId, "CONVERT(NVARCHAR(20), DATEDIFF(millisecond, '2020-01-01T00:00:00.003', '2020-01-01T00:00:00.010'))", "7", "7" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(20), CAST(CAST('2020-01-01T11:59:59.997' AS DATETIME) AS INT))", "43830", "43829" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(20), CAST(CAST('2020-01-01T12:00:00.000' AS DATETIME) AS INT))", "43830", "43830" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(20), CAST(CAST('1899-12-31T12:00:00.000' AS DATETIME) AS INT))", "0", "-1" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "(SELECT CONVERT(NVARCHAR(40), CAST(d AS DECIMAL(18, 4))) FROM (SELECT CAST(v AS DATETIME) AS d FROM (VALUES ('2020-01-01T00:00:21.600')) AS x(v)) AS y)", "43829.0002", "43829.0003" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "(SELECT CONVERT(NVARCHAR(40), CAST(d AS DECIMAL(18, 2))) FROM (SELECT CAST(v AS DATETIME) AS d FROM (VALUES ('2020-01-01T00:00:21.600')) AS x(v)) AS y)", "43829.00", "43829.00" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST('23:59:59.9999999' AS TIME(7)) AS DATETIME2(0)), 121)", "1900-01-01 23:59:59", "1900-01-02 00:00:00" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST('23:59:59.9999999' AS TIME(7)) AS DATETIME), 121)", "1900-01-01 23:59:59.997", "1900-01-02 00:00:00.000" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST('23:59:59.9999999' AS TIME(7)) AS SMALLDATETIME), 121)", "1900-01-01 23:59:00.000", "1900-01-02 00:00:00.000" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST('23:59:59.9999999' AS TIME(7)) AS DATETIME2(7)), 121)", "1900-01-01 23:59:59.9999999", "1900-01-01 23:59:59.9999999" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST(0.0000001 AS FLOAT) AS DATETIME), 121)", "1900-01-01 00:00:00.007", "1900-01-01 00:00:00.010" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST(45000.1 AS DECIMAL(10, 1)) AS DATETIME), 121)", "2023-03-17 02:23:59.997", "2023-03-17 02:24:00.000" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST(45000.1 AS MONEY) AS DATETIME), 121)", "2023-03-17 02:23:59.997", "2023-03-17 02:24:00.000" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST(45000.1 AS SMALLMONEY) AS DATETIME), 121)", "2023-03-17 02:23:59.997", "2023-03-17 02:24:00.000" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST(45000.1 AS FLOAT) AS DATETIME), 121)", "2023-03-17 02:23:59.997", "2023-03-17 02:24:00.000" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST(0.5 AS FLOAT) AS DATETIME), 121)", "1900-01-01 12:00:00.000", "1900-01-01 12:00:00.000" },
        { FindingRuleIds.DatetimeConversionRoundingRuleId, "CONVERT(NVARCHAR(40), CAST(CAST(0.590625 AS DECIMAL(12, 6)) AS SMALLDATETIME), 121)", "1900-01-01 14:10:00.000", "1900-01-01 14:11:00.000" },
        { FindingRuleIds.FloatToDecimalDigitsRuleId, "CONVERT(NVARCHAR(60), CAST(CAST(0.1 AS FLOAT) AS DECIMAL(38, 20)))", "0.10000000000000000000", "0.10000000000000000555" },
        { FindingRuleIds.FloatToDecimalDigitsRuleId, "CONVERT(NVARCHAR(60), CAST(CAST(0.1 AS REAL) AS DECIMAL(38, 20)))", "0.10000000149011612000", "0.10000000149011611938" },
        { FindingRuleIds.FloatToDecimalDigitsRuleId, "CONVERT(NVARCHAR(60), CAST(CAST(0.1 AS FLOAT) AS DECIMAL(10, 2)))", "0.10", "0.10" },
        { FindingRuleIds.SmallmoneyProductSignRuleId, "CONVERT(NVARCHAR(30), CAST(0.0100 AS SMALLMONEY) * CAST(0.0099 AS SMALLMONEY), 2)", "-0.0001", "0.0001" },
        { FindingRuleIds.SmallmoneyProductSignRuleId, "CONVERT(NVARCHAR(30), CAST(0.0100 AS SMALLMONEY) * CAST(0.0099 AS MONEY), 2)", "0.0001", "0.0001" },
        { FindingRuleIds.BigintRoundLengthRuleId, "CONVERT(NVARCHAR(20), ROUND(CAST(5 AS BIGINT), -20))", "error 8115", "0" },
        { FindingRuleIds.BigintRoundLengthRuleId, "CONVERT(NVARCHAR(20), ROUND(CAST(5 AS BIGINT), -19))", "0", "0" },
        { FindingRuleIds.StringBitSignOrSpaceRuleId, "CONVERT(NVARCHAR(20), CAST('-1' AS BIT))", "error 245", "1" },
        { FindingRuleIds.StringBitSignOrSpaceRuleId, "CONVERT(NVARCHAR(20), CAST(' 1' AS BIT))", "error 245", "1" },
        { FindingRuleIds.StringBitSignOrSpaceRuleId, "CONVERT(NVARCHAR(20), CAST('-' AS BIT))", "error 245", "0" },
        { FindingRuleIds.StringBitSignOrSpaceRuleId, "CONVERT(NVARCHAR(20), CAST('true' AS BIT))", "1", "1" },
        { FindingRuleIds.StringBitSignOrSpaceRuleId, "CONVERT(NVARCHAR(20), CAST('1 ' AS BIT))", "1", "1" },
    };

    [Theory]
    [MemberData(nameof(Observations))]
    public async Task Expression_ReturnsTheObservedValueOnEachSideOfTheBoundary(string rule, string expression, string below, string atOrAbove)
    {
        Assert.False(string.IsNullOrEmpty(rule));
        var provisioner = new DatabaseProvisioner(Options);

        await provisioner.SetCompatibilityLevelAsync(_databaseName, Legacy);
        var legacyValue = await ObserveAsync(expression);
        await provisioner.SetCompatibilityLevelAsync(_databaseName, Boundary);
        var boundaryValue = await ObserveAsync(expression);

        Assert.Equal((below, atOrAbove), (legacyValue, boundaryValue));
    }

    private async Task<string> ObserveAsync(string expression)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT " + expression + ";", connection);
        try
        {
            var value = await command.ExecuteScalarAsync();
            return value is null or DBNull ? Null : (string)value;
        }
        catch (SqlException ex)
        {
            return $"error {ex.Number}";
        }
    }
}
