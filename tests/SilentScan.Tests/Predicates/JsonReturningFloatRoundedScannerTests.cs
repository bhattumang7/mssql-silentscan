using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class JsonReturningFloatRoundedScannerTests
{
    private static IReadOnlyList<JsonReturningFloatRoundedFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return JsonReturningFloatRoundedScanner.Scan(result, catalog);
    }

    [Fact]
    public void Fires_JsonModify_OnJsonColumn_WithFloatValue()
    {
        const string sql = """
            CREATE TABLE dbo.T (J JSON NOT NULL, F FLOAT NOT NULL);
            SELECT JSON_MODIFY(t.J, '$.x', t.F) FROM dbo.T AS t;
            """;

        var finding = Assert.Single(Scan(sql));
        Assert.Equal("JSON_MODIFY", finding.FunctionName);
    }

    [Fact]
    public void Silent_JsonModify_OnNvarcharColumn_WithFloatValue()
    {
        const string sql = """
            CREATE TABLE dbo.T (J NVARCHAR(MAX) NOT NULL, F FLOAT NOT NULL);
            SELECT JSON_MODIFY(t.J, '$.x', t.F) FROM dbo.T AS t;
            """;

        Assert.Empty(Scan(sql));
    }

    [Fact]
    public void Fires_CastVectorToJson_And_JsonArrayReturningJsonWithVector()
    {
        const string sql = """
            CREATE TABLE dbo.T (V VECTOR(2) NOT NULL);
            SELECT CAST(t.V AS JSON), JSON_ARRAY(t.V RETURNING json) FROM dbo.T AS t;
            """;

        var findings = Scan(sql);
        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, f => f.FunctionName == "CAST");
        Assert.Contains(findings, f => f.FunctionName == "JSON_ARRAY");
    }

    [Fact]
    public void Silent_CastVectorToNvarchar()
    {
        const string sql = """
            CREATE TABLE dbo.T (V VECTOR(2) NOT NULL);
            SELECT CAST(t.V AS NVARCHAR(MAX)) FROM dbo.T AS t;
            """;

        Assert.Empty(Scan(sql));
    }
}
