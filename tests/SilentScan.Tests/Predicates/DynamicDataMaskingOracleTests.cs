using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.DynamicDataMaskingPredicateExposureRuleId)]
[Trait("Rule", FindingRuleIds.DynamicDataMaskingComputedExpressionCollapseRuleId)]
public sealed class DynamicDataMaskingOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.MaskProbe
        (
            Id  INT NOT NULL PRIMARY KEY,
            Amt INT MASKED WITH (FUNCTION = 'default()') NOT NULL,
            Dt  DATETIME MASKED WITH (FUNCTION = 'default()') NOT NULL,
            Mail VARCHAR(60) MASKED WITH (FUNCTION = 'email()') NULL,
            Tag  VARCHAR(60) MASKED WITH (FUNCTION = 'partial(1, "XXX", 1)') NULL,
            TagOther VARCHAR(60) MASKED WITH (FUNCTION = 'partial(2, "YYY", 2)') NULL,
            TagSame VARCHAR(60) MASKED WITH (FUNCTION = 'partial(1,"XXX",1)') NULL
        );
        GO
        INSERT INTO dbo.MaskProbe (Id, Amt, Dt, Mail, Tag, TagOther, TagSame) VALUES (1, 100, '2024-05-01', 'alice@example.com', 'abcdefgh', 'abcdefgh', 'abcdefgh');
        GO
        CREATE USER MaskProbeLowPriv WITHOUT LOGIN;
        GRANT SELECT ON dbo.MaskProbe TO MaskProbeLowPriv;
        GO
        """;

    private new async Task<SqlConnection> OpenConnectionAsync()
    {
        var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<T> RunAsLowPrivAsync<T>(SqlConnection connection, string sql, Func<SqlDataReader, Task<T>> read)
    {
        await using var setContext = new SqlCommand("EXECUTE AS USER = 'MaskProbeLowPriv';", connection);
        await setContext.ExecuteNonQueryAsync();
        try
        {
            await using var command = new SqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();
            return await read(reader);
        }
        finally
        {
            await using var revert = new SqlCommand("REVERT;", connection);
            await revert.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task WhereEqualityOnMaskedColumn_MatchesRealValue_NotDisplayedSentinel()
    {
        await using var connection = await OpenConnectionAsync();

        var matchedRealValue = await RunAsLowPrivAsync(
            connection,
            "SELECT Id FROM dbo.MaskProbe WHERE Amt = 100;",
            async reader => await reader.ReadAsync());

        var matchedDisplayedSentinel = await RunAsLowPrivAsync(
            connection,
            "SELECT Id FROM dbo.MaskProbe WHERE Amt = 0;",
            async reader => await reader.ReadAsync());

        Assert.True(matchedRealValue);
        Assert.False(matchedDisplayedSentinel);
    }

    [Fact]
    public async Task SelectMaskedColumnDirectly_ShowsSentinelNotRealValue()
    {
        await using var connection = await OpenConnectionAsync();

        var amt = await RunAsLowPrivAsync(
            connection,
            "SELECT Amt FROM dbo.MaskProbe WHERE Id = 1;",
            async reader =>
            {
                await reader.ReadAsync();
                return reader.GetInt32(0);
            });

        Assert.Equal(0, amt);
    }

    [Fact]
    public async Task ArithmeticOverMaskedColumn_CollapsesToTypeSentinel_NotARealComputation()
    {
        await using var connection = await OpenConnectionAsync();

        var (amtPlusOne, dtPlusOneDay) = await RunAsLowPrivAsync(
            connection,
            "SELECT Amt + 1, DATEADD(day, 1, Dt) FROM dbo.MaskProbe WHERE Id = 1;",
            async reader =>
            {
                await reader.ReadAsync();
                return (reader.GetInt32(0), reader.GetDateTime(1));
            });

        Assert.Equal(0, amtPlusOne);
        Assert.Equal(new DateTime(1900, 1, 1), dtPlusOneDay);
    }

    [Theory]
    [InlineData("SELECT CASE WHEN Amt > 50 THEN 1 ELSE 0 END FROM dbo.MaskProbe WHERE Id = 1;", 1)]
    [InlineData("SELECT CASE Amt WHEN 100 THEN 1 ELSE 0 END FROM dbo.MaskProbe WHERE Id = 1;", 1)]
    [InlineData("SELECT IIF(Amt > 500, 1, 0) FROM dbo.MaskProbe WHERE Id = 1;", 0)]
    [InlineData("SELECT SUM(CASE WHEN Amt = 100 THEN 7 ELSE 0 END) FROM dbo.MaskProbe;", 7)]
    public async Task MaskedColumnUsedOnlyAsACondition_ReturnsARealComputedValue_NotASentinel(string sql, int expected)
    {
        await using var connection = await OpenConnectionAsync();

        var value = await RunAsLowPrivAsync(
            connection,
            sql,
            async reader =>
            {
                await reader.ReadAsync();
                return reader.GetInt32(0);
            });

        Assert.Equal(expected, value);
    }

    [Fact]
    public async Task MaskedColumnInAValuePositionInsideCase_CollapsesToTheSentinel()
    {
        await using var connection = await OpenConnectionAsync();

        var value = await RunAsLowPrivAsync(
            connection,
            "SELECT CASE WHEN Id = 1 THEN Amt + 1 ELSE 5 END FROM dbo.MaskProbe WHERE Id = 1;",
            async reader =>
            {
                await reader.ReadAsync();
                return reader.GetInt32(0);
            });

        Assert.Equal(0, value);
    }

    [Fact]
    public async Task GroupByMaskedColumn_GroupsByRealValue_DespiteIdenticalDisplayedSentinel()
    {
        await using var connection = await OpenConnectionAsync();

        await using (var insertMore = new SqlCommand(
            "INSERT INTO dbo.MaskProbe (Id, Amt, Dt) VALUES (2, 200, '2024-06-01'), (3, 100, '2024-05-01');", connection))
        {
            await insertMore.ExecuteNonQueryAsync();
        }

        var groupCount = await RunAsLowPrivAsync(
            connection,
            "SELECT Amt, COUNT(*) FROM dbo.MaskProbe GROUP BY Amt;",
            async reader =>
            {
                var count = 0;
                while (await reader.ReadAsync())
                {
                    count++;
                }

                return count;
            });

        Assert.Equal(2, groupCount);
    }

    [Theory]
    [InlineData("SELECT MAX(R) FROM (SELECT RANK() OVER (ORDER BY Amt) AS R FROM dbo.MaskProbe) AS ranked", 2)]
    [InlineData("SELECT MAX(C) FROM (SELECT COUNT(*) OVER (PARTITION BY Amt) AS C FROM dbo.MaskProbe) AS partitioned", 1)]
    [InlineData("SELECT (SELECT COUNT(*) FROM dbo.MaskProbe AS i WHERE i.Amt > 150)", 1)]
    public async Task RanksPartitionsAndSubqueryFiltersUseTheRealMaskedValue(string query, int expected)
    {
        await ExecuteAsync("INSERT INTO dbo.MaskProbe (Id, Amt, Dt) VALUES (2, 200, '2024-06-01');");
        await using var connection = await OpenConnectionAsync();

        var actual = await RunAsLowPrivAsync(connection, query + ";", async reader =>
        {
            Assert.True(await reader.ReadAsync());
            return Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture);
        });

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("COALESCE(Mail, 'zz')", false)]
    [InlineData("COALESCE(Mail, Mail)", false)]
    [InlineData("CASE WHEN Id = 1 THEN Mail ELSE 'q' END", false)]
    [InlineData("CASE Id WHEN 1 THEN Mail ELSE 'q' END", false)]
    [InlineData("IIF(Id = 1, Mail, 'q')", false)]
    [InlineData("NULLIF(Mail, Tag)", false)]
    [InlineData("COALESCE(CASE WHEN Id = 1 THEN Mail END, 'z')", false)]
    [InlineData("ISNULL(Mail, 'zz')", true)]
    [InlineData("UPPER(Mail)", true)]
    [InlineData("Mail + 'x'", true)]
    [InlineData("CAST(Mail AS VARCHAR(10))", true)]
    [InlineData("CAST(Mail AS VARCHAR(60))", false)]
    [InlineData("CONVERT(VARCHAR(60), Mail)", false)]
    [InlineData("CAST(Mail AS VARCHAR(61))", true)]
    [InlineData("CAST(Mail AS NVARCHAR(60))", true)]
    [InlineData("COALESCE(CAST(Mail AS VARCHAR(60)), 'zz')", false)]
    [InlineData("CAST(Mail AS VARCHAR(60)) + 'x'", true)]
    [InlineData("COALESCE(Mail, Tag)", true)]
    [InlineData("CASE WHEN Id = 1 THEN Mail ELSE Tag END", true)]
    [InlineData("CASE WHEN Id = 1 THEN UPPER(Mail) ELSE 'a' END", true)]
    [InlineData("COALESCE(UPPER(Mail), 'z')", true)]
    public async Task SelectListShape_FlagsExactlyWhenTheEngineReplacesTheSourceMaskWithDefault(string expression, bool collapses)
    {
        var scanned = await EngineAuthoritativeScan.ScanAsync(
            $"{Ddl}\nGO\nCREATE PROCEDURE dbo.GetProbe AS SELECT {expression} AS V FROM dbo.MaskProbe WHERE Id = 1;");
        await using var connection = await OpenConnectionAsync();

        Task<string> Read(string select) => RunAsLowPrivAsync(
            connection,
            $"SELECT {select} FROM dbo.MaskProbe WHERE Id = 1;",
            async reader =>
            {
                await reader.ReadAsync();
                return reader.GetString(0);
            });

        var direct = await Read("Mail");
        var actual = await Read(expression);

        Assert.Equal("aXXX@XXXX.com", direct);
        Assert.Equal(collapses, actual != direct);
        Assert.Equal(
            collapses,
            scanned.Find<DynamicDataMaskingFinding>(nameof(DynamicDataMaskingScanner))
                .Any(f => f.Kind == DynamicDataMaskingFindingKind.ComputedExpressionCollapse));
    }

    [Theory]
    [InlineData("SELECT Mail AS V FROM dbo.MaskProbe WHERE Id = 1 UNION ALL SELECT Mail FROM dbo.MaskProbe WHERE Id = 1", false)]
    [InlineData("SELECT Mail AS V FROM dbo.MaskProbe WHERE Id = 1 UNION SELECT Mail FROM dbo.MaskProbe WHERE Id = 1", false)]
    [InlineData("SELECT Mail AS V FROM dbo.MaskProbe WHERE Id = 1 UNION ALL SELECT 'q'", false)]
    [InlineData("SELECT Mail AS V FROM dbo.MaskProbe WHERE Id = 1 UNION ALL SELECT Tag FROM dbo.MaskProbe WHERE Id = 1", true)]
    [InlineData("SELECT Mail AS V FROM dbo.MaskProbe WHERE Id = 1 UNION SELECT Tag FROM dbo.MaskProbe WHERE Id = 1", true)]
    [InlineData("SELECT Tag AS V FROM dbo.MaskProbe WHERE Id = 1 UNION ALL SELECT Mail FROM dbo.MaskProbe WHERE Id = 1 UNION ALL SELECT Mail FROM dbo.MaskProbe WHERE Id = 1", true)]
    [InlineData("SELECT Tag AS V FROM dbo.MaskProbe WHERE Id = 1 UNION ALL SELECT TagOther FROM dbo.MaskProbe WHERE Id = 1", true)]
    [InlineData("SELECT Tag AS V FROM dbo.MaskProbe WHERE Id = 1 UNION ALL SELECT TagSame FROM dbo.MaskProbe WHERE Id = 1", false)]
    [InlineData("SELECT Mail AS V FROM dbo.MaskProbe WHERE Id = 1 UNION ALL SELECT UPPER(Mail) FROM dbo.MaskProbe WHERE Id = 1", true)]
    [InlineData("SELECT COALESCE(Mail, 'z') AS V FROM dbo.MaskProbe WHERE Id = 1 UNION ALL SELECT Mail FROM dbo.MaskProbe WHERE Id = 1", false)]
    [InlineData("SELECT x FROM (SELECT UPPER(Mail) AS x FROM dbo.MaskProbe WHERE Id = 1 UNION ALL SELECT Mail FROM dbo.MaskProbe WHERE Id = 1) AS d", false)]
    public async Task UnionShape_FlagsExactlyWhenTheEngineReplacesTheSourceMaskWithDefault(string query, bool collapses)
    {
        var scanned = await EngineAuthoritativeScan.ScanAsync($"{Ddl}\nGO\nCREATE PROCEDURE dbo.GetProbe AS {query};");
        await using var connection = await OpenConnectionAsync();

        var values = await RunAsLowPrivAsync(connection, query + ";", async reader =>
        {
            var rows = new List<string>();
            while (await reader.ReadAsync())
            {
                rows.Add(reader.GetString(0));
            }

            return rows;
        });

        Assert.Equal(collapses, values.Any(v => v == "xxxx"));
        Assert.Equal(
            collapses,
            scanned.Find<DynamicDataMaskingFinding>(nameof(DynamicDataMaskingScanner))
                .Any(f => f.Kind == DynamicDataMaskingFindingKind.ComputedExpressionCollapse));
    }

    [Fact]
    public async Task ScalarUdfReadingMaskedColumn_CollapsesMaskToDefault()
    {
        const string readMailUdf = """
            CREATE FUNCTION dbo.ReadMail(@id INT) RETURNS VARCHAR(60)
            AS
            BEGIN
                RETURN (SELECT Mail FROM dbo.MaskProbe WHERE Id = @id);
            END
            """;
        const string readIdUdf = """
            CREATE FUNCTION dbo.ReadId(@id INT) RETURNS INT
            AS
            BEGIN
                RETURN (SELECT Id FROM dbo.MaskProbe WHERE Id = @id);
            END
            """;

        await ExecuteAsync(readMailUdf);
        await ExecuteAsync(readIdUdf);
        await ExecuteAsync("GRANT EXECUTE ON dbo.ReadMail TO MaskProbeLowPriv; GRANT EXECUTE ON dbo.ReadId TO MaskProbeLowPriv;");

        var script = $"{Ddl}\nGO\n{readMailUdf}\nGO\n{readIdUdf}\nGO\nCREATE PROCEDURE dbo.GetUdfMail AS SELECT dbo.ReadMail(Id) FROM dbo.MaskProbe WHERE Id = 1;\nGO\nCREATE PROCEDURE dbo.GetUdfId AS SELECT dbo.ReadId(Id) FROM dbo.MaskProbe WHERE Id = 1;";
        var scanned = await EngineAuthoritativeScan.ScanAsync(script);

        await using var connection = await OpenConnectionAsync();
        var udfValue = await RunAsLowPrivAsync(connection, "SELECT dbo.ReadMail(Id) FROM dbo.MaskProbe WHERE Id = 1;", async reader =>
        {
            Assert.True(await reader.ReadAsync());
            return reader.GetString(0);
        });

        Assert.Equal("xxxx", udfValue);
        var findings = scanned.Find<DynamicDataMaskingFinding>(nameof(DynamicDataMaskingScanner));
        Assert.Contains(findings, f => f.Kind == DynamicDataMaskingFindingKind.ComputedExpressionCollapse && f.ColumnName == "Mail");
        Assert.DoesNotContain(findings, f => f.ColumnName == "Id");
    }
}
