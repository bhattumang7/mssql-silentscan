using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed partial class NonSargablePredicateScannerTests
{
    private const string SeekReachabilitySetup = """
        CREATE SCHEMA arch;
        GO
        CREATE TABLE dbo.Names (Id INT NOT NULL PRIMARY KEY, Name VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL, Other VARCHAR(20) NOT NULL);
        CREATE TABLE arch.Names (Id INT NOT NULL PRIMARY KEY, Name VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL);
        CREATE TABLE dbo.Shadow (Id INT NOT NULL PRIMARY KEY);
        CREATE TABLE dbo.ByName (Name VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL PRIMARY KEY CLUSTERED, Other VARCHAR(20) NOT NULL);
        GO
        CREATE VIEW dbo.NamesView WITH SCHEMABINDING AS SELECT Id, Name FROM dbo.Names;
        GO
        CREATE UNIQUE CLUSTERED INDEX IX_NamesView_Id ON dbo.NamesView (Id);
        GO
        CREATE INDEX IX_Names_Name ON dbo.Names(Name);
        CREATE INDEX IX_Names_Other ON dbo.Names(Other);
        CREATE INDEX IX_Names_Disabled ON dbo.Names(Name);
        ALTER INDEX IX_Names_Disabled ON dbo.Names DISABLE;
        CREATE INDEX IX_Names_Filtered ON dbo.Names(Name) WHERE Other = 'x';
        CREATE INDEX IX_Archived_Name ON arch.Names(Name);
        GO
        """;

    private static bool LikeSeekDropsMatchesFires(string statement) =>
        ScanSqlWithCatalog(SeekReachabilitySetup + "\n" + statement).Any(finding => finding.Kind == SargabilityFindingKind.LikeSeekDropsMatches);

    [Theory]
    [InlineData("", true)]
    [InlineData("WITH (FORCESEEK)", true)]
    [InlineData("WITH (NOLOCK)", true)]
    [InlineData("WITH (INDEX(IX_Names_Name))", true)]
    [InlineData("WITH (INDEX(ix_names_name))", true)]
    [InlineData("WITH (INDEX([IX_Names_Name]))", true)]
    [InlineData("WITH (INDEX(IX_Names_Name), FORCESEEK)", true)]
    [InlineData("WITH (INDEX(0))", false)]
    [InlineData("WITH (INDEX(1))", false)]
    [InlineData("WITH (INDEX(2))", false)]
    [InlineData("WITH (INDEX(IX_Names_Other))", false)]
    [InlineData("WITH (INDEX(IX_Names_Name, IX_Names_Other))", false)]
    [InlineData("WITH (INDEX(IX_Names_Disabled))", false)]
    [InlineData("WITH (INDEX(IX_Names_Filtered))", false)]
    [InlineData("WITH (INDEX(IX_Names_Missing))", false)]
    [InlineData("WITH (FORCESCAN)", false)]
    [InlineData("WITH (INDEX(IX_Names_Name), FORCESCAN)", false)]
    public void LikeSeekDropsMatches_DependsOnWhetherTheTableHintLeavesTheSeekReachable(string hint, bool fires)
    {
        Assert.Equal(fires, LikeSeekDropsMatchesFires($"SELECT Id FROM dbo.Names AS n {hint} WHERE n.Name LIKE 'a[^]';"));
    }

    [Theory]
    [InlineData("dbo.Names AS n WITH (FORCESEEK (IX_Names_Name (Name)))", true)]
    [InlineData("dbo.Names AS n WITH (FORCESEEK (IX_Names_Other (Other)))", false)]
    [InlineData("dbo.Names AS n WITH (FORCESEEK (IX_Names_Missing (Name)))", false)]
    [InlineData("dbo.Names AS n WITH (FORCESEEK (IX_Names_Disabled (Name)))", false)]
    [InlineData("dbo.Names AS n WITH (FORCESEEK (IX_Names_Filtered (Name)))", false)]
    [InlineData("dbo.Names AS n WITH (FORCESEEK, INDEX(IX_Names_Name))", true)]
    [InlineData("dbo.Names AS n WITH (FORCESEEK, INDEX(IX_Names_Other))", false)]
    [InlineData("dbo.ByName AS n WITH (INDEX(1))", true)]
    [InlineData("dbo.ByName AS n WITH (INDEX(0))", false)]
    [InlineData("dbo.ByName AS n WITH (INDEX(2))", false)]
    [InlineData("dbo.ByName AS n WITH (INDEX(1), FORCESCAN)", false)]
    [InlineData("dbo.Names AS n WITH (INDEX(1))", false)]
    [InlineData("dbo.NamesView AS n WITH (NOEXPAND)", false)]
    public void LikeSeekDropsMatches_ResolvesTheIndexAHintForcesBeforeJudgingTheSeek(string reference, bool fires)
    {
        Assert.Equal(fires, LikeSeekDropsMatchesFires($"SELECT 1 FROM {reference} WHERE n.Name LIKE 'a[^]';"));
    }

    [Theory]
    [InlineData("OPTION (TABLE HINT(s, FORCESCAN))", true)]
    [InlineData("OPTION (TABLE HINT(dbo.Shadow, FORCESCAN))", true)]
    [InlineData("OPTION (TABLE HINT(n, FORCESEEK))", true)]
    [InlineData("OPTION (TABLE HINT(n, INDEX(IX_Names_Name)))", true)]
    [InlineData("OPTION (TABLE HINT(s, INDEX(0)))", true)]
    [InlineData("OPTION (TABLE HINT(n, FORCESCAN))", false)]
    [InlineData("OPTION (TABLE HINT(n, INDEX(0)))", false)]
    [InlineData("OPTION (TABLE HINT(n, INDEX(IX_Names_Other)))", false)]
    [InlineData("OPTION (TABLE HINT(dbo.Names, FORCESCAN))", false)]
    [InlineData("OPTION (TABLE HINT(unknown_object, FORCESCAN))", false)]
    public void LikeSeekDropsMatches_AppliesAQueryTableHintOnlyToTheTableItNames(string option, bool fires)
    {
        var statement = $"SELECT n.Id FROM dbo.Names AS n JOIN dbo.Shadow AS s ON s.Id = n.Id WHERE n.Name LIKE 'a[^]' {option};";

        Assert.Equal(fires, LikeSeekDropsMatchesFires(statement));
    }

    [Theory]
    [InlineData("JOIN dbo.Shadow AS s ON s.Id = n.Id WHERE n.Name LIKE 'a[^]' OPTION (TABLE HINT(dbo.Shadow, FORCESCAN))", true)]
    [InlineData("JOIN arch.Names AS a WITH (FORCESCAN) ON a.Id = n.Id WHERE n.Name LIKE 'a[^]'", true)]
    [InlineData("JOIN arch.Names AS a WITH (INDEX(0)) ON a.Id = n.Id WHERE n.Name LIKE 'a[^]'", true)]
    [InlineData("JOIN dbo.Names AS m WITH (FORCESCAN) ON m.Id = n.Id WHERE n.Name LIKE 'a[^]'", false)]
    public void LikeSeekDropsMatches_TellsApartTablesBySchemaAndByReferenceCount(string tail, bool fires)
    {
        Assert.Equal(fires, LikeSeekDropsMatchesFires($"SELECT n.Id FROM dbo.Names AS n {tail};"));
    }

    [Fact]
    public void LikeSeekDropsMatches_ASubqueryHintDoesNotReachTheOuterTable()
    {
        Assert.True(LikeSeekDropsMatchesFires(
            "SELECT n.Id FROM dbo.Names AS n WHERE n.Name LIKE 'a[^]' AND EXISTS (SELECT 1 FROM dbo.Shadow AS s WITH (FORCESCAN) WHERE s.Id = n.Id);"));
    }

    [Theory]
    [InlineData("RIGHT(Code, 3) = 'abc'", "RIGHT")]
    [InlineData("RIGHT(Code, 3) <> 'abc'", "RIGHT")]
    [InlineData("RIGHT(Code, 3) IN ('abc', 'abd')", "RIGHT")]
    [InlineData("RIGHT(Code, 3) BETWEEN 'abc' AND 'abd'", "RIGHT")]
    [InlineData("RIGHT(Code, 3) LIKE 'ab%'", "RIGHT")]
    [InlineData("RIGHT(Code, @n) = 'abc'", "RIGHT")]
    [InlineData("'abc' = RIGHT(Code, 3)", "RIGHT")]
    [InlineData("RIGHT(LTRIM(Code), 3) = 'abc'", "RIGHT")]
    [InlineData("LEFT(Code, 3) IN ('abc', 'abd')", "LEFT")]
    [InlineData("LEFT(Code, 3) BETWEEN 'abc' AND 'abd'", "LEFT")]
    [InlineData("LEFT(Code, 3) LIKE 'ab%'", "LEFT")]
    [InlineData("LEFT(Code, @n) = 'abc'", "LEFT")]
    [InlineData("LEFT(Code, 1 + 2) = 'abc'", "LEFT")]
    public void LeftOrRightWrappingAnIndexedColumn_ReportsTheWrappedColumn(string predicate, string function)
    {
        var finding = Assert.Single(ScanSqlWithCatalog(LeftRightSetup + $"SELECT Id FROM dbo.Codes WHERE {predicate};"));

        Assert.Equal(SargabilityFindingKind.FunctionWrappedColumn, finding.Kind);
        Assert.Equal("Code", finding.ColumnName);
        Assert.Equal(function, finding.Detail);
        Assert.True(finding.Indexed);
    }

    [Theory]
    [InlineData("LEFT(Code, 3) = 'abc'", SargabilityFindingKind.CharindexOrLeftOnColumn)]
    [InlineData("LEFT(Code, 3) = 'abc' AND Id > 0", SargabilityFindingKind.CharindexOrLeftOnColumn)]
    [InlineData("LEFT(Code, 3) <> 'abc'", SargabilityFindingKind.CharindexOrLeftOnColumn)]
    public void LeftWithAnIntegerLiteralLengthInAComparison_KeepsThePrefixMatchAdvice(string predicate, SargabilityFindingKind kind)
    {
        Assert.Equal(kind, Assert.Single(ScanSqlWithCatalog(LeftRightSetup + $"SELECT Id FROM dbo.Codes WHERE {predicate};")).Kind);
    }

    [Theory]
    [InlineData("Id = 5 AND RIGHT(Code, 3) = 'abc'")]
    [InlineData("RIGHT(@code, 3) = 'abc'")]
    [InlineData("RIGHT('abcdef', Id) = 'abc'")]
    [InlineData("RIGHT(Note, 3) = 'abc'")]
    [InlineData("Code = 'abc'")]
    [InlineData("Code LIKE 'abc%'")]
    [InlineData("RIGHT(Code, 3) = Code")]
    public void LeftOrRightPredicates_ThatAreNotAnIndexedColumnInAWrapper_StaySilent(string predicate)
    {
        Assert.DoesNotContain(
            ScanSqlWithCatalog(LeftRightSetup + $"DECLARE @code VARCHAR(20) = 'x';\nSELECT Id FROM dbo.Codes WHERE {predicate};"),
            finding => finding.Indexed == true);
    }

    private const string LeftRightSetup = """
        CREATE TABLE dbo.Codes (Id INT NOT NULL PRIMARY KEY, Code VARCHAR(20) NOT NULL, Note VARCHAR(20) NOT NULL);
        GO
        CREATE INDEX IX_Codes_Code ON dbo.Codes(Code);
        GO
        DECLARE @n INT = 3;

        """;
}
