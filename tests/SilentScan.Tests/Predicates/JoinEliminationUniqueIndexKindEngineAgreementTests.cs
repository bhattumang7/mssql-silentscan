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
public abstract class JoinEliminationUniqueIndexKindEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Statement, bool JoinKept);

    private static readonly Case[] Cases =
    [
        new("UqNotNull", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqNotNull AS p ON p.A = c.A OPTION (MAXDOP 1);", false),
        new("UqNullable", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqNullable AS p ON p.A = c.A OPTION (MAXDOP 1);", false),
        new("UqConstraintNullable", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqConstraintNullable AS p ON p.A = c.A OPTION (MAXDOP 1);", false),
        new("UqFiltered", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqFiltered AS p ON p.A = c.A OPTION (MAXDOP 1);", true),
        new("UqFilteredOnNotNullColumn", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqFilteredOnNotNullColumn AS p ON p.A = c.A OPTION (MAXDOP 1);", true),
        new("UqIgnoreDupKey", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqIgnoreDupKey AS p ON p.A = c.A OPTION (MAXDOP 1);", false),
        new("UqDisabled", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqDisabled AS p ON p.A = c.A OPTION (MAXDOP 1);", true),
        new("UqInclude", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqInclude AS p ON p.A = c.A OPTION (MAXDOP 1);", false),
        new("UqDescending", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqDescending AS p ON p.A = c.A OPTION (MAXDOP 1);", false),
        new("UqClustered", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqClustered AS p ON p.A = c.A OPTION (MAXDOP 1);", false),
        new("NonUnique", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_NonUnique AS p ON p.A = c.A OPTION (MAXDOP 1);", true),
        new("UqTwoColumns", "SELECT c.Id FROM dbo.KC AS c LEFT JOIN dbo.KP_UqTwoColumns AS p ON p.A = c.A OPTION (MAXDOP 1);", true),
    ];

    protected override string Ddl =>
        """
        CREATE TABLE dbo.KC (Id INT NOT NULL PRIMARY KEY, A INT NULL);
        GO
        CREATE TABLE dbo.KP_UqNotNull (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NOT NULL);
        GO
        CREATE UNIQUE INDEX IX_UqNotNull ON dbo.KP_UqNotNull (A);
        GO
        CREATE TABLE dbo.KP_UqNullable (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NULL);
        GO
        CREATE UNIQUE INDEX IX_UqNullable ON dbo.KP_UqNullable (A);
        GO
        CREATE TABLE dbo.KP_UqConstraintNullable (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NULL);
        GO
        ALTER TABLE dbo.KP_UqConstraintNullable ADD CONSTRAINT UQ_UqConstraintNullable UNIQUE (A);
        GO
        CREATE TABLE dbo.KP_UqFiltered (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NULL);
        GO
        CREATE UNIQUE INDEX IX_UqFiltered ON dbo.KP_UqFiltered (A) WHERE A IS NOT NULL;
        GO
        CREATE TABLE dbo.KP_UqFilteredOnNotNullColumn (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NOT NULL);
        GO
        CREATE UNIQUE INDEX IX_UqFilteredOnNotNullColumn ON dbo.KP_UqFilteredOnNotNullColumn (A) WHERE A > 0;
        GO
        CREATE TABLE dbo.KP_UqIgnoreDupKey (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NOT NULL);
        GO
        CREATE UNIQUE INDEX IX_UqIgnoreDupKey ON dbo.KP_UqIgnoreDupKey (A) WITH (IGNORE_DUP_KEY = ON);
        GO
        CREATE TABLE dbo.KP_UqDisabled (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NOT NULL);
        GO
        CREATE UNIQUE INDEX IX_UqDisabled ON dbo.KP_UqDisabled (A);
        GO
        ALTER INDEX IX_UqDisabled ON dbo.KP_UqDisabled DISABLE;
        GO
        CREATE TABLE dbo.KP_UqInclude (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NOT NULL, B INT NULL);
        GO
        CREATE UNIQUE INDEX IX_UqInclude ON dbo.KP_UqInclude (A) INCLUDE (B);
        GO
        CREATE TABLE dbo.KP_UqDescending (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NOT NULL);
        GO
        CREATE UNIQUE INDEX IX_UqDescending ON dbo.KP_UqDescending (A DESC);
        GO
        CREATE TABLE dbo.KP_UqClustered (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NOT NULL);
        GO
        CREATE UNIQUE CLUSTERED INDEX IX_UqClustered ON dbo.KP_UqClustered (A);
        GO
        CREATE TABLE dbo.KP_NonUnique (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NOT NULL);
        GO
        CREATE INDEX IX_NonUnique ON dbo.KP_NonUnique (A);
        GO
        CREATE TABLE dbo.KP_UqTwoColumns (Id INT NOT NULL IDENTITY PRIMARY KEY NONCLUSTERED, A INT NOT NULL, B INT NOT NULL);
        GO
        CREATE UNIQUE INDEX IX_UqTwoColumns ON dbo.KP_UqTwoColumns (A, B);
        GO
        GO
        INSERT INTO dbo.KP_UqNotNull (A) VALUES (1), (2), (3);
        INSERT INTO dbo.KP_UqNullable (A) VALUES (1), (2), (3);
        INSERT INTO dbo.KP_UqConstraintNullable (A) VALUES (1), (2), (3);
        INSERT INTO dbo.KP_UqFiltered (A) VALUES (1), (2), (3);
        INSERT INTO dbo.KP_UqFilteredOnNotNullColumn (A) VALUES (1), (2), (3);
        INSERT INTO dbo.KP_UqIgnoreDupKey (A) VALUES (1), (2), (3);
        INSERT INTO dbo.KP_UqDisabled (A) VALUES (1), (2), (3);
        INSERT INTO dbo.KP_UqInclude (A, B) VALUES (1, 1), (2, 2), (3, 3);
        INSERT INTO dbo.KP_UqDescending (A) VALUES (1), (2), (3);
        INSERT INTO dbo.KP_UqClustered (A) VALUES (1), (2), (3);
        INSERT INTO dbo.KP_NonUnique (A) VALUES (1), (1), (2);
        INSERT INTO dbo.KP_UqTwoColumns (A, B) VALUES (1, 1), (1, 2), (2, 1);
        INSERT INTO dbo.KC (Id, A) VALUES (1, 1), (2, 2);
        """;

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ModelKeepsTheRightSideAccessExactlyWhereTheEngineKeepsIt(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var plan = await PlanInSessionAsync(string.Empty, match.Statement);
        var engineReadsRight = plan.Descendants().Any(e => e.Name.LocalName == "Object" && ((string?)e.Attribute("Table"))?.StartsWith("[KP_", StringComparison.Ordinal) == true);

        var liveCatalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();

        Assert.Equal(match.JoinKept, engineReadsRight);
        Assert.Equal(match.JoinKept, ModelKeepsJoin(liveCatalog, match.Statement));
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

public sealed class JoinEliminationUniqueIndexKindOnDockerTests : JoinEliminationUniqueIndexKindEngineAgreementTests
{
}

public sealed class JoinEliminationUniqueIndexKindOnLatestTests : JoinEliminationUniqueIndexKindEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
