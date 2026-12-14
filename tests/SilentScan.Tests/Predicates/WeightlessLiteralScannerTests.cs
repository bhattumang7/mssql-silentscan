using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Tests.Predicates;

public sealed class WeightlessLiteralScannerTests
{
    private const string Emoji = "\U0001F600";

    private static IReadOnlyList<WeightlessLiteralFinding> Scan(string ddl, string sql)
    {
        var ddlResult = SqlScriptParser.ParseText("schema.sql", ddl);
        Assert.False(ddlResult.HasErrors, string.Join("; ", ddlResult.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([ddlResult]);

        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return WeightlessLiteralScanner.Scan(result, catalog);
    }

    private static string Table(string type, string collation) =>
        $"CREATE TABLE dbo.T (Name {type} COLLATE {collation} NOT NULL);";

    private const string Legacy = "CREATE TABLE dbo.T (Name NVARCHAR(40) COLLATE Latin1_General_CI_AS NOT NULL);";

    [Theory]
    [InlineData("Name = N'{0}'", "=")]
    [InlineData("N'{0}' = Name", "=")]
    [InlineData("Name <> N'{0}'", "<>")]
    [InlineData("Name IN (N'q', N'{0}')", "IN")]
    [InlineData("Name BETWEEN N'{0}' AND N'{0}'", "BETWEEN")]
    [InlineData("Name LIKE N'{0}'", "LIKE")]
    public void SupplementaryLiteral_AgainstAVersion80Column_Fires(string predicate, string comparison)
    {
        var findings = Scan(Legacy, $"SELECT * FROM dbo.T WHERE {string.Format(System.Globalization.CultureInfo.InvariantCulture, predicate, Emoji)};");

        var finding = Assert.Single(findings);
        Assert.Equal(comparison, finding.Comparison);
        Assert.Equal("dbo.T", finding.TableQualifiedName);
        Assert.Equal("Name", finding.ColumnName);
        Assert.Equal("Latin1_General_CI_AS", finding.CollationName);
        Assert.Equal(FindingConfidence.High, finding.Confidence);
    }

    [Theory]
    [InlineData("NVARCHAR(40)", "Latin1_General_CI_AS", true)]
    [InlineData("VARCHAR(40)", "SQL_Latin1_General_CP1_CI_AS", true)]
    [InlineData("NVARCHAR(40)", "Cyrillic_General_CI_AS_KS_WS", true)]
    [InlineData("NVARCHAR(40)", "Latin1_General_100_CI_AS", false)]
    [InlineData("NVARCHAR(40)", "Latin1_General_100_CI_AS_SC", false)]
    [InlineData("NVARCHAR(40)", "Latin1_General_BIN", false)]
    [InlineData("NVARCHAR(40)", "Latin1_General_BIN2", false)]
    [InlineData("NVARCHAR(40)", "Latin1_General_100_BIN2", false)]
    [InlineData("NVARCHAR(40)", "Japanese_XJIS_140_CI_AS_VSS", false)]
    public void Collation_DecidesWhetherSupplementaryUnitsCarryWeight(string type, string collation, bool fires)
    {
        var findings = Scan(Table(type, collation), $"SELECT * FROM dbo.T WHERE Name = N'{Emoji}';");

        Assert.Equal(fires, findings.Count == 1);
    }

    [Fact]
    public void LiteralMixingWeightedAndWeightlessUnits_FiresAtMediumConfidence()
    {
        var finding = Assert.Single(Scan(Legacy, $"SELECT * FROM dbo.T WHERE Name = N'a{Emoji}';"));

        Assert.Equal(FindingConfidence.Medium, finding.Confidence);
    }

    [Theory]
    [InlineData("N'abc'")]
    [InlineData("'abc'")]
    [InlineData("N''")]
    [InlineData("N'é'")]
    public void LiteralWithOnlyWeightedUnits_DoesNotFire(string literal)
    {
        Assert.Empty(Scan(Legacy, $"SELECT * FROM dbo.T WHERE Name = {literal};"));
    }

    [Fact]
    public void BmpUnitWeightlessInVersion80ButWeightedInVersion100_DependsOnTheCollationVersion()
    {
        Assert.Single(Scan(Legacy, "SELECT * FROM dbo.T WHERE Name = N'㐀';"));
        Assert.Empty(Scan(Table("NVARCHAR(40)", "Latin1_General_100_CI_AS"), "SELECT * FROM dbo.T WHERE Name = N'㐀';"));
    }

    [Fact]
    public void ExplicitCollateOnTheColumn_ReplacesTheDeclaredCollation()
    {
        Assert.Empty(Scan(Legacy, $"SELECT * FROM dbo.T WHERE Name COLLATE Latin1_General_100_CI_AS = N'{Emoji}';"));
        Assert.Single(Scan(Table("NVARCHAR(40)", "Latin1_General_100_CI_AS"), $"SELECT * FROM dbo.T WHERE Name COLLATE Latin1_General_CI_AS = N'{Emoji}';"));
    }

    [Fact]
    public void ColumnWithoutADeclaredCollation_DoesNotFire()
    {
        Assert.Empty(Scan("CREATE TABLE dbo.T (Name NVARCHAR(40) NOT NULL);", $"SELECT * FROM dbo.T WHERE Name = N'{Emoji}';"));
    }
}
