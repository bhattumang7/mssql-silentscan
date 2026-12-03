using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class PartitionEliminationLostScannerTests
{
    private const string Ddl = """
        CREATE TABLE dbo.R (K INT NOT NULL, V INT NOT NULL);
        CREATE TABLE dbo.O (P INT NOT NULL, K INT NOT NULL);
        CREATE TABLE dbo.H (K INT NOT NULL, V INT NOT NULL);
        CREATE TABLE dbo.Single (K INT NOT NULL, V INT NOT NULL);
        CREATE TABLE dbo.Mixed (K INT NOT NULL, V INT NOT NULL);
        CREATE TABLE dbo.D (D DATETIME NOT NULL, V INT NOT NULL);
        """;

    private static DatabaseCatalog Catalog(Func<CatalogTable, CatalogTable>? adjust = null)
    {
        var parsed = SqlScriptParser.ParseText("schema.sql", Ddl);
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        catalog.AddPartitionFunctionSignature("PsRight", new PartitionFunctionSignature("PfRight", true, "int", ["10", "20", "30"]));
        catalog.AddPartitionFunctionSignature("PsOne", new PartitionFunctionSignature("PfOne", true, "int", []));
        catalog.AddPartitionFunctionSignature("PsDate", new PartitionFunctionSignature("PfDate", true, "datetime", ["2020-01-01", "2021-01-01"]));
        catalog.AddOrReplace(Partitioned(catalog.Find("dbo.R")!, "PsRight", "K", withClusteredIndex: true));
        catalog.AddOrReplace(Partitioned(catalog.Find("dbo.O")!, "PsRight", "P", withClusteredIndex: true));
        catalog.AddOrReplace(Partitioned(catalog.Find("dbo.H")!, "PsRight", "K", withClusteredIndex: false));
        catalog.AddOrReplace(Partitioned(catalog.Find("dbo.Single")!, "PsOne", "K", withClusteredIndex: true));
        catalog.AddOrReplace(Partitioned(catalog.Find("dbo.D")!, "PsDate", "D", withClusteredIndex: true));
        var mixed = Partitioned(catalog.Find("dbo.Mixed")!, "PsRight", "K", withClusteredIndex: true);
        catalog.AddOrReplace(mixed with { Indexes = [.. mixed.Indexes, new CatalogIndex("IX_Mixed_V", CatalogIndexKind.Index, false, ["V"], [])] });
        if (adjust is not null)
        {
            catalog.AddOrReplace(adjust(catalog.Find("dbo.R")!));
        }

        return catalog;
    }

    private static CatalogTable Partitioned(CatalogTable table, string scheme, string column, bool withClusteredIndex) =>
        table with
        {
            PartitionSchemeName = scheme,
            PartitioningColumnName = column,
            Indexes = withClusteredIndex
                ? [new CatalogIndex("CX_" + table.Name, CatalogIndexKind.Index, false, [column], [], IsClustered: true, PartitionSchemeName: scheme, PartitioningColumnName: column)]
                : [],
        };

    private static IReadOnlyList<SargabilityFinding> Scan(string sql, Func<CatalogTable, CatalogTable>? adjust = null)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = Catalog(adjust);
        var lineage = LineageResolver.Resolve(catalog, [result]);
        return [.. NonSargablePredicateScanner.Scan(result, catalog, lineage).Where(f => f.Kind == SargabilityFindingKind.PartitionEliminationLost)];
    }

    [Theory]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15;", "ABS(K)")]
    [InlineData("SELECT V FROM dbo.R WHERE K + 0 = 15;", "K + 0")]
    [InlineData("SELECT V FROM dbo.R WHERE CAST(K AS BIGINT) = 15;", "CAST(K AS BIGINT)")]
    [InlineData("SELECT V FROM dbo.D WHERE CAST(D AS DATE) = '20200101';", "CAST(D AS DATE)")]
    [InlineData("SELECT V FROM dbo.D WHERE DATEADD(DAY, 1, D) >= '20210101';", "DATEADD(DAY, 1, D)")]
    [InlineData("SELECT V FROM dbo.R WHERE K * 1 BETWEEN 12 AND 18;", "K * 1")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) IN (5, 25);", "ABS(K)")]
    [InlineData("SELECT V FROM dbo.R WHERE CAST(K AS VARCHAR(10)) = '15';", "CAST(K AS VARCHAR(10))")]
    [InlineData("SELECT V FROM dbo.R AS r WHERE ABS(r.K) = 15;", "ABS(r.K)")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = @p;", "ABS(K)")]
    [InlineData("SELECT V FROM dbo.H WHERE ABS(K) = 15;", "ABS(K)")]
    [InlineData("SELECT V FROM dbo.D WHERE YEAR(D) = 2020;", "YEAR(D)")]
    [InlineData("UPDATE dbo.R SET V = 1 WHERE ABS(K) = 15;", "ABS(K)")]
    [InlineData("DELETE FROM dbo.R WHERE ABS(K) = 15;", "ABS(K)")]
    public void WrappedPartitioningColumn_Fires(string sql, string wrapper)
    {
        var finding = Assert.Single(Scan(sql));

        Assert.Equal(wrapper, finding.PredicateFragmentText);
        Assert.True(finding.ColumnName is "K" or "D");
        Assert.NotNull(finding.TableQualifiedName);
    }

    [Theory]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K = @b;", "@b", "bigint")]
    [InlineData("DECLARE @n DECIMAL(9, 2) = 15; SELECT V FROM dbo.R WHERE K = @n;", "@n", "decimal")]
    [InlineData("DECLARE @d DATETIME2 = '20200615'; SELECT V FROM dbo.D WHERE D = @d;", "@d", "datetime2")]
    [InlineData("DECLARE @p INT = 15; SELECT V FROM dbo.R WHERE K = CAST(@p AS BIGINT);", "CAST(@p AS BIGINT)", "bigint")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE @b <= K;", "@b", "bigint")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K = @b OR K = 25;", "@b", "bigint")]
    [InlineData("DECLARE @f FLOAT = 15; UPDATE dbo.R SET V = 1 WHERE K = @f;", "@f", "float")]
    public void ColumnConvertedByTheOtherSide_Fires(string sql, string operand, string convertedTo)
    {
        var finding = Assert.Single(Scan(sql));

        Assert.Equal(operand, finding.PredicateFragmentText);
        Assert.Equal(PartitionEliminationDetail.ImplicitConversionPrefix + convertedTo, finding.Detail);
    }

    [Fact]
    public void ColumnConvertedInBothBounds_FiresOncePerBound()
    {
        var findings = Scan("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K >= @b AND K < @b + 10;");

        Assert.Equal(["@b", "@b + 10"], findings.Select(f => f.PredicateFragmentText).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 OR ABS(K) = 25;", 2, "ABS(K)")]
    [InlineData("SELECT V FROM dbo.R WHERE K = 15 OR ABS(K) = 25;", 1, "ABS(K)")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 OR K = 25;", 1, "ABS(K)")]
    [InlineData("SELECT V FROM dbo.R WHERE (ABS(K) = 15 OR K BETWEEN 30 AND 35) AND V = 2;", 1, "ABS(K)")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 OR K IN (25, 35);", 1, "ABS(K)")]
    public void WrapperBesideBareDisjunctsOfTheSameColumn_Fires(string sql, int count, string wrapper)
    {
        var findings = Scan(sql);

        Assert.Equal(count, findings.Count);
        Assert.All(findings, f => Assert.Equal(wrapper, f.PredicateFragmentText));
    }

    [Theory]
    [InlineData("DECLARE @i INT = 15; SELECT V FROM dbo.R WHERE K = @i;")]
    [InlineData("DECLARE @s SMALLINT = 15; SELECT V FROM dbo.R WHERE K = @s;")]
    [InlineData("DECLARE @s VARCHAR(10) = '15'; SELECT V FROM dbo.R WHERE K = @s;")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K = @b AND K = 15;")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K = @b AND V = 2 AND K IN (15, 25);")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K BETWEEN @b AND @b + 5;")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K IN (@b, 25);")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K <> @b;")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K = @b OPTION (RECOMPILE);")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K = @b OR V = 2;")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WHERE K = @b OR K = @b + 10;")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.Single WHERE K = @b;")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.O WHERE K = @b;")]
    [InlineData("SELECT V FROM dbo.R WHERE K = @undeclared;")]
    [InlineData("SELECT V FROM dbo.R WHERE K = 5000000000;")]
    [InlineData("SELECT V FROM dbo.R WHERE K = 15.5;")]
    [InlineData("SELECT V FROM dbo.R WHERE K = (SELECT MAX(V) FROM dbo.R);")]
    [InlineData("DECLARE @b BIGINT = 15; SELECT V FROM dbo.R WITH (FORCESCAN) WHERE K = @b;")]
    [InlineData("DECLARE @d DATETIME = '20200615'; SELECT V FROM dbo.D WHERE D = @d;")]
    [InlineData("DECLARE @d DATE = '20200615'; SELECT V FROM dbo.D WHERE D = @d;")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 OR K + 0 = 25;")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 OR V = 2;")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 OR K <> 25;")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 OR (K = 25 AND V = 2);")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 OR K = 25 OR K = V;")]
    [InlineData("SELECT V FROM dbo.R WHERE (ABS(K) = 15 OR K = 25) AND K = 5;")]
    [InlineData("SELECT V FROM dbo.R WHERE K = 15 OR K = 25;")]
    public void ConversionOrDisjunctionThatKeepsOrNeverHadElimination_IsSilent(string sql)
    {
        Assert.Empty(Scan(sql));
    }

    [Theory]
    [InlineData("SELECT V FROM dbo.R WHERE K = 15;")]
    [InlineData("SELECT V FROM dbo.R WHERE K >= 10 AND K < 20;")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 AND K = 15;")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 AND K BETWEEN 1 AND 40;")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) <> 15;")]
    [InlineData("SELECT V FROM dbo.R WHERE NOT (ABS(K) = 15);")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 OR V = 2;")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = V;")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = ABS(K);")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) IN (SELECT V FROM dbo.R);")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(V) = 15;")]
    [InlineData("SELECT P FROM dbo.O WHERE ABS(K) = 15;")]
    [InlineData("SELECT V FROM dbo.Single WHERE ABS(K) = 15;")]
    [InlineData("SELECT V FROM dbo.Mixed WHERE ABS(K) = 15;")]
    [InlineData("SELECT V FROM dbo.R WITH (FORCESCAN) WHERE ABS(K) = 15;")]
    [InlineData("SELECT V FROM dbo.R WHERE ABS(K) = 15 OPTION (TABLE HINT(dbo.R, FORCESCAN));")]
    [InlineData("SELECT V FROM dbo.R WHERE ISNULL(K, 0) >= 15;")]
    [InlineData("SELECT V FROM dbo.R WHERE CAST(K AS INT) = 15;")]
    [InlineData("SELECT V FROM dbo.R AS a JOIN dbo.R AS b ON ABS(a.K) = b.K;")]
    [InlineData("SELECT V FROM dbo.R AS a JOIN dbo.R AS b ON a.K = b.K WHERE ABS(a.K) = 15;")]
    public void PredicateThatKeepsOrNeverHadElimination_IsSilent(string sql)
    {
        Assert.Empty(Scan(sql));
    }

    [Fact]
    public void TableWithoutPartitionScheme_IsSilent()
    {
        Assert.Empty(Scan("SELECT V FROM dbo.R WHERE ABS(K) = 15;", table => table with { PartitionSchemeName = null, PartitioningColumnName = null, Indexes = [] }));
    }

    [Fact]
    public void MemoryOptimizedTable_IsSilent()
    {
        Assert.Empty(Scan("SELECT V FROM dbo.R WHERE ABS(K) = 15;", table => table with { IsMemoryOptimized = true }));
    }

    [Fact]
    public void DisabledIndexOnAnotherScheme_DoesNotBlock()
    {
        var finding = Scan(
            "SELECT V FROM dbo.R WHERE ABS(K) = 15;",
            table => table with { Indexes = [.. table.Indexes, new CatalogIndex("IX_Off", CatalogIndexKind.Index, false, ["V"], [], IsDisabled: true)] });

        Assert.Single(finding);
    }

    [Fact]
    public void Finding_CarriesTheRuleIdOfItsOwn()
    {
        var finding = Assert.Single(Scan("SELECT V FROM dbo.R WHERE ABS(K) = 15;"));

        Assert.Equal(FindingRuleIds.Tier1PartitionEliminationLostRuleId, finding.RuleId);
        Assert.Equal("ABS", finding.Detail);
    }
}
