using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Predicates;

namespace SilentScan.Tests.Rules;

public sealed class KeyEqualityEngineFixture : ScannedDatabaseFixture
{
    protected override string Script => "CREATE TABLE dbo.Unused (Id INT NOT NULL);\nGO\n";
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.PartialCompositeForeignKeyJoinRuleId)]
public sealed class KeyEqualityPreservationEngineAgreementTests(KeyEqualityEngineFixture fixture) : IClassFixture<KeyEqualityEngineFixture>
{
    private sealed record TypeSpec(string Sql, SqlType Type);

    private static readonly int[] CompatibilityLevels = [110, 120, 130, 140, 150, 160, 170];

    private static readonly int[] RequiredLevels = [120, 130, 150, 160];

    private static readonly TypeSpec[] NumericTypes =
    [
        new("tinyint", new(SqlTypeCategory.TinyInt)),
        new("smallint", new(SqlTypeCategory.SmallInt)),
        new("int", new(SqlTypeCategory.Int)),
        new("bigint", new(SqlTypeCategory.BigInt)),
        new("decimal(38,20)", new(SqlTypeCategory.Decimal, Precision: 38, Scale: 20)),
        new("decimal(38,10)", new(SqlTypeCategory.Decimal, Precision: 38, Scale: 10)),
        new("decimal(38,0)", new(SqlTypeCategory.Decimal, Precision: 38, Scale: 0)),
        new("decimal(38,37)", new(SqlTypeCategory.Decimal, Precision: 38, Scale: 37)),
        new("decimal(28,10)", new(SqlTypeCategory.Decimal, Precision: 28, Scale: 10)),
        new("decimal(19,0)", new(SqlTypeCategory.Decimal, Precision: 19, Scale: 0)),
        new("decimal(18,4)", new(SqlTypeCategory.Decimal, Precision: 18, Scale: 4)),
        new("decimal(10,2)", new(SqlTypeCategory.Decimal, Precision: 10, Scale: 2)),
        new("decimal(9,0)", new(SqlTypeCategory.Decimal, Precision: 9, Scale: 0)),
        new("real", new(SqlTypeCategory.Real)),
        new("float", new(SqlTypeCategory.Float)),
        new("float(24)", new(SqlTypeCategory.Float, Precision: 24)),
    ];

    private static readonly TypeSpec[] TemporalTypes =
    [
        new("date", new(SqlTypeCategory.Date)),
        new("smalldatetime", new(SqlTypeCategory.SmallDateTime)),
        new("datetime", new(SqlTypeCategory.DateTime)),
        new("datetime2(0)", new(SqlTypeCategory.DateTime2, Scale: 0)),
        new("datetime2(3)", new(SqlTypeCategory.DateTime2, Scale: 3)),
        new("datetime2(7)", new(SqlTypeCategory.DateTime2, Scale: 7)),
        new("datetimeoffset(0)", new(SqlTypeCategory.DateTimeOffset, Scale: 0)),
        new("datetimeoffset(3)", new(SqlTypeCategory.DateTimeOffset, Scale: 3)),
        new("datetimeoffset(7)", new(SqlTypeCategory.DateTimeOffset, Scale: 7)),
    ];

    private static readonly TypeSpec[] TimeTypes =
    [
        new("time(0)", new(SqlTypeCategory.Time, Scale: 0)),
        new("time(3)", new(SqlTypeCategory.Time, Scale: 3)),
        new("time(7)", new(SqlTypeCategory.Time, Scale: 7)),
    ];

    private static readonly TypeSpec[][] Groups = [NumericTypes, TemporalTypes, TimeTypes];

    private const string CandidateValues = """
        CREATE TABLE #c (s VARCHAR(100));
        INSERT #c VALUES ('0'),('1'),('2'),('-1'),('100'),('255'),('256'),('32767'),('32768'),('2147483647'),('2147483648'),('9223372036854775807'),('-9223372036854775808'),
            ('16777216'),('16777217'),('16777218'),('9007199254740992'),('9007199254740993'),('9007199254740994'),('0.1'),('0.2'),('0.5'),('1.5'),('2.5'),('1.1'),
            ('1.00000000000000000001'),('1.00000000000000000002'),('1.0000000001'),('1.0000000002'),('1.00000000000000000004'),('0.00000000000000000001'),
            ('12345678901234567890.5'),('12345678901234567890.6'),('99999999999999999999999999999999999999'),('1234567890123456789012345678'),
            ('1234567890123456789012345678.1234567890'),('3.14159265358979323846'),('3.1415926535'),('3.14'),('1.2345'),('1.23'),('1.2346'),
            ('1.0000000000000002'),('1.0000000000000001'),('1.00000001'),('1.00000002'),('123456789012345678'),('123456789012345679'),
            ('1000000000000000'),('1000000000000001'),('10000000'),('10000001');
        CREATE TABLE #f (f VARCHAR(20));
        INSERT #f VALUES (''),('.0000001'),('.0000002'),('.0000004'),('.0000005'),('.000001'),('.000005'),('.00001'),('.0001'),('.001'),('.002'),('.003'),
            ('.0033333'),('.0033334'),('.004'),('.005'),('.006'),('.0066666'),('.0066667'),('.007'),('.008'),('.009'),('.01'),('.1'),('.5'),('.9999999'),('.999'),('.997'),('.998'),('.9995');
        CREATE TABLE #tm (t VARCHAR(10));
        INSERT #tm VALUES ('00:00:00'),('00:00:29'),('00:00:30'),('00:00:59'),('23:59:59'),('23:59:29'),('12:00:00');
        CREATE TABLE #dd (d VARCHAR(10));
        INSERT #dd VALUES ('2024-01-01'),('2024-01-02'),('1900-01-01'),('1753-01-01'),('9999-12-31');
        CREATE TABLE #of (o VARCHAR(10));
        INSERT #of VALUES (''),(' +00:00'),(' +05:30'),(' -08:00');
        INSERT #c SELECT d.d + ' ' + t.t + f.f + o.o FROM #dd d, #tm t, #f f, #of o;
        INSERT #c SELECT d FROM #dd;
        INSERT #c SELECT t.t + f.f FROM #tm t, #f f;
        """;

    private const string PairMeasurement = """
        CREATE TABLE #K (k {K} NOT NULL UNIQUE);
        INSERT #K SELECT DISTINCT x FROM (SELECT TRY_CAST(s AS {K}) x FROM #c) q WHERE x IS NOT NULL;
        CREATE TABLE #O (id INT IDENTITY, v {T});
        INSERT #O SELECT DISTINCT x FROM (SELECT TRY_CAST(s AS {T}) x FROM #c UNION ALL SELECT TRY_CAST(TRY_CAST(s AS {K}) AS {T}) FROM #c) q WHERE x IS NOT NULL;
        DECLARE @m INT = 0, @e INT = 0, @n INT = (SELECT COUNT(*) FROM #O), @ok INT = 0, @hit INT = 0, @set INT = 0;
        BEGIN TRY
            SELECT @m = ISNULL(MAX(c), 0), @hit = COUNT(*) FROM (SELECT COUNT(*) c FROM #O o JOIN #K kk ON kk.k = o.v GROUP BY o.id) q;
            SET @ok = @n;
            SET @set = 1;
        END TRY
        BEGIN CATCH
            SET @m = 0;
            SET @hit = 0;
            DECLARE @id INT = 1, @c INT, @mx INT = ISNULL((SELECT MAX(id) FROM #O), 0);
            WHILE @id <= @mx
            BEGIN
                BEGIN TRY
                    SELECT @c = COUNT(*) FROM #K kk, (SELECT v FROM #O WHERE id = @id) o WHERE kk.k = o.v;
                    SET @ok = @ok + 1;
                    IF @c > 0 SET @hit = @hit + 1;
                    IF @c > @m SET @m = @c;
                END TRY
                BEGIN CATCH
                    SET @e = @e + 1;
                END CATCH
                SET @id = @id + 1;
            END
        END CATCH
        SELECT @m, @e, @n, @ok, @hit, @set, (SELECT COUNT(*) FROM #K);
        DROP TABLE #K; DROP TABLE #O;
        """;

    private sealed record PairResult(int MaxMatches, int Errors, int OperandValues, int Compared, int Matched, bool SetBased, int Keys);

    public static TheoryData<string> KeyTypes()
    {
        var data = new TheoryData<string>();
        foreach (var spec in Groups.SelectMany(g => g).Where(spec => AllowedOperands(spec).Any()))
        {
            data.Add(spec.Sql);
        }

        return data;
    }

    public static TheoryData<string, string> KnownFanOuts() => new()
    {
        { "bigint", "float" },
        { "bigint", "real" },
        { "int", "real" },
        { "decimal(10,2)", "real" },
        { "decimal(28,10)", "float" },
        { "decimal(38,0)", "float" },
        { "decimal(38,20)", "float" },
    };

    [Theory]
    [MemberData(nameof(KeyTypes))]
    public async Task AKeyAndAnOperandThatTheRuleTreatsAsOnePinNeverMatchTwoKeysAtAnyCompatibilityLevelOnBothServers(string keyType)
    {
        var key = Groups.SelectMany(g => g).Single(s => s.Sql == keyType);
        var operands = AllowedOperands(key).ToList();
        Assert.NotEmpty(fixture.Servers);
        var failures = new List<string>();

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await ExecuteAsync(connection, CandidateValues);
            var executedLevels = new List<int>();
            foreach (var level in CompatibilityLevels)
            {
                if (!await TrySetCompatibilityLevelAsync(connection, level))
                {
                    continue;
                }

                executedLevels.Add(level);
                foreach (var operand in operands)
                {
                    var result = await MeasureAsync(connection, key, operand);
                    var where = $"{key.Sql} key vs {operand.Sql} operand at level {level} on {server.Label}";
                    if (result.MaxMatches > 1)
                    {
                        failures.Add($"{where}: max matches {result.MaxMatches} over {result.OperandValues} operand values.");
                    }

                    if (result.Compared == 0 || result.Matched == 0 || result.Keys == 0)
                    {
                        failures.Add($"{where}: compared {result.Compared}, matched {result.Matched} of {result.OperandValues} operand values against {result.Keys} keys.");
                    }

                    if (result.Errors > 0 || !result.SetBased || result.Compared != result.OperandValues)
                    {
                        failures.Add($"{where}: {result.Errors} operand value(s) raised an error and {result.Compared} of {result.OperandValues} were compared.");
                    }
                }
            }

            Assert.True(
                RequiredLevels.All(executedLevels.Contains),
                $"{server.Label} ran compatibility levels {string.Join(',', executedLevels)}.");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Theory]
    [MemberData(nameof(KnownFanOuts))]
    public async Task AKeyAndAnOperandThatTheRuleKeepsReportingReallyMatchTwoKeysOnBothServers(string keyType, string operandType)
    {
        var key = NumericTypes.Single(s => s.Sql == keyType);
        var operand = NumericTypes.Single(s => s.Sql == operandType);
        Assert.False(KeyEqualityPreservation.Holds(key.Type, operand.Type));

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await ExecuteAsync(connection, CandidateValues);
            var result = await MeasureAsync(connection, key, operand);
            Assert.True(result.MaxMatches > 1, $"{keyType} key vs {operandType} operand on {server.Label}: expected a fan-out, max matches {result.MaxMatches}.");
        }
    }

    private static IEnumerable<TypeSpec> AllowedOperands(TypeSpec key) =>
        Groups.First(g => g.Contains(key)).Where(other => KeyEqualityPreservation.Holds(key.Type, other.Type));

    private static async Task<bool> TrySetCompatibilityLevelAsync(SqlConnection connection, int level)
    {
        try
        {
            await ExecuteAsync(connection, $"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {level.ToString(CultureInfo.InvariantCulture)};");
            return true;
        }
        catch (SqlException)
        {
            return false;
        }
    }

    private static async Task<PairResult> MeasureAsync(SqlConnection connection, TypeSpec key, TypeSpec operand)
    {
        var batch = new StringBuilder(PairMeasurement).Replace("{K}", key.Sql).Replace("{T}", operand.Sql).ToString();
        await using var command = new SqlCommand(batch, connection) { CommandTimeout = 120 };
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new PairResult(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5) == 1, reader.GetInt32(6));
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }
}
