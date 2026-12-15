using Microsoft.Data.SqlClient;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossLikeRangeRuleId)]
public sealed class LikeLetterRangeAccentEngineAgreementTests
{
    private const string Probe = """
        SET NOCOUNT ON;
        CREATE TABLE #r (name sysname, unicode_match int, varchar_match int, varchar_is_accented int);
        DECLARE @n sysname, @sql nvarchar(max), @v nvarchar(200);
        DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT name FROM sys.fn_helpcollations() WHERE name NOT LIKE N'%BIN%';
        OPEN c;
        FETCH NEXT FROM c INTO @n;
        WHILE @@FETCH_STATUS = 0
        BEGIN
            SET @v = CASE WHEN @n LIKE N'%UTF8'
                THEN N'CAST(NCHAR(233) COLLATE ' + @n + N' AS VARCHAR(10))'
                ELSE N'(CHAR(233) COLLATE ' + @n + N')' END;
            SET @sql = N'INSERT #r SELECT ' + QUOTENAME(@n, '''')
                + N', CASE WHEN NCHAR(233) COLLATE ' + @n + N' LIKE N''[a-zA-Z]'' THEN 1 ELSE 0 END'
                + N', CASE WHEN ' + @v + N' LIKE ''[a-zA-Z]'' THEN 1 ELSE 0 END'
                + N', CASE WHEN CONVERT(varbinary(20), CONVERT(nvarchar(10), ' + @v + N')) = 0xE900 THEN 1 ELSE 0 END';
            BEGIN TRY EXEC (@sql); END TRY BEGIN CATCH END CATCH;
            FETCH NEXT FROM c INTO @n;
        END
        SELECT name, unicode_match, varchar_match, varchar_is_accented FROM #r;
        """;

    private sealed record Row(string Name, bool UnicodeMatch, bool VarcharMatch, bool VarcharIsAccented);

    private static async Task<List<Row>> ReadAsync(SqlServerOptions options)
    {
        await using var connection = new SqlConnection(options.BuildConnectionString("tempdb"));
        await connection.OpenAsync();
        await using var command = new SqlCommand(Probe, connection) { CommandTimeout = 900 };
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<Row>();
        while (await reader.ReadAsync())
        {
            rows.Add(new Row(reader.GetString(0), reader.GetInt32(1) == 1, reader.GetInt32(2) == 1, reader.GetInt32(3) == 1));
        }

        return rows;
    }

    private static bool Reported(string collation, SqlTypeCategory category) =>
        SilentBuiltinConditions.LikeRangeMatchesOtherCharacters(
            "[a-zA-Z]", new SqlType(category, Length: 20), new Collation(collation), new LikeComparison(null, false));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnicodeLetterRangeIsReportedExactlyForTheAccentSensitiveCollationsWhoseRangeTakesInAnAccentedLetter(bool latest)
    {
        var rows = await ReadAsync(latest ? SqlServerOptions.LocalDockerLatest : SqlServerOptions.LocalDocker);

        Assert.True(rows.Count > 4000, $"only {rows.Count} collations were probed");
        var disagreements = rows
            .Where(r => Reported(r.Name, SqlTypeCategory.NVarChar) != (r.UnicodeMatch && !new Collation(r.Name).IsAccentInsensitive))
            .Select(r => r.Name)
            .ToList();
        Assert.True(disagreements.Count == 0, $"{disagreements.Count} collations disagree, first: {string.Join(", ", disagreements.Take(10))}");
        Assert.True(rows.Count(r => Reported(r.Name, SqlTypeCategory.NVarChar)) > 1000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VarcharLetterRangeIsReportedOnlyWhereTheEngineMatchesTheAccentedLetterOfTheCodePage(bool latest)
    {
        var rows = await ReadAsync(latest ? SqlServerOptions.LocalDockerLatest : SqlServerOptions.LocalDocker);

        var unsound = rows
            .Where(r => Reported(r.Name, SqlTypeCategory.VarChar) && !(r.VarcharMatch && r.VarcharIsAccented))
            .Select(r => r.Name)
            .ToList();
        Assert.True(unsound.Count == 0, $"{unsound.Count} collations are reported without a match, first: {string.Join(", ", unsound.Take(10))}");
        Assert.True(rows.Count(r => Reported(r.Name, SqlTypeCategory.VarChar)) > 300);
    }
}
