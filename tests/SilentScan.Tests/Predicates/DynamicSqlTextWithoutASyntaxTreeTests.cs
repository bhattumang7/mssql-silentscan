using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Predicates.DynamicSqlValue;

namespace SilentScan.Tests.Predicates;

public sealed class DynamicSqlTextWithoutASyntaxTreeTests
{
    [Theory]
    [InlineData("N'SET @=w,'")]
    [InlineData("N'SET @=w, ' + @Extra")]
    public void DynamicTextThatYieldsNoSyntaxTree_IsReportedAsUnanalyzed_NotACrash(string text)
    {
        var parseResult = SqlScriptParser.ParseText(
            "app.sql",
            $"CREATE TABLE dbo.T (Col VARCHAR(10) NULL);\nGO\nCREATE PROCEDURE dbo.P @Extra NVARCHAR(100) AS BEGIN DECLARE @sql NVARCHAR(MAX) = {text}; EXEC(@sql); END\n");
        Assert.False(parseResult.HasErrors, string.Join("; ", parseResult.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parseResult]);
        catalog.CallerDefaultSchemas = ["dbo"];
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);
        var extraction = DynamicSqlScannerV2.Scan(parseResult, callGraph: new ProcCallGraph([]));

        var result = DynamicSqlPipeline.Analyze(extraction.AnalyzableScripts, catalog, lineage);

        Assert.NotEmpty(extraction.Findings.Concat(result.Findings));
    }
}
