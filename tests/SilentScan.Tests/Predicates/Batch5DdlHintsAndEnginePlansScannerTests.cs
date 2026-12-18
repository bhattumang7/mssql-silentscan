using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class Batch5DdlHintsAndEnginePlansScannerTests
{
    private static IReadOnlyList<ControlFlowRiskFinding> Scan(string sql, bool forcedParam = false, bool rcsi = false)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        catalog.IsParameterizationForced = forcedParam;
        catalog.IsReadCommittedSnapshotOn = rcsi;
        return ControlFlowRiskScanner.Scan(result, catalog);
    }

    [Theory]
    [InlineData("CREATE TABLE #P (Id INT PRIMARY KEY); CREATE TABLE #C (Id INT PRIMARY KEY, Pid INT REFERENCES #P(Id));", ControlFlowRiskFindingKind.TempTableForeignKeySkipped, true)]
    [InlineData("CREATE TABLE #C (Id INT PRIMARY KEY, Pid INT NOT NULL);", ControlFlowRiskFindingKind.TempTableForeignKeySkipped, false)]
    [InlineData("SELECT * FROM MyDb.dbo.#Stage;", ControlFlowRiskFindingKind.TempTableDbPrefixIgnored, true)]
    [InlineData("SELECT * FROM #Stage;", ControlFlowRiskFindingKind.TempTableDbPrefixIgnored, false)]
    [InlineData("SELECT * FROM dbo.A INNER LOOP JOIN dbo.B ON B.Id = A.Id INNER JOIN dbo.C ON C.Id = B.Id;", ControlFlowRiskFindingKind.LocalJoinHintForcesOrder, true)]
    [InlineData("SELECT * FROM dbo.A INNER LOOP JOIN dbo.B ON B.Id = A.Id INNER JOIN dbo.C ON C.Id = B.Id OPTION (FORCE ORDER);", ControlFlowRiskFindingKind.LocalJoinHintForcesOrder, false)]
    [InlineData("CREATE VIEW dbo.V WITH SCHEMABINDING AS SELECT 1 AS Id;\nGO\nSELECT * FROM dbo.V WITH (INDEX(IX_V));", ControlFlowRiskFindingKind.ViewIndexHintIgnored, true)]
    [InlineData("CREATE VIEW dbo.V WITH SCHEMABINDING AS SELECT 1 AS Id;\nGO\nSELECT * FROM dbo.V WITH (NOEXPAND, INDEX(IX_V));", ControlFlowRiskFindingKind.ViewIndexHintIgnored, false)]
    [InlineData("CREATE TABLE dbo.T (Id INT NOT NULL);\nGO\nALTER TABLE dbo.T REBUILD WITH (FILLFACTOR = 80);", ControlFlowRiskFindingKind.HeapRebuildIndexOptionsIgnored, true)]
    [InlineData("CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY CLUSTERED);\nGO\nALTER TABLE dbo.T REBUILD WITH (FILLFACTOR = 80);", ControlFlowRiskFindingKind.HeapRebuildIndexOptionsIgnored, false)]
    [InlineData("CREATE PARTITION FUNCTION PF (INT) AS RANGE RIGHT FOR VALUES (100, 10);", ControlFlowRiskFindingKind.PartitioningDdlWarning, true)]
    [InlineData("CREATE PARTITION FUNCTION PF (INT) AS RANGE RIGHT FOR VALUES (10, 100);", ControlFlowRiskFindingKind.PartitioningDdlWarning, false)]
    [InlineData("CREATE PARTITION FUNCTION PF (INT) AS RANGE RIGHT FOR VALUES (10, 100);\nGO\nCREATE PARTITION SCHEME PS AS PARTITION PF TO (FG1, FG2, FG3, FG4, FG5);", ControlFlowRiskFindingKind.PartitioningDdlWarning, true)]
    [InlineData("ALTER FULLTEXT INDEX ON dbo.Docs SET SEARCH PROPERTY LIST MyList WITH NO POPULATION;", ControlFlowRiskFindingKind.FullTextSilentWarning, true)]
    [InlineData("SELECT * FROM dbo.Docs WHERE CONTAINS(Body, @q) OPTION (OPTIMIZE FOR (@q UNKNOWN));", ControlFlowRiskFindingKind.FullTextSilentWarning, true)]
    [InlineData("EXEC sys.sp_invoke_external_rest_endpoint @url = N'https://example.com', @headers = N'{\"User-Agent\":\"X\"}';", ControlFlowRiskFindingKind.ExternalRestUserAgentOverwritten, true)]
    public void Batch5Rules_FireWhenConditionHolds(string sql, ControlFlowRiskFindingKind expected, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == expected));

    [Fact]
    public void AutoParamPlanGuide_And_IndexDisable_And_ReorgInTran_And_Columnstore_And_Laq_Fire()
    {
        Assert.Contains(
            Scan("EXEC sys.sp_create_plan_guide @name = N'PG', @stmt = N'SELECT 1', @type = N'SQL', @hints = N'OPTION (RECOMPILE)';", forcedParam: true),
            f => f.Kind == ControlFlowRiskFindingKind.AutoParamRecompileHintIgnored);

        Assert.DoesNotContain(
            Scan("CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT);\nGO\nCREATE NONCLUSTERED INDEX IX_T_A ON dbo.T (A);\nGO\nALTER INDEX ALL ON dbo.T REORGANIZE;"),
            f => f.Kind == ControlFlowRiskFindingKind.IndexReorganizeInUserTransaction);

        Assert.Contains(
            Scan("CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT);\nGO\nBEGIN TRAN;\nALTER INDEX PK_T ON dbo.T REORGANIZE;\nCOMMIT;"),
            f => f.Kind == ControlFlowRiskFindingKind.IndexReorganizeInUserTransaction);

        Assert.Contains(
            Scan("CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT);\nGO\nCREATE NONCLUSTERED INDEX IX_T_A ON dbo.T (A);\nGO\nALTER INDEX PK__T ON dbo.T DISABLE;\nGO\nCREATE TABLE dbo.P (Id INT NOT NULL, CONSTRAINT PK_P PRIMARY KEY CLUSTERED (Id));\nGO\nCREATE NONCLUSTERED INDEX IX_P ON dbo.P (Id);\nGO\nALTER INDEX PK_P ON dbo.P DISABLE;"),
            f => f.Kind == ControlFlowRiskFindingKind.IndexDisableCascade);

        const string csSql = """
            CREATE TABLE dbo.Fact (Id INT NOT NULL, A INT NOT NULL, B INT NOT NULL, V FLOAT NOT NULL, Txt VARCHAR(MAX) NULL, S VARCHAR(20) NULL);
            GO
            CREATE CLUSTERED COLUMNSTORE INDEX CCI_Fact ON dbo.Fact;
            GO
            SELECT SUM(DISTINCT A), SUM(V), MAX(Txt), SUM(A / 2) FROM dbo.Fact WHERE A > B AND S LIKE '%abc';
            """;
        var csFindings = Scan(csSql).Where(f => f.Kind == ControlFlowRiskFindingKind.ColumnstoreBatchPushdownDisqualifier).ToList();
        Assert.True(csFindings.Count >= 4);

        Assert.Contains(
            Scan("CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY);\nGO\nUPDATE t SET Id = 1 FROM dbo.T AS t WITH (UPDLOCK) WHERE Id = 1;", rcsi: true),
            f => f.Kind == ControlFlowRiskFindingKind.OptimizedLockingLaqDisqualified);
    }
}
