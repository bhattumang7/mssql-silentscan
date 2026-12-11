using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Predicates;

public sealed class ExecResultSetsShapeCandidateScannerTests
{
    [Fact]
    public void Scan_WithResultSetsAsTypeAndAsObject_ExtractsDeclaredColumns()
    {
        var parseResult = SqlScriptParser.ParseText(
            "test.sql",
            """
            CREATE TYPE dbo.OutShape AS TABLE (Id INT NOT NULL, Label NVARCHAR(20) NULL);
            GO
            CREATE PROCEDURE dbo.InnerProc AS SELECT 1 AS Id, N'a' AS Label;
            GO
            CREATE PROCEDURE dbo.Caller AS
            BEGIN
                EXEC dbo.InnerProc WITH RESULT SETS (AS TYPE dbo.OutShape);
            END
            GO
            """);
        Assert.False(parseResult.HasErrors, string.Join("; ", parseResult.Errors.Select(e => e.Message)));

        var catalog = CatalogBuilder.Build([parseResult]);
        var candidates = ExecResultSetsShapeCandidateScanner.Scan(parseResult, catalog);

        var candidate = Assert.Single(candidates);
        Assert.Equal("dbo.InnerProc", candidate.ExecutedProcQualifiedName);
        Assert.Equal(2, candidate.DeclaredColumns.Count);
        Assert.Equal("Id", candidate.DeclaredColumns[0].Name);
        Assert.Equal(SqlTypeCategory.Int, candidate.DeclaredColumns[0].Type.Category);
        Assert.Equal("Label", candidate.DeclaredColumns[1].Name);
        Assert.Equal(SqlTypeCategory.NVarChar, candidate.DeclaredColumns[1].Type.Category);
        Assert.Equal(20, candidate.DeclaredColumns[1].Type.Length);
    }
}
