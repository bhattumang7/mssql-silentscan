using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossUnicodeReplacementRuleId)]
public sealed class RegexpReplaceUnicodeReplacementOracleTests : OracleTestFixture
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => """
        ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = ON;
        GO
        CREATE TABLE dbo.Holder (
            S_Sb VARCHAR(20) NOT NULL,
            S_Utf8 VARCHAR(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL,
            S_Nvar NVARCHAR(20) NOT NULL
        );
        GO
        INSERT INTO dbo.Holder VALUES ('hello', 'hello', N'hello');
        GO
        """;

    [Theory]
    [InlineData("S_Sb", "VARCHAR(20)", true)]
    [InlineData("S_Utf8", "VARCHAR(20) COLLATE Latin1_General_100_CI_AS_SC_UTF8", false)]
    [InlineData("S_Nvar", "NVARCHAR(20)", false)]
    public async Task RegexpReplace_OnNonUtf8Varchar_WithUnicodeReplacement_ReplacesWithQuestionMark(
        string subjectColumn, string subjectType, bool expectedFinding)
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;");
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = ON;");
        var actual = await ScalarAsync<string>($"DECLARE @r NVARCHAR(10) = NCHAR(0x3042); SELECT REGEXP_REPLACE({subjectColumn}, 'hello', @r) FROM dbo.Holder;");
        if (expectedFinding)
        {
            Assert.Equal("?", actual);
        }
        else
        {
            Assert.NotEqual("?", actual);
        }

        var moduleSql = $"""
            ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = ON;
            GO
            CREATE TABLE dbo.T (S {subjectType} NOT NULL);
            GO
            CREATE PROCEDURE dbo.P @r NVARCHAR(10) AS BEGIN SELECT REGEXP_REPLACE(S, 'hello', @r) FROM dbo.T; END
            GO
            """;
        var report = await EngineAuthoritativeScan.ScanOnAsync(moduleSql, Options, 170);
        Assert.Equal(expectedFinding, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.UnicodeToNonUnicodeReplacement));
    }
}
