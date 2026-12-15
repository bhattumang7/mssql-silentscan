using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Core.Reporting.Sarif;
using SilentScan.Live;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class ConversionSemanticsAndCollationSeekOracleTests
{
    private const string Utf8Collation = "Latin1_General_100_CI_AS_SC_UTF8";

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDocker;

    [Theory]
    [Trait("Rule", FindingRuleIds.WriteLossTemporalScaleNarrowingRuleId)]
    [InlineData(110, "DATETIME2(7)", false)]
    [InlineData(120, "DATETIME2(3)", false)]
    [InlineData(120, "DATETIMEOFFSET(3)", false)]
    [InlineData(120, "DATETIME2(2)", true)]
    [InlineData(130, "DATETIME2(3)", true)]
    [InlineData(160, "DATETIMEOFFSET(3)", true)]
    [InlineData(160, "DATETIME2(7)", false)]
    public async Task DateTimeCopiedToAFinerType_IsReportedOnlyWhereTheEngineDropsDigits(int level, string target, bool loses)
    {
        var script = $"""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                DECLARE @source DATETIME = '2024-01-01T10:00:00.013';
                DECLARE @target {target};
                SET @target = @source;
                SELECT CASE WHEN CONVERT(DATETIME2(7), @target) = CONVERT(DATETIME2(7), @source) THEN 0 ELSE 1 END;
            END
            """;

        await OnDatabaseAsync(null, level, script, async (report, connection) =>
        {
            Assert.Equal(loses, await ScalarAsync(connection, "EXEC dbo.P;") == 1);
            Assert.Equal(loses, ReportedRuleIds(report).Contains(FindingRuleIds.WriteLossTemporalScaleNarrowingRuleId));
        });
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
    [InlineData("Latin1_General_CI_AI", "Name COLLATE Latin1_General_CS_AS = @value", true)]
    [InlineData("Latin1_General_CI_AI", "Name COLLATE Latin1_General_CS_AS_KS_WS = @value", true)]
    [InlineData("Latin1_General_CI_AI", "Name = @value COLLATE Latin1_General_CS_AS", true)]
    [InlineData("Latin1_General_CI_AI", "Name COLLATE Latin1_General_BIN2 = @value", false)]
    [InlineData("Latin1_General_CI_AS", "Name COLLATE Latin1_General_CS_AS = @value", false)]
    [InlineData("Latin1_General_CI_AI", "Name COLLATE French_CS_AS = @value", false)]
    [InlineData("Latin1_General_CI_AI", "Name COLLATE Latin1_General_CS_AS = @value", true, "NULL")]
    [InlineData("Latin1_General_CI_AS", "Name COLLATE Latin1_General_CS_AS = @value", false, "NULL")]
    public async Task ComparisonUnderAnotherCollation_IsReportedOnlyWhereTheIndexCannotBeSought(string collation, string predicate, bool seeks, string nullability = "NOT NULL")
    {
        var script = $"""
            CREATE TABLE dbo.Items (Id INT IDENTITY PRIMARY KEY, Name NVARCHAR(20) COLLATE {collation} {nullability}, Filler CHAR(200) NOT NULL DEFAULT 'x');
            GO
            CREATE INDEX IX_Name ON dbo.Items (Name);
            GO
            INSERT dbo.Items (Name)
            SELECT TOP (20000) CONCAT(N'v', ROW_NUMBER() OVER (ORDER BY (SELECT 1))) FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            GO
            CREATE PROCEDURE dbo.P @value NVARCHAR(20) AS SELECT Id FROM dbo.Items WHERE {predicate};
            """;

        await OnDatabaseAsync(null, null, script, async (report, connection) =>
        {
            var plan = await ActualPlanAsync(connection, "EXEC dbo.P @value = N'v5';");
            var operators = plan.Descendants().Where(e => e.Name.LocalName == "RelOp").Select(e => (string?)e.Attribute("PhysicalOp")).ToList();

            Assert.Equal(seeks, operators.Contains("Index Seek"));
            Assert.Equal(!seeks, ReportedRuleIds(report).Any(id =>
                id.StartsWith("silentscan/tier1/", StringComparison.Ordinal)
                || id.StartsWith("silentscan/verdict/", StringComparison.Ordinal)
                || id.StartsWith("silentscan/lineage/", StringComparison.Ordinal)));
        });
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
    [InlineData(120, "NULL", true)]
    [InlineData(160, "NULL", false)]
    [InlineData(120, "NOT NULL", false)]
    public async Task SameTypeConvertWithStyle_IsReportedOnlyWhereCompatLevelBlocksRemoval(int level, string nullability, bool seeks)
    {
        var script = $"""
            CREATE TABLE dbo.Items (Id INT IDENTITY PRIMARY KEY, Name VARCHAR(20) {nullability}, Filler CHAR(200) NOT NULL DEFAULT 'x');
            GO
            CREATE INDEX IX_Name ON dbo.Items (Name);
            GO
            INSERT dbo.Items (Name)
            SELECT TOP (20000) CONCAT('v', ROW_NUMBER() OVER (ORDER BY (SELECT 1))) FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            GO
            CREATE PROCEDURE dbo.P @value VARCHAR(20) AS SELECT Id FROM dbo.Items WHERE CONVERT(VARCHAR(20), Name, 0) = @value;
            """;

        await OnDatabaseAsync(null, level, script, async (report, connection) =>
        {
            var plan = await ActualPlanAsync(connection, "EXEC dbo.P @value = 'v5';");
            var operators = plan.Descendants().Where(e => e.Name.LocalName == "RelOp").Select(e => (string?)e.Attribute("PhysicalOp")).ToList();

            Assert.Equal(seeks, operators.Contains("Index Seek"));
            Assert.Equal(!seeks, ReportedRuleIds(report).Any(id =>
                id.StartsWith("silentscan/tier1/", StringComparison.Ordinal)
                || id.StartsWith("silentscan/verdict/", StringComparison.Ordinal)));
        });
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
    [InlineData("PARSE(Code AS INT) = @intVal", "EXEC dbo.P @intVal = 5, @bigVal = 5, @strVal = '5', @style = 0;", false)]
    [InlineData("TRY_PARSE(Code AS INT) = @intVal", "EXEC dbo.P @intVal = 5, @bigVal = 5, @strVal = '5', @style = 0;", false)]
    [InlineData("Code = @strVal", "EXEC dbo.P @intVal = 5, @bigVal = 5, @strVal = '5', @style = 0;", true)]
    [InlineData("TRY_CONVERT(BIGINT, OrderNo, @style) = @bigVal", "EXEC dbo.P @intVal = 5, @bigVal = 5, @strVal = '5', @style = 0;", false)]
    [InlineData("TRY_CONVERT(BIGINT, OrderNo, 0) = @bigVal", "EXEC dbo.P @intVal = 5, @bigVal = 5, @strVal = '5', @style = 0;", true)]
    public async Task ParseAndTryConvertStyle_AreReportedOnlyWhereTheEngineScans(string predicate, string execSql, bool seeks)
    {
        var script = $"""
            CREATE TABLE dbo.Items (Id INT IDENTITY PRIMARY KEY, OrderNo INT NOT NULL, Code VARCHAR(20) NOT NULL, Filler CHAR(200) NOT NULL DEFAULT 'x');
            GO
            CREATE INDEX IX_OrderNo ON dbo.Items (OrderNo);
            GO
            CREATE INDEX IX_Code ON dbo.Items (Code);
            GO
            INSERT dbo.Items (OrderNo, Code)
            SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS VARCHAR(20)) FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            GO
            CREATE PROCEDURE dbo.P @intVal INT, @bigVal BIGINT, @strVal VARCHAR(20), @style INT AS
            SELECT Id FROM dbo.Items WHERE {predicate};
            """;

        await OnDatabaseAsync(null, null, script, async (report, connection) =>
        {
            var plan = await ActualPlanAsync(connection, execSql);
            var operators = plan.Descendants().Where(e => e.Name.LocalName == "RelOp").Select(e => (string?)e.Attribute("PhysicalOp")).ToList();

            Assert.Equal(seeks, operators.Contains("Index Seek"));
            Assert.Equal(!seeks, ReportedRuleIds(report).Any(id => id.StartsWith("silentscan/tier1/", StringComparison.Ordinal)));
        });
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
    [InlineData(Utf8Collation, "NVARCHAR(5)", "VARCHAR(5)", "REPLICATE(NCHAR(233), 5)", true)]
    [InlineData(Utf8Collation, "NVARCHAR(5)", "VARCHAR(15)", "REPLICATE(NCHAR(233), 5)", false)]
    [InlineData(Utf8Collation, "NVARCHAR(1)", "VARCHAR(5)", "NCHAR(233)", false)]
    [InlineData("Latin1_General_100_CI_AS", "NVARCHAR(5)", "VARCHAR(5)", "REPLICATE(NCHAR(233), 5)", false)]
    public async Task UnicodeValueAssignedToAUtf8Variable_IsReportedWhereItsBytesDoNotFit(
        string collation, string sourceType, string targetType, string value, bool truncates)
    {
        var script = $"""
            CREATE PROCEDURE dbo.P @source {sourceType} AS
            BEGIN
                DECLARE @target {targetType};
                SET @target = @source;
                SELECT CASE WHEN CONVERT(NVARCHAR(100), @target) = @source THEN 0 ELSE 1 END;
            END
            """;

        await OnDatabaseAsync(collation, null, script, async (report, connection) =>
        {
            var changed = await ScalarAsync(connection, $"DECLARE @value {sourceType} = {value}; EXEC dbo.P @source = @value;");

            Assert.Equal(truncates, changed == 1);
            Assert.Equal(truncates, ReportedRuleIds(report).Contains(FindingRuleIds.WriteLossLengthTruncationRuleId));
        });
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
    [InlineData("Japanese_CI_AS", "VARCHAR(4)", "日本語テ", true)]
    [InlineData("Japanese_CI_AS", "VARCHAR(8)", "日本語テ", false)]
    [InlineData("Japanese_CI_AS", "VARCHAR(4)", "日本", false)]
    [InlineData("Japanese_CI_AS", "VARCHAR(3)", "日本", true)]
    [InlineData("Japanese_CI_AS", "VARCHAR(5)", "日本a", false)]
    [InlineData("Japanese_CI_AS", "VARCHAR(4)", "日本a", true)]
    [InlineData("Chinese_PRC_CI_AS", "VARCHAR(4)", "中国人民", true)]
    [InlineData("Chinese_PRC_CI_AS", "VARCHAR(8)", "中国人民", false)]
    [InlineData("Korean_Wansung_CI_AS", "VARCHAR(4)", "한국어의", true)]
    [InlineData("Korean_Wansung_CI_AS", "VARCHAR(8)", "한국어의", false)]
    [InlineData("Chinese_Taiwan_Stroke_CI_AS", "VARCHAR(4)", "中國人民", true)]
    [InlineData("Chinese_Taiwan_Stroke_CI_AS", "VARCHAR(8)", "中國人民", false)]
    public async Task UnicodeLiteralAssignedToADoubleByteVariable_IsReportedWhereItsBytesDoNotFit(
        string collation, string targetType, string literal, bool truncates)
    {
        var script = $"""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                DECLARE @target {targetType};
                SET @target = N'{literal}';
                SELECT CASE WHEN CONVERT(NVARCHAR(100), @target) = N'{literal}' THEN 0 ELSE 1 END;
            END
            """;

        await OnDatabaseAsync(collation, null, script, async (report, connection) =>
        {
            Assert.Equal(truncates, await ScalarAsync(connection, "EXEC dbo.P;") == 1);
            Assert.Equal(truncates, ReportedRuleIds(report).Contains(FindingRuleIds.WriteLossLengthTruncationRuleId));
            Assert.DoesNotContain(FindingRuleIds.WriteLossUnicodeReplacementRuleId, ReportedRuleIds(report));
        });
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.WriteLossLengthTruncationRuleId)]
    [InlineData("Japanese_CI_AS", "VARCHAR(6)", "NVARCHAR(10)", "N'日' + NCHAR(55357) + NCHAR(56832) + N'本語'", true, true)]
    [InlineData("Japanese_CI_AS", "VARCHAR(8)", "NVARCHAR(10)", "N'日' + NCHAR(55357) + NCHAR(56832) + N'本'", true, false)]
    [InlineData("Japanese_CI_AS", "VARCHAR(4)", "NVARCHAR(2)", "N'日本'", false, false)]
    [InlineData("Chinese_PRC_CI_AS", "VARCHAR(6)", "NVARCHAR(10)", "N'中' + NCHAR(55357) + NCHAR(56832) + N'国人'", true, true)]
    public async Task UnicodeVariableAssignedToADoubleByteVariable_IsReportedForEachLossTheEngineApplies(
        string collation, string targetType, string sourceType, string value, bool reportsTruncation, bool truncates)
    {
        var script = $"""
            CREATE PROCEDURE dbo.P AS
            BEGIN
                DECLARE @source {sourceType} = {value};
                DECLARE @target {targetType};
                SET @target = @source;
                SELECT CASE WHEN CHARINDEX('?', @target) > 0 THEN 10 ELSE 0 END
                    + CASE WHEN DATALENGTH(CONVERT(VARCHAR(100), @source)) > DATALENGTH(@target) THEN 1 ELSE 0 END;
            END
            """;

        await OnDatabaseAsync(collation, null, script, async (report, connection) =>
        {
            var observed = await ScalarAsync(connection, "EXEC dbo.P;");
            Assert.Equal(truncates, observed % 10 == 1);
            Assert.Equal(reportsTruncation, ReportedRuleIds(report).Contains(FindingRuleIds.WriteLossLengthTruncationRuleId));
            Assert.Contains(FindingRuleIds.WriteLossUnicodeReplacementRuleId, ReportedRuleIds(report));
        });
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.WriteLossUnicodeReplacementRuleId)]
    [InlineData("Greek_CI_AS", "Latin1_General_CI_AS", "NCHAR(945) + NCHAR(937)", true, "VARCHAR(10)")]
    [InlineData("Greek_CI_AS", "Latin1_General_CI_AS", "NCHAR(945) + NCHAR(937)", true, "VARCHAR(MAX)")]
    [InlineData("Latin1_General_CI_AS", "SQL_Latin1_General_CP1_CS_AS", "NCHAR(233) + NCHAR(233)", false, "VARCHAR(MAX)")]
    [InlineData("Latin1_General_CI_AS", "Greek_CI_AS", "NCHAR(233) + NCHAR(233)", true, "VARCHAR(10)")]
    [InlineData("Cyrillic_General_CI_AS", "Latin1_General_CI_AS", "NCHAR(1041) + NCHAR(1042)", true, "VARCHAR(10)")]
    [InlineData("Latin1_General_CI_AS", "SQL_Latin1_General_CP1_CS_AS", "NCHAR(233) + NCHAR(233)", false, "VARCHAR(10)")]
    [InlineData("Latin1_General_CI_AS", "Latin1_General_100_CS_AS", "NCHAR(233) + NCHAR(233)", false, "VARCHAR(10)")]
    public async Task VarcharColumnCopiedToAnotherCodePage_IsReportedExactlyWhereTheCodePagesDiffer(
        string sourceCollation, string targetCollation, string value, bool replaced, string columnType)
    {
        var script = $"""
            CREATE TABLE dbo.S (V {columnType} COLLATE {sourceCollation} NULL);
            CREATE TABLE dbo.D (V {columnType} COLLATE {targetCollation} NULL);
            INSERT INTO dbo.S (V) VALUES ({value});
            GO
            CREATE PROCEDURE dbo.P AS
            BEGIN
                INSERT INTO dbo.D (V) SELECT V FROM dbo.S;
                SELECT CASE WHEN (SELECT CONVERT(VARBINARY(40), CONVERT(NVARCHAR(10), V)) FROM dbo.D) = (SELECT CONVERT(VARBINARY(40), CONVERT(NVARCHAR(10), V)) FROM dbo.S) THEN 0 ELSE 1 END;
            END
            """;

        await OnDatabaseAsync(null, null, script, async (report, connection) =>
        {
            Assert.Equal(replaced, await ScalarAsync(connection, "EXEC dbo.P;") == 1);
            Assert.Equal(replaced, ReportedRuleIds(report).Contains(FindingRuleIds.WriteLossUnicodeReplacementRuleId));
        });
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.WriteLossCharacterCodeNullRuleId)]
    [InlineData(Utf8Collation, "CHAR(160)", true)]
    [InlineData(Utf8Collation, "CHAR(127)", false)]
    [InlineData(Utf8Collation, "NCHAR(128512)", false)]
    [InlineData("Japanese_XJIS_140_CI_AS", "NCHAR(128512)", false)]
    [InlineData("Japanese_XJIS_140_BIN2", "NCHAR(128512)", true)]
    [InlineData("Latin1_General_100_BIN2_UTF8", "NCHAR(128512)", true)]
    [InlineData("Latin1_General_100_CI_AS", "NCHAR(128512)", true)]
    [InlineData("Latin1_General_100_CI_AS", "CHAR(160)", false)]
    [InlineData("Latin1_General_100_CI_AS", "NCHAR(1114112)", true)]
    public async Task CharacterFunction_IsReportedExactlyWhereTheEngineReturnsNull(string collation, string call, bool returnsNull)
    {
        var script = $"CREATE PROCEDURE dbo.P AS SELECT CASE WHEN {call} IS NULL THEN 1 ELSE 0 END;";

        await OnDatabaseAsync(collation, null, script, async (report, connection) =>
        {
            Assert.Equal(returnsNull, await ScalarAsync(connection, "EXEC dbo.P;") == 1);
            Assert.Equal(returnsNull, ReportedRuleIds(report).Contains(FindingRuleIds.WriteLossCharacterCodeNullRuleId));
        });
    }

    [Theory]
    [Trait("Rule", FindingRuleIds.WriteLossPowerResultRuleId)]
    [InlineData("10.00", "-2", false)]
    [InlineData("10.0", "-2", true)]
    [InlineData("4.0", "0.5", false)]
    [InlineData("2.0", "0.5", true)]
    [InlineData("1.23", "2", true)]
    [InlineData("CAST(1.234 AS MONEY)", "2", true)]
    [InlineData("CAST(2 AS DECIMAL(10, 2))", "2", false)]
    public async Task PowerOfADecimalLiteral_IsReportedExactlyWhereTheResultLosesDigits(string raised, string exponent, bool loses)
    {
        var script = $"CREATE PROCEDURE dbo.P AS SELECT CASE WHEN ABS(CAST(POWER({raised}, {exponent}) AS FLOAT) - POWER(CAST({raised} AS FLOAT), {exponent})) > 1e-9 THEN 1 ELSE 0 END;";

        await OnDatabaseAsync(null, null, script, async (report, connection) =>
        {
            Assert.Equal(loses, await ScalarAsync(connection, "EXEC dbo.P;") == 1);
            Assert.Equal(loses, ReportedRuleIds(report).Contains(FindingRuleIds.WriteLossPowerResultRuleId));
        });
    }

    private static async Task OnDatabaseAsync(string? collation, int? level, string script, Func<ScanReport, SqlConnection, Task> use)
    {
        var database = await BlankDatabasePool.Shared.RentAsync(Options, collation, level);
        try
        {
            await new ScriptDeployer(Options).DeployAsync(script, database);
            var report = (await LiveScanRunner.RunAsync(Options.BuildConnectionString(database))).Report;
            await using var connection = new SqlConnection(Options.BuildConnectionString(database));
            await connection.OpenAsync();
            await use(report, connection);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await BlankDatabasePool.Shared.ReturnAsync(database);
        }
    }

    private static List<string> ReportedRuleIds(ScanReport report)
    {
        using var document = JsonDocument.Parse(SarifReportWriter.Write(report));
        return [.. document.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray()
            .Select(result => SarifRuleCatalog.BaseRuleId(result.GetProperty("ruleId").GetString()!))];
    }

    private static async Task<int> ScalarAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<XDocument> ActualPlanAsync(SqlConnection connection, string sql)
    {
        await using (var on = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await on.ExecuteNonQueryAsync();
        }

        string? plan = null;
        await using (var command = new SqlCommand(sql, connection) { CommandTimeout = 120 })
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string) && reader.GetString(0) is var text
                        && text.Contains("ShowPlanXML", StringComparison.Ordinal))
                    {
                        plan = text;
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        Assert.NotNull(plan);
        return XDocument.Parse(plan);
    }
}
