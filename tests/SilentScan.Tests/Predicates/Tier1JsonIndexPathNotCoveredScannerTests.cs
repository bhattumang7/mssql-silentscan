using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class Tier1JsonIndexPathNotCoveredScannerTests
{
    private const string Schema = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY CLUSTERED, D JSON NOT NULL);
        CREATE JSON INDEX IXJ ON dbo.T (D) FOR ('$.a');
        """;

    private static IReadOnlyList<SargabilityFinding> Scan(string query)
    {
        var parseResult = SqlScriptParser.ParseText("json_index.sql", $"{Schema}\nGO\n{query}");
        Assert.False(parseResult.HasErrors);
        var catalog = CatalogBuilder.Build([parseResult]);
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);
        return NonSargablePredicateScanner.Scan(parseResult, catalog, lineage);
    }

    [Fact]
    public void Char150Parameter_IsEligibleForJsonIndex_AndFlagsUncoveredPath()
    {
        var findings = Scan("CREATE PROCEDURE dbo.P @c CHAR(150) AS SELECT Id FROM dbo.T WHERE JSON_VALUE(D, '$.b') = @c;");
        var finding = Assert.Single(findings, f => f.Kind == SargabilityFindingKind.JsonIndexPathNotCovered);
        Assert.Equal("$.b", finding.Detail);
    }

    [Fact]
    public void VarChar150Parameter_Exceeds128ByteLimit_DoesNotFlagJsonIndexPathNotCovered()
    {
        var findings = Scan("CREATE PROCEDURE dbo.P @v VARCHAR(150) AS SELECT Id FROM dbo.T WHERE JSON_VALUE(D, '$.b') = @v;");
        Assert.DoesNotContain(findings, f => f.Kind == SargabilityFindingKind.JsonIndexPathNotCovered);
    }

    [Fact]
    public void ReturningVarCharComparedToNVarCharLiteral_DoesNotFlagJsonIndexPathNotCovered()
    {
        var findings = Scan("SELECT Id FROM dbo.T WHERE JSON_VALUE(D, '$.b' RETURNING VARCHAR(10)) = N'k7';");
        Assert.DoesNotContain(findings, f => f.Kind == SargabilityFindingKind.JsonIndexPathNotCovered);
    }

    [Fact]
    public void LikeWithVariablePattern_DoesNotFlagJsonIndexPathNotCovered()
    {
        var findings = Scan("CREATE PROCEDURE dbo.P @p VARCHAR(10) AS SELECT Id FROM dbo.T WHERE JSON_VALUE(D, '$.b') LIKE @p;");
        Assert.DoesNotContain(findings, f => f.Kind == SargabilityFindingKind.JsonIndexPathNotCovered);
    }

    [Fact]
    public void NotLikeWithConstantPattern_DoesNotFlagJsonIndexPathNotCovered()
    {
        var findings = Scan("SELECT Id FROM dbo.T WHERE JSON_VALUE(D, '$.b') NOT LIKE 'k%';");
        Assert.DoesNotContain(findings, f => f.Kind == SargabilityFindingKind.JsonIndexPathNotCovered);
    }

    [Fact]
    public void ReturningUtf8VarCharComparedToMultiByteLiteralExceedingBytes_DoesNotClaimIndexCoverage()
    {
        var parseResult = SqlScriptParser.ParseText("json_index.sql", $"{Schema}\nGO\nSELECT Id FROM dbo.T WHERE JSON_VALUE(D, '$.b' RETURNING VARCHAR(4)) = 'ééé';");
        Assert.False(parseResult.HasErrors);
        var catalog = CatalogBuilder.Build([parseResult]);
        catalog.DefaultCollation = new SilentScan.Core.TypeInference.Collation("Latin1_General_100_CI_AS_SC_UTF8");
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);
        var findings = NonSargablePredicateScanner.Scan(parseResult, catalog, lineage);
        Assert.DoesNotContain(findings, f => f.Kind == SargabilityFindingKind.JsonIndexPathNotCovered);
    }
}
