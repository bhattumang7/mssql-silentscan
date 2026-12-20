using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class NullStyleConvertGridOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDocker;

    private static readonly (string Sql, SqlType Type)[] Sources =
    [
        ("int", new(SqlTypeCategory.Int)),
        ("bigint", new(SqlTypeCategory.BigInt)),
        ("decimal(10,2)", new(SqlTypeCategory.Decimal, Precision: 10, Scale: 2)),
        ("money", new(SqlTypeCategory.Money)),
        ("float", new(SqlTypeCategory.Float)),
        ("real", new(SqlTypeCategory.Real)),
        ("bit", new(SqlTypeCategory.Bit)),
        ("char(10)", new(SqlTypeCategory.Char, Length: 10)),
        ("varchar(10)", new(SqlTypeCategory.VarChar, Length: 10)),
        ("nchar(10)", new(SqlTypeCategory.NChar, Length: 10)),
        ("nvarchar(10)", new(SqlTypeCategory.NVarChar, Length: 10)),
        ("varchar(max)", new(SqlTypeCategory.VarChar, IsMax: true)),
        ("nvarchar(max)", new(SqlTypeCategory.NVarChar, IsMax: true)),
        ("binary(10)", new(SqlTypeCategory.Binary, Length: 10)),
        ("varbinary(10)", new(SqlTypeCategory.VarBinary, Length: 10)),
        ("varbinary(max)", new(SqlTypeCategory.VarBinary, IsMax: true)),
        ("date", new(SqlTypeCategory.Date)),
        ("time", new(SqlTypeCategory.Time)),
        ("time(3)", new(SqlTypeCategory.Time, Scale: 3)),
        ("datetime", new(SqlTypeCategory.DateTime)),
        ("smalldatetime", new(SqlTypeCategory.SmallDateTime)),
        ("datetime2", new(SqlTypeCategory.DateTime2)),
        ("datetime2(3)", new(SqlTypeCategory.DateTime2, Scale: 3)),
        ("datetimeoffset", new(SqlTypeCategory.DateTimeOffset)),
        ("uniqueidentifier", new(SqlTypeCategory.UniqueIdentifier)),
        ("timestamp", new(SqlTypeCategory.Timestamp)),
    ];

    private static readonly (string Sql, SqlType Type)[] Targets =
    [
        ("int", new(SqlTypeCategory.Int)),
        ("bigint", new(SqlTypeCategory.BigInt)),
        ("decimal(10,2)", new(SqlTypeCategory.Decimal, Precision: 10, Scale: 2)),
        ("money", new(SqlTypeCategory.Money)),
        ("float", new(SqlTypeCategory.Float)),
        ("real", new(SqlTypeCategory.Real)),
        ("bit", new(SqlTypeCategory.Bit)),
        ("char(10)", new(SqlTypeCategory.Char, Length: 10)),
        ("varchar(10)", new(SqlTypeCategory.VarChar, Length: 10)),
        ("nchar(10)", new(SqlTypeCategory.NChar, Length: 10)),
        ("nvarchar(10)", new(SqlTypeCategory.NVarChar, Length: 10)),
        ("varchar(max)", new(SqlTypeCategory.VarChar, IsMax: true)),
        ("nvarchar(max)", new(SqlTypeCategory.NVarChar, IsMax: true)),
        ("binary(10)", new(SqlTypeCategory.Binary, Length: 10)),
        ("varbinary(10)", new(SqlTypeCategory.VarBinary, Length: 10)),
        ("varbinary(max)", new(SqlTypeCategory.VarBinary, IsMax: true)),
        ("date", new(SqlTypeCategory.Date)),
        ("time", new(SqlTypeCategory.Time)),
        ("time(3)", new(SqlTypeCategory.Time, Scale: 3)),
        ("datetime", new(SqlTypeCategory.DateTime)),
        ("smalldatetime", new(SqlTypeCategory.SmallDateTime)),
        ("datetime2", new(SqlTypeCategory.DateTime2)),
        ("datetime2(3)", new(SqlTypeCategory.DateTime2, Scale: 3)),
        ("datetimeoffset", new(SqlTypeCategory.DateTimeOffset)),
        ("uniqueidentifier", new(SqlTypeCategory.UniqueIdentifier)),
        ("image", new(SqlTypeCategory.Image)),
    ];

    private static readonly Dictionary<string, string> Values = new(StringComparer.Ordinal)
    {
        ["int"] = "5", ["bigint"] = "5", ["decimal(10,2)"] = "5.5", ["money"] = "5.5", ["float"] = "5.5", ["real"] = "5.5", ["bit"] = "1",
        ["char(10)"] = "'5'", ["varchar(10)"] = "'5'", ["nchar(10)"] = "N'5'", ["nvarchar(10)"] = "N'5'", ["varchar(max)"] = "'5'", ["nvarchar(max)"] = "N'5'",
        ["binary(10)"] = "0x05", ["varbinary(10)"] = "0x05", ["varbinary(max)"] = "0x05",
        ["date"] = "'2020-01-02'", ["time"] = "'10:00:00'", ["time(3)"] = "'10:00:00.123'", ["datetime"] = "'2020-01-02 10:00'",
        ["smalldatetime"] = "'2020-01-02 10:00'", ["datetime2"] = "'2020-01-02 10:00'", ["datetime2(3)"] = "'2020-01-02 10:00:00.123'",
        ["datetimeoffset"] = "'2020-01-02 10:00 +01:00'", ["uniqueidentifier"] = "'6F9619FF-8B86-D011-B42D-00C04FC964FF'",
    };

    private readonly string _databaseName = $"{nameof(NullStyleConvertGridOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task NullStyleGate_NamesExactlyThePairsWhoseResultChangesAtTheBoundary()
    {
        var provisioner = new DatabaseProvisioner(Options);
        await provisioner.SetCompatibilityLevelAsync(_databaseName, 120);
        var legacy = await ObserveAllAsync();
        await provisioner.SetCompatibilityLevelAsync(_databaseName, 130);
        var boundary = await ObserveAllAsync();

        var disagreements = new List<string>();
        foreach (var (key, belowValue) in legacy)
        {
            if (belowValue is not { } below || boundary[key] is not { } above)
            {
                continue;
            }

            var engineGated = !below && above;
            var (source, target) = key;
            var toolGated = LevelSemantics.NullStyleGated(
                Sources.Single(s => s.Sql == source).Type,
                Targets.Single(t => t.Sql == target).Type);
            if (engineGated != toolGated)
            {
                disagreements.Add($"{source} -> {target}: engine {engineGated}, tool {toolGated}");
            }
        }

        Assert.True(disagreements.Count == 0, string.Join("; ", disagreements));
    }

    private async Task<Dictionary<(string, string), bool?>> ObserveAllAsync()
    {
        var result = new Dictionary<(string, string), bool?>();
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        foreach (var (source, _) in Sources)
        {
            foreach (var (target, _) in Targets)
            {
                var init = source == "timestamp"
                    ? "DECLARE @t TABLE (r ROWVERSION); INSERT @t DEFAULT VALUES; SELECT @x = r FROM @t;"
                    : $"SET @x = CAST({Values[source]} AS {source});";
                var text = $"DECLARE @s INT = NULL; DECLARE @x {source}; {init} SELECT CASE WHEN CONVERT({target}, @x, @s) IS NULL THEN 1 ELSE 0 END;";
                await using var command = new SqlCommand(text, connection);
                try
                {
                    result[(source, target)] = (int)(await command.ExecuteScalarAsync())! == 1;
                }
                catch (SqlException)
                {
                    result[(source, target)] = null;
                }
            }
        }

        return result;
    }
}
