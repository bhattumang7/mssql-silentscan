using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossUnicodeReplacementRuleId)]
public sealed class OpenJsonUnicodeReplacementOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Holder (Id INT NOT NULL);";

    [Theory]
    [InlineData("VARCHAR(MAX)", true)]
    [InlineData("VARCHAR(MAX) COLLATE Latin1_General_100_CI_AS_SC_UTF8", false)]
    [InlineData("NVARCHAR(MAX)", false)]
    public async Task OpenJson_WithNonUtf8VarcharColumn_ReplacesUnicodeCharacters(string withType, bool expectedFinding)
    {
        var sql = $"DECLARE @doc NVARCHAR(MAX) = N'{{\"a\":\"' + NCHAR(0x3042) + N'\"}}'; SELECT a FROM OPENJSON(@doc) WITH (a {withType});";
        var actual = await ScalarAsync<string>(sql);
        if (expectedFinding)
        {
            Assert.Equal("?", actual);
        }
        else
        {
            Assert.NotEqual("?", actual);
        }

        var moduleSql = $"CREATE PROCEDURE dbo.P @doc NVARCHAR(MAX) AS BEGIN SELECT a FROM OPENJSON(@doc) WITH (a {withType}); END\nGO\n";
        var report = await EngineAuthoritativeScan.ScanOnAsync(moduleSql, Options, null);
        Assert.Equal(expectedFinding, report.FindingsByRuleId.Values.SelectMany(group => group)
            .OfType<WriteLossFinding>()
            .Any(finding => finding.Kind == WriteLossKind.UnicodeToNonUnicodeReplacement));
    }

    [Fact]
    public void Pipeline_OpenJsonFromJsonTypeIntoNonUtf8Varchar_ReportsUnicodeReplacement()
    {
        const string sql = """
            CREATE TABLE dbo.T (Doc JSON NOT NULL);
            SELECT j.a FROM dbo.T AS t CROSS APPLY OPENJSON(t.Doc) WITH (a VARCHAR(MAX)) AS j;
            """;
        var parsed = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        var lineage = LineageResolver.Resolve(catalog, [parsed]);
        var extraction = TypedPredicateExtractor.Extract(parsed, catalog, lineage);
        Assert.Contains(extraction.WriteLossFindings, f => f.Kind == WriteLossKind.UnicodeToNonUnicodeReplacement && f.ColumnName == "Doc");
    }
}
