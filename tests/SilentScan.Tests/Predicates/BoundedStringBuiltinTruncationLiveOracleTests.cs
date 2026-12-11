using Microsoft.Data.SqlClient;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Verify;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.BoundedStringBuiltinTruncationReplicateResultTruncatedRuleId)]
[Trait("Rule", FindingRuleIds.BoundedStringBuiltinTruncationReplaceResultTruncatedRuleId)]
[Trait("Rule", FindingRuleIds.BoundedStringBuiltinTruncationSpaceResultTruncatedRuleId)]
[Trait("Rule", FindingRuleIds.BoundedStringBuiltinTruncationStuffResultTruncatedRuleId)]
public sealed class BoundedStringBuiltinTruncationLiveOracleTests
{
    [Fact]
    public async Task LiveDeployment_ReplicateNonMaxLiteralPastCap_Fires()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_ReplicateOverCap AS
            BEGIN
                SELECT REPLICATE('abcdefghij', 900);
            END
            """);

        var finding = Assert.Single(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
        Assert.Equal(BoundedStringBuiltinTruncationFindingKind.ReplicateResultTruncated, finding.Kind);
        Assert.Equal("REPLICATE", finding.FunctionName);
        Assert.Equal(9000, finding.ComputedLength);
        Assert.Equal(8000, finding.CapBytes);
        Assert.Equal(FindingConfidence.High, finding.Confidence);
    }

    [Fact]
    public async Task LiveDeployment_ReplicateNationalLiteralPastCap_UsesUnicodeCap()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_ReplicateUnicodeOverCap AS
            BEGIN
                SELECT REPLICATE(N'ab', 3000);
            END
            """);

        var finding = Assert.Single(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
        Assert.Equal(BoundedStringBuiltinTruncationFindingKind.ReplicateResultTruncated, finding.Kind);
        Assert.Equal(6000, finding.ComputedLength);
        Assert.Equal(4000, finding.CapBytes);
    }

    [Fact]
    public async Task LiveDeployment_ReplicateWithinCap_NeverFires()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_ReplicateWithinCap AS
            BEGIN
                SELECT REPLICATE('abcdefghij', 100);
            END
            """);

        Assert.Empty(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
    }

    [Fact]
    public async Task LiveDeployment_ReplicateMaxTypedSource_NeverFires()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_ReplicateMaxSource AS
            BEGIN
                SELECT REPLICATE(CAST('abcdefghij' AS VARCHAR(MAX)), 900);
            END
            """);

        Assert.Empty(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
    }

    [Fact]
    public async Task LiveDeployment_ReplicateNonFoldableCount_DeclinesRatherThanGuessing()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_ReplicateVariableCount AS
            BEGIN
                DECLARE @Count INT = 900;
                SELECT REPLICATE('abcdefghij', @Count);
            END
            """);

        Assert.Empty(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
    }

    [Fact]
    public async Task LiveDeployment_ReplaceGrowingReplacementPastCap_Fires()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_ReplaceOverCap AS
            BEGIN
                SELECT REPLACE('xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx', 'x', 'yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy');
            END
            """);

        var finding = Assert.Single(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
        Assert.Equal(BoundedStringBuiltinTruncationFindingKind.ReplaceResultTruncated, finding.Kind);
        Assert.Equal("REPLACE", finding.FunctionName);
        Assert.Equal(9000, finding.ComputedLength);
        Assert.Equal(8000, finding.CapBytes);
    }

    [Fact]
    public async Task LiveDeployment_ReplaceMaxTypedInput_NeverFires()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_ReplaceMaxInput AS
            BEGIN
                SELECT REPLACE(CAST('xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx' AS VARCHAR(MAX)), 'x', 'yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy');
            END
            """);

        Assert.Empty(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
    }

    [Fact]
    public async Task LiveDeployment_ReplaceShrinkingReplacement_NeverFires()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_ReplaceShrinking AS
            BEGIN
                SELECT REPLACE('abcabcabc', 'abc', 'x');
            END
            """);

        Assert.Empty(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
    }

    [Fact]
    public async Task LiveDeployment_ReplaceEmptyFromArgument_NeverFires()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_ReplaceEmptyFrom AS
            BEGIN
                SELECT REPLACE('abc', '', 'X');
            END
            """);

        Assert.Empty(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
    }

    [Fact]
    public async Task LiveDeployment_SpaceCountPastCap_Fires()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_SpaceOverCap AS
            BEGIN
                SELECT SPACE(9000);
            END
            """);

        var finding = Assert.Single(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
        Assert.Equal(BoundedStringBuiltinTruncationFindingKind.SpaceResultTruncated, finding.Kind);
        Assert.Equal("SPACE", finding.FunctionName);
        Assert.Equal(9000, finding.ComputedLength);
        Assert.Equal(8000, finding.CapBytes);
    }

    [Fact]
    public async Task LiveDeployment_SpaceCountWithinCap_NeverFires()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(
            """
            CREATE PROCEDURE dbo.usp_SpaceWithinCap AS
            BEGIN
                SELECT SPACE(100);
            END
            """);

        Assert.Empty(report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner"));
    }

    [Theory]
    [InlineData("SELECT REPLACE('{0}', 'a', 'bb');", true)]
    [InlineData("SELECT REPLACE('{0}' COLLATE Latin1_General_CS_AS, 'a', 'bb');", false)]
    [InlineData("SELECT REPLACE('{0}', 'a' COLLATE Latin1_General_CS_AS, 'bb');", false)]
    [InlineData("SELECT REPLACE('{0}', 'a', 'bb' COLLATE Latin1_General_CS_AS);", false)]
    public async Task LiveDeployment_ReplaceMatchesUnderTheLiteralCollation(string statement, bool truncates)
    {
        var sql = string.Format(System.Globalization.CultureInfo.InvariantCulture, statement, new string('A', 4001));
        await AssertEngineAndScannerAgreeAsync(sql, truncates, expectedBytes: truncates ? 8000 : 4001);
    }

    [Theory]
    [InlineData("Turkish_CI_AS")]
    [InlineData("Azeri_Latin_100_CI_AS")]
    public async Task LiveDeployment_ReplaceKeepsDottedAndDotlessIApart(string collation)
    {
        var select = $"SELECT REPLACE('{new string('I', 4001)}' COLLATE {collation}, 'i', 'bb');";
        await AssertEngineAndScannerAgreeAsync(select, truncates: false, expectedBytes: 4001);
    }

    private static async Task AssertEngineAndScannerAgreeAsync(string select, bool truncates, int expectedBytes)
    {
        var options = SilentScan.Verify.SqlServerOptions.LocalDocker;
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(options.BuildConnectionString());
        await connection.OpenAsync();
        await using var command = new Microsoft.Data.SqlClient.SqlCommand(
            "SELECT DATALENGTH(v.x) FROM (" + select.TrimEnd(';') + " AS x) AS v;", connection);

        Assert.Equal(expectedBytes, Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));

        var report = await EngineAuthoritativeScan.ScanAsync($"CREATE PROCEDURE dbo.usp_Probe AS BEGIN {select} END");

        Assert.Equal(truncates, report.Find<BoundedStringBuiltinTruncationFinding>("BoundedStringBuiltinTruncationScanner").Count > 0);
    }

    [Theory]
    [InlineData("x", true)]
    [InlineData("x+", false)]
    public void RegexpReplaceOfALiteralPastCap_FiresOnlyForAPlainTextPattern(string pattern, bool fires)
    {
        var parsed = SqlScriptParser.ParseText("test.sql", $"SELECT REGEXP_REPLACE('xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx', '{pattern}', 'yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy');");

        Assert.Equal(
            fires,
            BoundedStringBuiltinTruncationScanner.Scan(parsed)
                .Any(f => f is { FunctionName: "REGEXP_REPLACE", ComputedLength: 9000, CapBytes: 8000 }));
    }

    [Fact]
    public async Task Engine_TruncatesRegexpReplaceOverANonMaxLiteral()
    {
        await using var connection = new SqlConnection(SqlServerOptions.LocalDockerLatest.BuildConnectionString("tempdb"));
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT DATALENGTH(REGEXP_REPLACE('xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx', 'x', 'yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy'));", connection);

        Assert.Equal(8000, Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Engine_AndScanner_AgreeOnReplaceNonUnicodeInputOver4000WithUnicodeReplacement()
    {
        var input = new string('x', 4100);
        var expr = $"REPLACE('{input}', 'x', N'yy')";

        await using var connection = new SqlConnection(SqlServerOptions.LocalDockerLatest.BuildConnectionString("tempdb"));
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT LEN({expr});", connection);
        Assert.Equal(4000, Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));

        var parsed = SqlScriptParser.ParseText("test.sql", $"SELECT {expr};");
        var finding = Assert.Single(BoundedStringBuiltinTruncationScanner.Scan(parsed));
        Assert.Equal(BoundedStringBuiltinTruncationFindingKind.ReplaceResultTruncated, finding.Kind);
        Assert.Equal("REPLACE", finding.FunctionName);
        Assert.Equal(8200, finding.ComputedLength);
        Assert.Equal(4000, finding.CapBytes);
    }

    [Fact]
    public async Task Engine_AndScanner_AgreeOnRegexpReplaceWithStartOccurrenceFlags()
    {
        var input = new string('x', 100);
        var replacement = new string('y', 90);
        var expr = $"REGEXP_REPLACE('{input}', 'X', '{replacement}', 1, 0, 'i')";

        await using var connection = new SqlConnection(SqlServerOptions.LocalDockerLatest.BuildConnectionString("tempdb"));
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT DATALENGTH({expr});", connection);
        Assert.Equal(8000, Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));

        var parsed = SqlScriptParser.ParseText("test.sql", $"SELECT {expr};");
        var finding = Assert.Single(BoundedStringBuiltinTruncationScanner.Scan(parsed));
        Assert.Equal(BoundedStringBuiltinTruncationFindingKind.ReplaceResultTruncated, finding.Kind);
        Assert.Equal("REGEXP_REPLACE", finding.FunctionName);
        Assert.Equal(9000, finding.ComputedLength);
        Assert.Equal(8000, finding.CapBytes);
    }

    [Fact]
    public async Task Engine_AndScanner_AgreeOnStuffNonMaxLiteralPastCap()
    {
        var input = new string('a', 7995);
        var replacement = new string('b', 20);
        var expr = $"STUFF('{input}', 1, 1, '{replacement}')";

        await using var connection = new SqlConnection(SqlServerOptions.LocalDockerLatest.BuildConnectionString("tempdb"));
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT DATALENGTH({expr});", connection);
        Assert.Equal(8000, Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));

        var parsed = SqlScriptParser.ParseText("test.sql", $"SELECT {expr};");
        var finding = Assert.Single(BoundedStringBuiltinTruncationScanner.Scan(parsed));
        Assert.Equal(BoundedStringBuiltinTruncationFindingKind.StuffResultTruncated, finding.Kind);
        Assert.Equal("STUFF", finding.FunctionName);
        Assert.Equal(8014, finding.ComputedLength);
        Assert.Equal(8000, finding.CapBytes);

        var maxParsed = SqlScriptParser.ParseText("test.sql", $"SELECT STUFF(CAST('{input}' AS VARCHAR(MAX)), 1, 1, '{replacement}');");
        Assert.Empty(BoundedStringBuiltinTruncationScanner.Scan(maxParsed));
    }
}
