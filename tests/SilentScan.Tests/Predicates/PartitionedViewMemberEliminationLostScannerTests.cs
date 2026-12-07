using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class PartitionedViewMemberEliminationLostScannerTests
{
    private const string Ddl = """
        CREATE TABLE dbo.M0 (K INT NOT NULL CHECK (K BETWEEN 0 AND 9), V INT NOT NULL);
        CREATE TABLE dbo.M1 (K INT NOT NULL CHECK (K BETWEEN 10 AND 19), V INT NOT NULL);
        CREATE TABLE dbo.M2 (K INT NOT NULL CHECK (K BETWEEN 20 AND 29), V INT NOT NULL);
        CREATE TABLE dbo.M3 (K INT NOT NULL CHECK (K BETWEEN 30 AND 39), V INT NOT NULL);
        CREATE TABLE dbo.N0 (K INT NOT NULL, V INT NOT NULL);
        CREATE TABLE dbo.N1 (K INT NOT NULL, V INT NOT NULL);
        GO
        CREATE VIEW dbo.PV AS SELECT K, V FROM dbo.M0 UNION ALL SELECT K, V FROM dbo.M1 UNION ALL SELECT K, V FROM dbo.M2 UNION ALL SELECT K, V FROM dbo.M3;
        GO
        CREATE VIEW dbo.UV AS SELECT K, V FROM dbo.N0 UNION ALL SELECT K, V FROM dbo.N1;
        GO
        CREATE VIEW dbo.MV AS SELECT K, V FROM dbo.M0 UNION ALL SELECT K, V FROM dbo.N1;
        GO
        CREATE VIEW dbo.DV AS SELECT K, V FROM dbo.M0 UNION SELECT K, V FROM dbo.M1;
        GO
        CREATE VIEW dbo.SV AS SELECT * FROM dbo.M0 UNION ALL SELECT * FROM dbo.M1;
        GO
        CREATE VIEW dbo.CV AS SELECT K, V FROM dbo.M0 CROSS JOIN (SELECT 1 AS J) AS j UNION ALL SELECT K, V FROM dbo.M1 CROSS JOIN (SELECT 1 AS J) AS j UNION ALL SELECT K, V FROM dbo.M2 CROSS JOIN (SELECT 1 AS J) AS j;
        GO
        CREATE VIEW dbo.JV AS SELECT K, V FROM dbo.M0 UNION ALL SELECT m.K, m.V FROM dbo.M1 AS m JOIN dbo.M2 AS o ON o.K = m.K;
        GO
        """;

    private static IReadOnlyList<SargabilityFinding> Scan(string sql)
    {
        var schema = SqlScriptParser.ParseText("schema.sql", Ddl);
        Assert.False(schema.HasErrors, string.Join("; ", schema.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([schema]);
        for (var member = 0; member < 4; member++)
        {
            catalog.AddCheckConstraint(new CatalogCheckConstraint($"CK_M{member}", $"dbo.M{member}", IsNotTrusted: false, IsDisabled: false, $"K BETWEEN {member * 10} AND {member * 10 + 9}"));
        }

        foreach (var statement in Ddl.Split("GO", StringSplitOptions.RemoveEmptyEntries).Select(batch => batch.Trim()).Where(batch => batch.StartsWith("CREATE VIEW", StringComparison.Ordinal)))
        {
            catalog.AddViewDefinitionText(statement.Split(' ')[2], statement);
        }

        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var lineage = LineageResolver.Resolve(catalog, [schema, result]);
        return [.. NonSargablePredicateScanner.Scan(result, catalog, lineage).Where(f => f.Kind == SargabilityFindingKind.PartitionedViewMemberEliminationLost)];
    }

    [Theory]
    [InlineData("SELECT V FROM dbo.PV WHERE ABS(K) = 15;", "ABS(K)")]
    [InlineData("SELECT V FROM dbo.PV WHERE K + 0 BETWEEN 12 AND 18;", "K + 0")]
    [InlineData("SELECT V FROM dbo.PV WHERE ABS(K) IN (5, 25);", "ABS(K)")]
    [InlineData("SELECT V FROM dbo.PV AS p WHERE ABS(p.K) = 15;", "ABS(p.K)")]
    [InlineData("SELECT V FROM dbo.PV WHERE 35 < ABS(K);", "ABS(K)")]
    [InlineData("DECLARE @v INT = 15; SELECT V FROM dbo.PV WHERE ABS(K) = @v;", "ABS(K)")]
    [InlineData("SELECT V FROM dbo.PV WHERE CAST(K AS BIGINT) = 15;", "CAST(K AS BIGINT)")]
    [InlineData("SELECT V FROM dbo.MV WHERE ABS(K) = 15;", "ABS(K)")]
    [InlineData("SELECT V FROM dbo.PV CROSS JOIN (SELECT 1 AS J) AS j WHERE ABS(K) = 15;", "ABS(K)")]
    [InlineData("SELECT V FROM dbo.CV WHERE ABS(K) = 15;", "ABS(K)")]
    [InlineData("SELECT p.V FROM dbo.PV AS p CROSS JOIN (SELECT 1 AS J) AS j WHERE ABS(p.K) = 15;", "ABS(p.K)")]
    [InlineData("SELECT V FROM dbo.PV INNER JOIN dbo.N0 AS n ON n.V = PV.V WHERE ABS(PV.K) = 15;", "ABS(PV.K)")]
    public void WrappedViewColumn_Fires(string sql, string wrapper)
    {
        var finding = Assert.Single(Scan(sql));

        Assert.Equal(wrapper, finding.PredicateFragmentText);
        Assert.Equal("K", finding.ColumnName);
        Assert.StartsWith("dbo.", finding.TableQualifiedName, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT V FROM dbo.PV WHERE K = 15;")]
    [InlineData("SELECT V FROM dbo.PV WHERE ABS(K) = 15 AND K = 15;")]
    [InlineData("SELECT V FROM dbo.PV WHERE ABS(K) < 100;")]
    [InlineData("SELECT V FROM dbo.PV WHERE ABS(K) <> 15;")]
    [InlineData("SELECT V FROM dbo.PV WHERE ABS(K) = V;")]
    [InlineData("SELECT V FROM dbo.PV WHERE ABS(K) = 15 OR ABS(K) = 25;")]
    [InlineData("SELECT V FROM dbo.PV WHERE ABS(V) = 15;")]
    [InlineData("SELECT V FROM dbo.UV WHERE ABS(K) = 15;")]
    [InlineData("SELECT V FROM dbo.DV WHERE ABS(K) = 15;")]
    [InlineData("SELECT V FROM dbo.SV WHERE ABS(K) = 15;")]
    [InlineData("SELECT V FROM dbo.JV WHERE ABS(K) = 15;")]
    [InlineData("SELECT V FROM dbo.PV WHERE ABS(K) = 15.5;")]
    [InlineData("SELECT V FROM dbo.M0 WHERE ABS(K) = 15;")]
    [InlineData("SELECT V FROM dbo.PV WHERE CAST(K AS INT) = 15;")]
    public void ViewPredicateThatKeepsOrNeverHadElimination_IsSilent(string sql)
    {
        Assert.Empty(Scan(sql));
    }

    [Fact]
    public void Finding_CarriesTheRuleIdOfItsOwn()
    {
        var finding = Assert.Single(Scan("SELECT V FROM dbo.PV WHERE ABS(K) = 15;"));

        Assert.Equal(FindingRuleIds.Tier1PartitionedViewMemberEliminationLostRuleId, finding.RuleId);
        Assert.Equal("ABS", finding.Detail);
        Assert.Equal("dbo.PV", finding.TableQualifiedName);
    }
}
