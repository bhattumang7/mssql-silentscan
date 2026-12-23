using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed partial class NonSargablePredicateScannerTests
{
    private const string UnindexedComputedSetup = """
        CREATE TABLE dbo.Rewrite (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, D DATETIME NOT NULL, CA AS CAST(A AS BIGINT), CD AS CONVERT(DATE, D));
        GO
        CREATE INDEX IX_Rewrite_A ON dbo.Rewrite (A);
        CREATE INDEX IX_Rewrite_D ON dbo.Rewrite (D);
        GO

        """;

    [Theory]
    [InlineData("SELECT Id FROM dbo.Plus WHERE B + 1 = 5;", true)]
    [InlineData("SELECT Id FROM dbo.Plus WITH (FORCESEEK) WHERE B + 1 = 5;", true)]
    [InlineData("SELECT Id FROM dbo.Plus WHERE B + 1 = 5 OPTION (RECOMPILE);", false)]
    [InlineData("SELECT Id FROM dbo.Plus WITH (INDEX(IX_Plus_Comp)) WHERE B + 1 = 5;", false)]
    [InlineData("DECLARE @v INT = 5; SELECT Id FROM dbo.Plus WHERE B + 1 = @v;", false)]
    [InlineData("CREATE PROCEDURE dbo.P AS SELECT Id FROM dbo.Plus WHERE B + 1 = 5;", false)]
    public void IndexedComputedColumnIsNotAMatchOnceTheLiteralIsParameterized(string statement, bool fires)
    {
        var sql = $"""
            CREATE TABLE dbo.Plus (Id INT NOT NULL PRIMARY KEY, B INT NOT NULL, Comp AS (B + 1) PERSISTED);
            GO
            CREATE INDEX IX_Plus_B ON dbo.Plus (B);
            CREATE INDEX IX_Plus_Comp ON dbo.Plus (Comp);
            GO
            {statement}
            """;

        Assert.Equal(fires, ScanSqlWithCatalog(sql).Count > 0);
    }

    private static IReadOnlyList<SargabilityFinding> ScanWithDeterministicComputedColumns(string sql, bool deterministic)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));

        var catalog = CatalogBuilder.Build([result]);
        foreach (var table in catalog.Tables.ToList())
        {
            catalog.AddOrReplace(table with { Columns = [.. table.Columns.Select(column => column with { IsDeterministic = column.IsComputed && deterministic })] });
        }

        return NonSargablePredicateScanner.Scan(result, catalog, LineageResolver.Resolve(catalog, [result]));
    }

    [Theory]
    [InlineData("CAST(A AS BIGINT) = 5", true)]
    [InlineData("CONVERT(BIGINT, A) = 5", true)]
    [InlineData("CONVERT(BIGINT, A, 0) = 5", true)]
    [InlineData("CAST(A AS BIGINT) = @p", true)]
    [InlineData("CAST(A AS BIGINT) > 5", true)]
    [InlineData("CAST(A AS BIGINT) BETWEEN 5 AND 9", true)]
    [InlineData("CONVERT(DATE, D) = '20240101'", true)]
    [InlineData("CAST(A AS DECIMAL(19, 0)) = 5", false)]
    [InlineData("CAST(A AS INT) = 5", false)]
    [InlineData("A = 5", false)]
    public void CastMatchingAnUnindexedComputedColumn_IsReportedOnlyWhenTheDefinitionIsTheSame(string predicate, bool fires)
    {
        var findings = ScanWithDeterministicComputedColumns(
            UnindexedComputedSetup + $"DECLARE @p BIGINT = 5;\nSELECT Id FROM dbo.Rewrite WHERE {predicate};", deterministic: true);

        Assert.Equal(fires, findings.Any(finding => finding.Kind == SargabilityFindingKind.CastOrConvertOnColumn));
    }

    [Fact]
    public void CastMatchingAnUnindexedComputedColumn_IsSilentWhenTheColumnIsNotKnownToBeDeterministic()
    {
        var findings = ScanWithDeterministicComputedColumns(
            UnindexedComputedSetup + "SELECT Id FROM dbo.Rewrite WHERE CAST(A AS BIGINT) = 5;", deterministic: false);

        Assert.DoesNotContain(findings, finding => finding.Kind == SargabilityFindingKind.CastOrConvertOnColumn);
    }

    [Theory]
    [InlineData("CREATE INDEX IX_Rewrite_CA ON dbo.Rewrite (CA);", false)]
    [InlineData("CREATE INDEX IX_Rewrite_CA ON dbo.Rewrite (A, CA);", true)]
    [InlineData("CREATE INDEX IX_Rewrite_CA ON dbo.Rewrite (CA) INCLUDE (D);", false)]
    [InlineData("CREATE INDEX IX_Rewrite_CA ON dbo.Rewrite (CA) WHERE A > 0;", false)]
    [InlineData("CREATE INDEX IX_Rewrite_CA ON dbo.Rewrite (CA); ALTER INDEX IX_Rewrite_CA ON dbo.Rewrite DISABLE;", true)]
    public void CastMatchingAComputedColumn_IsSilentOnlyWhenAUsableIndexLeadsWithIt(string index, bool fires)
    {
        var findings = ScanWithDeterministicComputedColumns(
            UnindexedComputedSetup + index + "\nGO\nSELECT Id FROM dbo.Rewrite WHERE CAST(A AS BIGINT) = 5;", deterministic: true);

        Assert.Equal(fires, findings.Any(finding => finding.Kind == SargabilityFindingKind.CastOrConvertOnColumn));
    }

    [Theory]
    [InlineData("S + 'x' = 'abx'", true)]
    [InlineData("S + 'x' = 'abx' OPTION (RECOMPILE)", false)]
    [InlineData("S + N'x' = N'abx' OPTION (RECOMPILE)", true)]
    public void ExpressionMatchingAnIndexedComputedColumn_DistinguishesNationalFromNonNationalLiterals(string predicate, bool fires)
    {
        var findings = ScanSqlWithCatalog(
            "CREATE TABLE dbo.Lit (Id INT NOT NULL PRIMARY KEY, S VARCHAR(20) NOT NULL, CL AS S + 'x');\nGO\n"
            + "CREATE INDEX IX_Lit_S ON dbo.Lit (S);\nCREATE INDEX IX_Lit_CL ON dbo.Lit (CL);\nGO\n"
            + $"SELECT Id FROM dbo.Lit WHERE {predicate};");

        Assert.Equal(fires, findings.Count > 0);
    }

    [Theory]
    [InlineData("UPPER(S COLLATE Latin1_General_CS_AS) = 'AB'", false)]
    [InlineData("UPPER(S) = 'AB'", true)]
    [InlineData("UPPER(S COLLATE Latin1_General_CI_AS) = 'AB'", true)]
    public void ExpressionMatchingAnIndexedComputedColumn_ComparesTheCollationsApplied(string predicate, bool fires)
    {
        var findings = ScanSqlWithCatalog(
            "CREATE TABLE dbo.Col (Id INT NOT NULL PRIMARY KEY, S VARCHAR(20) NOT NULL, CU AS upper(([S]) collate Latin1_General_CS_AS));\nGO\n"
            + "CREATE INDEX IX_Col_S ON dbo.Col (S);\nCREATE INDEX IX_Col_CU ON dbo.Col (CU);\nGO\n"
            + $"SELECT Id FROM dbo.Col WHERE {predicate};");

        Assert.Equal(fires, findings.Count > 0);
    }

    [Theory]
    [InlineData("UPPER(S COLLATE Latin1_General_CS_AS) = 'AB'", false)]
    [InlineData("UPPER(S) = 'AB'", true)]
    public void ExpressionMatchingAComputedColumnUnderIndexHints_ComparesTheCollationsApplied(string predicate, bool fires)
    {
        var findings = ScanSqlWithCatalog(
            "CREATE TABLE dbo.CsOnly (Id INT NOT NULL PRIMARY KEY, S VARCHAR(20) NOT NULL, CUpCs AS UPPER(S COLLATE Latin1_General_CS_AS));\nGO\n"
            + "CREATE INDEX IX_CUpCs ON dbo.CsOnly (CUpCs);\nGO\n"
            + $"CREATE PROCEDURE dbo.P AS SELECT Id FROM dbo.CsOnly WITH (FORCESEEK, INDEX(IX_CUpCs)) WHERE {predicate};");

        Assert.Equal(fires, findings.Count > 0);
    }

    [Fact]
    public void CastMatchingAnUnindexedComputedColumn_IsSilentWhenTheBaseColumnHasNoIndexToLose()
    {
        var findings = ScanWithDeterministicComputedColumns(
            "CREATE TABLE dbo.Bare (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, CA AS CAST(A AS BIGINT));\nGO\nSELECT Id FROM dbo.Bare WHERE CAST(A AS BIGINT) = 5;",
            deterministic: true);

        Assert.DoesNotContain(findings, finding => finding.Kind == SargabilityFindingKind.CastOrConvertOnColumn);
    }
}
