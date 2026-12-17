using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.UntrustedForeignKeyRuleId)]
public abstract class JoinEliminationTableKindEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Statement, bool ParentRead);

    private static readonly Case[] Cases =
    [
        new("PlainParent", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ColumnstoreParent", "SELECT c.Id FROM dbo.KColumnstoreChild AS c JOIN dbo.KColumnstoreParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("NodeParent", "SELECT c.Id FROM dbo.KNodeChild AS c JOIN dbo.KNodeParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("EdgeParent", "SELECT c.Id FROM dbo.KEdgeChild AS c JOIN dbo.KEdgeParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("MemoryOptimizedParent", "SELECT c.Id FROM dbo.KMemoryOptimizedChild AS c JOIN dbo.KMemoryOptimizedParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("TemporalParent", "SELECT c.Id FROM dbo.KTemporalChild AS c JOIN dbo.KTemporalParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintForceseek", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (FORCESEEK) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintForcescan", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (FORCESCAN) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintIndex0", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (INDEX (0)) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintIndex1", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (INDEX (1)) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintNolock", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (NOLOCK) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintTablock", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (TABLOCK) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintHoldlock", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (HOLDLOCK) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintReadpast", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (READPAST) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintUpdlock", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (UPDLOCK) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintSerializable", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (SERIALIZABLE) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ParentHintReadcommittedlock", "SELECT c.Id FROM dbo.KPlainChild AS c JOIN dbo.KPlainParent AS p WITH (READCOMMITTEDLOCK) ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ChildHintForcescan", "SELECT c.Id FROM dbo.KPlainChild AS c WITH (FORCESCAN) JOIN dbo.KPlainParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ChildHintNolock", "SELECT c.Id FROM dbo.KPlainChild AS c WITH (NOLOCK) JOIN dbo.KPlainParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ChildHintTablock", "SELECT c.Id FROM dbo.KPlainChild AS c WITH (TABLOCK) JOIN dbo.KPlainParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("ExistsParentForceseek", "SELECT c.Id FROM dbo.KPlainChild AS c WHERE EXISTS (SELECT 1 FROM dbo.KPlainParent AS p WITH (FORCESEEK) WHERE p.Id = c.P) OPTION (MAXDOP 1);", false),
        new("ExistsParentForcescan", "SELECT c.Id FROM dbo.KPlainChild AS c WHERE EXISTS (SELECT 1 FROM dbo.KPlainParent AS p WITH (FORCESCAN) WHERE p.Id = c.P) OPTION (MAXDOP 1);", false),
        new("ExistsParentIndex1", "SELECT c.Id FROM dbo.KPlainChild AS c WHERE EXISTS (SELECT 1 FROM dbo.KPlainParent AS p WITH (INDEX (1)) WHERE p.Id = c.P) OPTION (MAXDOP 1);", false),
        new("ExistsParentNolock", "SELECT c.Id FROM dbo.KPlainChild AS c WHERE EXISTS (SELECT 1 FROM dbo.KPlainParent AS p WITH (NOLOCK) WHERE p.Id = c.P) OPTION (MAXDOP 1);", false),
        new("ExistsParentHoldlock", "SELECT c.Id FROM dbo.KPlainChild AS c WHERE EXISTS (SELECT 1 FROM dbo.KPlainParent AS p WITH (HOLDLOCK) WHERE p.Id = c.P) OPTION (MAXDOP 1);", false),
        new("ExistsChildForcescan", "SELECT c.Id FROM dbo.KPlainChild AS c WITH (FORCESCAN) WHERE EXISTS (SELECT 1 FROM dbo.KPlainParent AS p WHERE p.Id = c.P) OPTION (MAXDOP 1);", false),
        new("ExistsChildNolock", "SELECT c.Id FROM dbo.KPlainChild AS c WITH (NOLOCK) WHERE EXISTS (SELECT 1 FROM dbo.KPlainParent AS p WHERE p.Id = c.P) OPTION (MAXDOP 1);", false),
        new("InParentForceseek", "SELECT c.Id FROM dbo.KPlainChild AS c WHERE c.P IN (SELECT p.Id FROM dbo.KPlainParent AS p WITH (FORCESEEK)) OPTION (MAXDOP 1);", false),
        new("InParentForcescan", "SELECT c.Id FROM dbo.KPlainChild AS c WHERE c.P IN (SELECT p.Id FROM dbo.KPlainParent AS p WITH (FORCESCAN)) OPTION (MAXDOP 1);", false),
        new("InParentNolock", "SELECT c.Id FROM dbo.KPlainChild AS c WHERE c.P IN (SELECT p.Id FROM dbo.KPlainParent AS p WITH (NOLOCK)) OPTION (MAXDOP 1);", false),
        new("ExistsPlain", "SELECT c.Id FROM dbo.KPlainChild AS c WHERE EXISTS (SELECT 1 FROM dbo.KPlainParent AS p WHERE p.Id = c.P) OPTION (MAXDOP 1);", false),
        new("InPlain", "SELECT c.Id FROM dbo.KPlainChild AS c WHERE c.P IN (SELECT p.Id FROM dbo.KPlainParent AS p) OPTION (MAXDOP 1);", false),
    ];

    protected override string Ddl =>
        """
        DECLARE @dataDir NVARCHAR(260) = (
            SELECT LEFT(physical_name, LEN(physical_name) - CHARINDEX('/', REVERSE(physical_name)) + 1)
            FROM sys.master_files WHERE database_id = DB_ID() AND file_id = 1);
        DECLARE @sql NVARCHAR(MAX) = N'
            ALTER DATABASE CURRENT ADD FILEGROUP MemoryOptimizedFg CONTAINS MEMORY_OPTIMIZED_DATA;
            ALTER DATABASE CURRENT ADD FILE (name=''MemoryOptimizedFile'', filename=''' + @dataDir + N'memopt_kind_oracle'') TO FILEGROUP MemoryOptimizedFg;';
        EXEC sp_executesql @sql;
        GO
        CREATE TABLE dbo.KPlainParent (Id INT NOT NULL PRIMARY KEY, V INT NULL);
        GO
        CREATE TABLE dbo.KPlainChild (Id INT NOT NULL PRIMARY KEY, P INT NOT NULL CONSTRAINT FK_KPlain FOREIGN KEY REFERENCES dbo.KPlainParent (Id));
        GO
        CREATE TABLE dbo.KColumnstoreParent (Id INT NOT NULL PRIMARY KEY NONCLUSTERED, V INT NULL, INDEX cci CLUSTERED COLUMNSTORE);
        GO
        CREATE TABLE dbo.KColumnstoreChild (Id INT NOT NULL PRIMARY KEY, P INT NOT NULL CONSTRAINT FK_KColumnstore FOREIGN KEY REFERENCES dbo.KColumnstoreParent (Id));
        GO
        CREATE TABLE dbo.KNodeParent (Id INT NOT NULL PRIMARY KEY, V INT NULL) AS NODE;
        GO
        CREATE TABLE dbo.KNodeChild (Id INT NOT NULL PRIMARY KEY, P INT NOT NULL CONSTRAINT FK_KNode FOREIGN KEY REFERENCES dbo.KNodeParent (Id));
        GO
        CREATE TABLE dbo.KEdgeParent (Id INT NOT NULL PRIMARY KEY, V INT NULL) AS EDGE;
        GO
        CREATE TABLE dbo.KEdgeChild (Id INT NOT NULL PRIMARY KEY, P INT NOT NULL CONSTRAINT FK_KEdge FOREIGN KEY REFERENCES dbo.KEdgeParent (Id));
        GO
        CREATE TABLE dbo.KMemoryOptimizedParent (Id INT NOT NULL PRIMARY KEY NONCLUSTERED, V INT NULL) WITH (MEMORY_OPTIMIZED = ON);
        GO
        CREATE TABLE dbo.KMemoryOptimizedChild (Id INT NOT NULL PRIMARY KEY NONCLUSTERED, P INT NOT NULL CONSTRAINT FK_KMemoryOptimized FOREIGN KEY REFERENCES dbo.KMemoryOptimizedParent (Id)) WITH (MEMORY_OPTIMIZED = ON);
        GO
        CREATE TABLE dbo.KTemporalParent (Id INT NOT NULL PRIMARY KEY, V INT NULL, ValidFrom DATETIME2 GENERATED ALWAYS AS ROW START HIDDEN NOT NULL, ValidTo DATETIME2 GENERATED ALWAYS AS ROW END HIDDEN NOT NULL, PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo)) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.KTemporalParentHistory));
        GO
        CREATE TABLE dbo.KTemporalChild (Id INT NOT NULL PRIMARY KEY, P INT NOT NULL CONSTRAINT FK_KTemporal FOREIGN KEY REFERENCES dbo.KTemporalParent (Id));
        GO
        """;

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ModelKeepsTheParentExactlyWhereTheEngineKeepsItAcrossTableKindsAndHints(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var plan = await PlanInSessionAsync(string.Empty, match.Statement);
        var engineReadsParent = plan.Descendants().Any(e => e.Name.LocalName == "Object" && ((string?)e.Attribute("Table"))?.Contains("Parent", StringComparison.Ordinal) == true);

        var liveCatalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();

        Assert.Equal(match.ParentRead, engineReadsParent);
        Assert.Equal(match.ParentRead, ModelKeepsJoin(liveCatalog, match.Statement));
    }

    [Fact]
    public async Task ModelDeclinesATemporalClauseBecauseTheEngineReadsTheHistoryTableToo()
    {
        const string statement = "SELECT c.Id FROM dbo.KTemporalChild AS c JOIN dbo.KTemporalParent FOR SYSTEM_TIME ALL AS p ON p.Id = c.P OPTION (MAXDOP 1);";

        var plan = await PlanInSessionAsync(string.Empty, statement);
        var engineReadsHistory = plan.Descendants().Any(e => e.Name.LocalName == "Object" && ((string?)e.Attribute("Table"))?.Contains("ParentHistory", StringComparison.Ordinal) == true);
        Assert.True(engineReadsHistory);

        var liveCatalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var parsed = SqlScriptParser.ParseText("oracle.sql", statement);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(
            select, liveCatalog, CardinalityModelOptions.New(liveCatalog.CompatibilityLevel ?? 170), CostModelContext.From(liveCatalog, statementMaxDop: 1));
        Assert.Null(result.Plan);
    }

    private static bool ModelKeepsJoin(DatabaseCatalog catalog, string sql)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var statement = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(
            statement, catalog, CardinalityModelOptions.New(catalog.CompatibilityLevel ?? 170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.True(result.Plan is not null, result.UnmodeledReason ?? string.Empty);
        return CountLeaves(result.Plan!) > 1;
    }

    private static int CountLeaves(PhysicalPlanNode node) =>
        node.Children.Count == 0 ? 1 : node.Children.Sum(CountLeaves);
}

public sealed class JoinEliminationTableKindOnDockerTests : JoinEliminationTableKindEngineAgreementTests
{
}

public sealed class JoinEliminationTableKindOnLatestTests : JoinEliminationTableKindEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
