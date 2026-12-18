using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class ForXmlAutoMissingOrderScannerTests
{
    private static IReadOnlyList<ForXmlAutoMissingOrderFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        return ForXmlAutoMissingOrderScanner.Scan(result, catalog);
    }

    [Fact]
    public void Fires_ForXmlAuto_WithoutOrderBy()
    {
        const string sql = """
            CREATE TABLE dbo.T (Id INT NOT NULL, Name VARCHAR(20) NOT NULL);
            SELECT t.Name FROM dbo.T AS t FOR XML AUTO;
            """;

        var finding = Assert.Single(Scan(sql));
        Assert.Equal("dbo.T", finding.TableQualifiedName);
        Assert.Equal("Name", finding.ColumnName);
    }

    [Fact]
    public void Silent_ForXmlAuto_WithOrderBy()
    {
        const string sql = """
            CREATE TABLE dbo.T (Id INT NOT NULL, Name VARCHAR(20) NOT NULL);
            SELECT t.Name FROM dbo.T AS t ORDER BY t.Name FOR XML AUTO;
            """;

        Assert.Empty(Scan(sql));
    }
}
