using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Predicates;

public sealed class WindowPartitionVariableScannerTests
{
    private const string Window = "ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY HappenedAt) AS Position";

    private static CatalogColumn Col(string name) =>
        new(name, new SqlType(SqlTypeCategory.Int), IsNullable: false, IsIdentity: false, IsComputed: false, IsPersisted: false);

    private static DatabaseCatalog Catalog(int? level = 150, bool indexed = true, bool disabled = false)
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = level };
        var indexes = new List<CatalogIndex> { new("PK_Events", CatalogIndexKind.PrimaryKey, IsUnique: true, KeyColumns: ["EventId"], IncludedColumns: []) };
        if (indexed)
        {
            indexes.Add(new("IX_Account", CatalogIndexKind.Index, IsUnique: false, KeyColumns: ["AccountId"], IncludedColumns: [], IsDisabled: disabled));
        }

        catalog.AddOrReplace(new CatalogTable(
            "dbo", "Events", CatalogTableKind.Table, [Col("EventId"), Col("AccountId"), Col("Other"), Col("HappenedAt")], indexes, SourcePath: "dbo.Events", SourceLine: 1));
        return catalog;
    }

    private static IReadOnlyList<WindowPartitionVariableFinding> Scan(string sql, DatabaseCatalog? catalog = null)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return WindowPartitionVariableScanner.Scan(result, catalog ?? Catalog());
    }

    private static string Derived(string filter, string windows = Window, string tail = "") =>
        $"DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, Other, {windows} FROM dbo.Events) AS n WHERE {filter} AND n.Position = 1{tail};";

    [Fact]
    public void VariableOnThePartitionColumn_FiresWithTheIndexAndLevel()
    {
        var finding = Assert.Single(Scan(Derived("n.AccountId = @a")));

        Assert.Equal("dbo.Events", finding.TableQualifiedName);
        Assert.Equal("AccountId", finding.PartitionColumn);
        Assert.Equal("IX_Account", finding.IndexName);
        Assert.Equal("@a", finding.VariableName);
        Assert.Equal(150, finding.CompatibilityLevel);
    }

    [Fact]
    public void CteAndVariableOnTheLeft_Fire()
    {
        Assert.Single(Scan($"DECLARE @a INT = 7; WITH n AS (SELECT EventId, AccountId, {Window} FROM dbo.Events) SELECT EventId FROM n WHERE @a = AccountId AND Position = 1;"));
    }

    [Theory]
    [InlineData("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, {W} FROM dbo.Events) AS n CROSS JOIN (SELECT 1 AS J) AS m WHERE n.AccountId = @a AND n.Position = 1;")]
    [InlineData("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT 1 AS J) AS m CROSS JOIN (SELECT EventId, AccountId, {W} FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1;")]
    [InlineData("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, {W} FROM dbo.Events CROSS JOIN (SELECT 1 AS J) AS m) AS n WHERE n.AccountId = @a AND n.Position = 1;")]
    [InlineData("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, {W} FROM dbo.Events CROSS JOIN (SELECT 1 AS J) AS m) AS n CROSS JOIN (SELECT 'x' AS K) AS o WHERE n.AccountId = @a AND n.Position = 1;")]
    [InlineData("DECLARE @a INT = 7; WITH n AS (SELECT EventId, AccountId, {W} FROM dbo.Events) SELECT n.EventId FROM n CROSS JOIN (SELECT 1 AS J) AS m WHERE n.AccountId = @a AND n.Position = 1;")]
    public void CrossJoinToAConstantRow_StillFires(string template)
    {
        var finding = Assert.Single(Scan(template.Replace("{W}", Window, StringComparison.Ordinal)));

        Assert.Equal("dbo.Events", finding.TableQualifiedName);
        Assert.Equal("AccountId", finding.PartitionColumn);
    }

    [Theory]
    [InlineData("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, {W} FROM dbo.Events) AS n CROSS JOIN dbo.Events AS e WHERE n.AccountId = @a AND n.Position = 1;")]
    [InlineData("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, {W} FROM dbo.Events) AS n CROSS JOIN (SELECT 1 AS J WHERE 1 = 0) AS m WHERE n.AccountId = @a AND n.Position = 1;")]
    [InlineData("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, {W} FROM dbo.Events) AS n CROSS JOIN (SELECT TOP (0) 1 AS J) AS m WHERE n.AccountId = @a AND n.Position = 1;")]
    [InlineData("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, {W} FROM dbo.Events) AS n INNER JOIN (SELECT 1 AS J) AS m ON 1 = 1 WHERE n.AccountId = @a AND n.Position = 1;")]
    [InlineData("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, {W} FROM dbo.Events) AS n CROSS JOIN (SELECT 7 AS AccountId) AS m WHERE m.AccountId = @a AND n.Position = 1;")]
    [InlineData("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, {W} FROM dbo.Events CROSS JOIN dbo.Plain AS p) AS n WHERE n.AccountId = @a AND n.Position = 1;")]
    public void JoinThatIsNotAConstantRowCrossJoin_StaysSilent(string template)
    {
        Assert.Empty(Scan(template.Replace("{W}", Window, StringComparison.Ordinal)));
    }

    [Fact]
    public void CompatibilityHintOverridesTheDatabaseLevelInBothDirections()
    {
        Assert.Empty(Scan(Derived("n.AccountId = @a", tail: " OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))")));
        var finding = Assert.Single(Scan(Derived("n.AccountId = @a", tail: " OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140'))"), Catalog(170)));
        Assert.Equal(140, finding.CompatibilityLevel);
    }

    [Theory]
    [InlineData("n.AccountId = 7")]
    [InlineData("n.Other = @a")]
    [InlineData("n.AccountId = @a OR n.Other = 1")]
    [InlineData("n.AccountId > @a")]
    [InlineData("n.AccountId = @a + 1")]
    public void FiltersThatAreNotAnEqualityOfThePartitionColumnWithAVariable_StaySilent(string filter)
    {
        Assert.Empty(Scan(Derived(filter)));
    }

    [Fact]
    public void WindowOutputTheOuterQueryNeverReads_StaysSilent()
    {
        Assert.Empty(Scan("DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, " + Window + " FROM dbo.Events) AS n WHERE n.AccountId = @a;"));
    }

    [Fact]
    public void FilterBesideAnOtherConjunct_StillFires()
    {
        Assert.Single(Scan(Derived("n.Position = 1 AND n.AccountId = @a")));
    }

    [Theory]
    [InlineData("OPTION (RECOMPILE)")]
    [InlineData("OPTION (TABLE HINT(n, FORCESCAN))")]
    public void StatementOptions_StaySilent(string option)
    {
        Assert.Empty(Scan(Derived("n.AccountId = @a", tail: " " + option)));
    }

    [Theory]
    [InlineData("OPTION (USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES'))")]
    [InlineData("OPTION (QUERYTRACEON 4199)")]
    [InlineData("OPTION (MAXDOP 1, USE HINT('enable_query_optimizer_hotfixes'))")]
    public void StatementThatEnablesTheOptimizerHotfixes_StaysSilent(string option)
    {
        Assert.Empty(Scan(Derived("n.AccountId = @a", tail: " " + option)));
    }

    [Theory]
    [InlineData("WITH (NOLOCK)")]
    [InlineData("WITH (READUNCOMMITTED)")]
    public void TableHintThatDoesNotChooseTheAccessPath_StillFires(string hint)
    {
        Assert.Single(Scan($"DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, Other, {Window} FROM dbo.Events {hint}) AS n WHERE n.AccountId = @a AND n.Position = 1;"));    }

    [Theory]
    [InlineData("WITH (FORCESCAN)")]
    [InlineData("WITH (FORCESEEK)")]
    [InlineData("WITH (INDEX(IX_Account))")]
    public void TableHintThatChoosesTheAccessPath_StaysSilent(string hint)
    {
        Assert.Empty(Scan($"DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, Other, {Window} FROM dbo.Events {hint}) AS n WHERE n.AccountId = @a AND n.Position = 1;"));
    }

    [Fact]
    public void OtherTraceFlagOrHint_StillFires()
    {
        Assert.Single(Scan(Derived("n.AccountId = @a", tail: " OPTION (QUERYTRACEON 9481)")));
        Assert.Single(Scan(Derived("n.AccountId = @a", tail: " OPTION (USE HINT('DISABLE_PARAMETER_SNIFFING'))")));
    }

    [Fact]
    public void DatabaseWithTheOptimizerHotfixesOn_StaysSilent()
    {
        var catalog = Catalog();
        catalog.QueryOptimizerHotfixesEnabled = true;

        Assert.Empty(Scan(Derived("n.AccountId = @a"), catalog));
    }

    [Theory]
    [InlineData("NTILE(4) OVER (PARTITION BY AccountId ORDER BY HappenedAt)")]
    [InlineData("RANK() OVER (PARTITION BY AccountId ORDER BY HappenedAt)")]
    [InlineData("DENSE_RANK() OVER (PARTITION BY AccountId ORDER BY HappenedAt)")]
    public void EveryRankingWindowFunction_Fires(string window)
    {
        Assert.Single(Scan(Derived("n.AccountId = @a", window + " AS Position")));
    }

    [Fact]
    public void LevelUnknownOrHigh_StaysSilent()
    {
        Assert.Empty(Scan(Derived("n.AccountId = @a"), Catalog(160)));
        Assert.Empty(Scan(Derived("n.AccountId = @a"), Catalog(level: null)));
    }

    [Fact]
    public void NoUsableIndexOnThePartitionColumn_StaysSilent()
    {
        Assert.Empty(Scan(Derived("n.AccountId = @a"), Catalog(indexed: false)));
        Assert.Empty(Scan(Derived("n.AccountId = @a"), Catalog(disabled: true)));
    }

    [Fact]
    public void ASecondWindowWithAnotherPartition_StaysSilent()
    {
        var windows = Window + ", RANK() OVER (PARTITION BY Other ORDER BY HappenedAt) AS Rk";

        Assert.Empty(Scan(Derived("n.AccountId = @a AND n.Rk = 1", windows)));
        Assert.Single(Scan(Derived("n.AccountId = @a", windows)));
    }

    [Fact]
    public void ASecondWindowWithTheSamePartition_Fires()
    {
        var windows = Window + ", RANK() OVER (PARTITION BY AccountId ORDER BY Other) AS Rk";

        Assert.Single(Scan(Derived("n.AccountId = @a AND n.Rk = 1", windows)));
    }

    [Fact]
    public void FilterInsideTheDerivedTable_StaysSilent()
    {
        Assert.Empty(Scan($"DECLARE @a INT = 7; SELECT n.EventId FROM (SELECT EventId, AccountId, {Window} FROM dbo.Events WHERE AccountId = @a) AS n;"));
    }

    [Fact]
    public void DerivedTableWithGroupingOrTop_StaysSilent()
    {
        Assert.Empty(Scan($"DECLARE @a INT = 7; SELECT n.AccountId FROM (SELECT TOP (10) AccountId, {Window} FROM dbo.Events) AS n WHERE n.AccountId = @a;"));
    }

    [Fact]
    public void ProcedureParameter_Fires()
    {
        var sql = $"""
            CREATE TABLE dbo.Events (EventId INT NOT NULL PRIMARY KEY, AccountId INT NOT NULL, HappenedAt DATETIME NOT NULL);
            CREATE INDEX IX_Account ON dbo.Events (AccountId);
            GO
            CREATE PROCEDURE dbo.P @a INT AS SELECT n.EventId FROM (SELECT EventId, AccountId, {Window} FROM dbo.Events) AS n WHERE n.AccountId = @a AND n.Position = 1;
            """;
        var parsed = SqlScriptParser.ParseText("test.sql", sql);
        var catalog = CatalogBuilder.Build([parsed]);
        catalog.CompatibilityLevel = 150;

        Assert.Single(WindowPartitionVariableScanner.Scan(parsed, catalog));
    }
}
