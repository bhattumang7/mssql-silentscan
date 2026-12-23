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
public abstract class JoinEliminationForeignKeyShapeEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Statement, string Parent, bool JoinKept);

    private static readonly Case[] Cases =
    [
        new("SingleColumnInner", "SELECT c.Id FROM dbo.SC AS c JOIN dbo.SP AS p ON c.A = p.A OPTION (MAXDOP 1);", "SP", false),
        new("CompositeInner", "SELECT c.Id FROM dbo.CC AS c JOIN dbo.CP AS p ON c.A = p.A AND c.B = p.B OPTION (MAXDOP 1);", "CP", true),
        new("CompositeInnerReversedConjuncts", "SELECT c.Id FROM dbo.CC AS c JOIN dbo.CP AS p ON c.B = p.B AND c.A = p.A OPTION (MAXDOP 1);", "CP", true),
        new("NullableForeignKeyFilteredNotNullInner", "SELECT c.Id FROM dbo.SN AS c JOIN dbo.SP AS p ON c.A = p.A WHERE c.A IS NOT NULL OPTION (MAXDOP 1);", "SP", false),
        new("NullableForeignKeyFilteredNotNullInnerRecompile", "SELECT c.Id FROM dbo.SN AS c JOIN dbo.SP AS p ON c.A = p.A WHERE c.A IS NOT NULL OPTION (RECOMPILE);", "SP", true),
        new("NullableForeignKeyFilteredNotNullInnerRecompileSerial", "SELECT c.Id FROM dbo.SN AS c JOIN dbo.SP AS p ON c.A = p.A WHERE c.A IS NOT NULL OPTION (RECOMPILE, MAXDOP 1);", "SP", true),
        new("NullableForeignKeyFilteredByComparisonInnerRecompile", "SELECT c.Id FROM dbo.SN AS c JOIN dbo.SP AS p ON c.A = p.A WHERE c.A > 0 OPTION (RECOMPILE);", "SP", true),
        new("NullableForeignKeyFilteredNotNullBesideOtherColumn", "SELECT c.Id FROM dbo.SN AS c JOIN dbo.SP AS p ON c.A = p.A WHERE c.A IS NOT NULL AND c.Id > 0 OPTION (MAXDOP 1);", "SP", false),
        new("NullableForeignKeyFilteredNotNullAndComparison", "SELECT c.Id FROM dbo.SN AS c JOIN dbo.SP AS p ON c.A = p.A WHERE c.A IS NOT NULL AND c.A > 0 OPTION (MAXDOP 1);", "SP", true),
        new("NullableForeignKeyFilteredByInequality", "SELECT c.Id FROM dbo.SN AS c JOIN dbo.SP AS p ON c.A = p.A WHERE c.A <> 5 OPTION (MAXDOP 1);", "SP", false),
        new("DeclaredNotNullFilteredByComparison", "SELECT c.Id FROM dbo.SC AS c JOIN dbo.SP AS p ON c.A = p.A WHERE c.A > 0 OPTION (MAXDOP 1);", "SP", true),
        new("DeclaredNotNullTestedForNullRecompile", "SELECT c.Id FROM dbo.SC AS c JOIN dbo.SP AS p ON c.A = p.A WHERE c.A IS NOT NULL OPTION (RECOMPILE);", "SP", false),
        new("NullableForeignKeyCommaJoinRecompile", "SELECT c.Id FROM dbo.SN AS c, dbo.SP AS p WHERE c.A = p.A AND c.A IS NOT NULL OPTION (RECOMPILE);", "SP", false),
        new("NullableForeignKeyFilteredNotNullSemi", "SELECT c.Id FROM dbo.SN AS c WHERE c.A IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.SP AS p WHERE c.A = p.A) OPTION (MAXDOP 1);", "SP", false),
        new("NullableForeignKeyFilteredNotNullSemiRecompile", "SELECT c.Id FROM dbo.SN AS c WHERE c.A IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.SP AS p WHERE c.A = p.A) OPTION (RECOMPILE);", "SP", false),
        new("NullableForeignKeyFilteredByComparisonInner", "SELECT c.Id FROM dbo.SN AS c JOIN dbo.SP AS p ON c.A = p.A WHERE c.A > 0 OPTION (MAXDOP 1);", "SP", true),
        new("SingleColumnSemi", "SELECT c.Id FROM dbo.SC AS c WHERE EXISTS (SELECT 1 FROM dbo.SP AS p WHERE c.A = p.A) OPTION (MAXDOP 1);", "SP", false),
        new("CompositeSemiInForeignKeyOrder", "SELECT c.Id FROM dbo.CC AS c WHERE EXISTS (SELECT 1 FROM dbo.CP AS p WHERE c.A = p.A AND c.B = p.B) OPTION (MAXDOP 1);", "CP", false),
        new("CompositeSemiReversedOrder", "SELECT c.Id FROM dbo.CC AS c WHERE EXISTS (SELECT 1 FROM dbo.CP AS p WHERE c.B = p.B AND c.A = p.A) OPTION (MAXDOP 1);", "CP", true),
        new("SingleColumnSemiWithParentFilter", "SELECT c.Id FROM dbo.SC AS c WHERE EXISTS (SELECT 1 FROM dbo.SP AS p WHERE c.A = p.A AND p.V = 1) OPTION (MAXDOP 1);", "SP", true),
        new("LedgerChildLedgerParentInner", "SELECT c.Id FROM dbo.LC AS c JOIN dbo.LP AS p ON c.A = p.A OPTION (MAXDOP 1);", "LP", true),
        new("PlainChildLedgerParentInner", "SELECT c.Id FROM dbo.NC AS c JOIN dbo.LP AS p ON c.A = p.A OPTION (MAXDOP 1);", "LP", true),
        new("LedgerChildLedgerParentSemi", "SELECT c.Id FROM dbo.LC AS c WHERE EXISTS (SELECT 1 FROM dbo.LP AS p WHERE c.A = p.A) OPTION (MAXDOP 1);", "LP", true),
    ];

    protected override string Ddl =>
        """
        CREATE TABLE dbo.SP (A INT NOT NULL PRIMARY KEY, V INT NOT NULL);
        GO
        CREATE TABLE dbo.SC (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL CONSTRAINT FK_SC_SP FOREIGN KEY REFERENCES dbo.SP (A));
        GO
        CREATE TABLE dbo.SN (Id INT NOT NULL PRIMARY KEY, A INT NULL CONSTRAINT FK_SN_SP FOREIGN KEY REFERENCES dbo.SP (A));
        GO
        CREATE TABLE dbo.SO (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL CONSTRAINT FK_SO_SP FOREIGN KEY REFERENCES dbo.SP (A));
        GO
        CREATE TABLE dbo.CP (A INT NOT NULL, B INT NOT NULL, V INT NOT NULL, PRIMARY KEY (A, B));
        GO
        CREATE TABLE dbo.CC (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, CONSTRAINT FK_CC_CP FOREIGN KEY (A, B) REFERENCES dbo.CP (A, B));
        GO
        CREATE TABLE dbo.LP (A INT NOT NULL PRIMARY KEY, V INT NOT NULL) WITH (SYSTEM_VERSIONING = ON, LEDGER = ON);
        GO
        CREATE TABLE dbo.LC (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL CONSTRAINT FK_LC_LP FOREIGN KEY REFERENCES dbo.LP (A)) WITH (SYSTEM_VERSIONING = ON, LEDGER = ON);
        GO
        CREATE TABLE dbo.NC (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL CONSTRAINT FK_NC_LP FOREIGN KEY REFERENCES dbo.LP (A));
        GO
        INSERT INTO dbo.SP (A, V) VALUES (1, 1);
        INSERT INTO dbo.SC (Id, A) VALUES (1, 1);
        INSERT INTO dbo.SN (Id, A) VALUES (1, 1), (2, NULL);
        INSERT INTO dbo.SO (Id, A) VALUES (1, 1);
        INSERT INTO dbo.CP (A, B, V) VALUES (1, 1, 1);
        INSERT INTO dbo.CC (Id, A, B) VALUES (1, 1, 1);
        INSERT INTO dbo.LP (A, V) VALUES (1, 1);
        INSERT INTO dbo.LC (Id, A) VALUES (1, 1);
        INSERT INTO dbo.NC (Id, A) VALUES (1, 1);
        """;

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ModelKeepsTheParentAccessExactlyWhereTheEngineKeepsIt(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var plan = await PlanInSessionAsync(string.Empty, match.Statement);
        var engineReadsParent = plan.Descendants().Any(e => e.Name.LocalName == "Object" && (string?)e.Attribute("Table") == $"[{match.Parent}]");

        var liveCatalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();

        Assert.Equal(match.JoinKept, engineReadsParent);
        Assert.Equal(match.JoinKept, ModelKeepsJoin(liveCatalog, match.Statement));
    }

    [Fact]
    public async Task ParentSharedByTwoChildrenIsDroppedByTheEngineAndTheModel()
    {
        const string statement = "SELECT c.Id, o.Id FROM dbo.SC AS c JOIN dbo.SP AS p ON p.A = c.A JOIN dbo.SO AS o ON o.A = p.A OPTION (MAXDOP 1);";

        var plan = await PlanInSessionAsync(string.Empty, statement);
        var liveCatalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();

        Assert.DoesNotContain(plan.Descendants(), e => e.Name.LocalName == "Object" && (string?)e.Attribute("Table") == "[SP]");
        Assert.Equal(2, ModelLeafCount(liveCatalog, statement));
    }

    [Fact]
    public async Task BuilderAndLiveCatalogAgreeOnWhichTablesAreLedgerTables()
    {
        var liveCatalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var scriptedCatalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);

        foreach (var name in new[] { "dbo.SP", "dbo.SC", "dbo.CP", "dbo.CC", "dbo.LP", "dbo.LC", "dbo.NC" })
        {
            var expected = name is "dbo.LP" or "dbo.LC";
            Assert.Equal(expected, liveCatalog.Find(name)!.IsLedger);
            Assert.Equal(expected, scriptedCatalog.Find(name)!.IsLedger);
        }
    }

    private static bool ModelKeepsJoin(DatabaseCatalog catalog, string sql) => ModelLeafCount(catalog, sql) > 1;

    private static int ModelLeafCount(DatabaseCatalog catalog, string sql)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var statement = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(
            statement, catalog, CardinalityModelOptions.New(catalog.CompatibilityLevel ?? 170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.NotNull(result.Plan);
        return CountLeaves(result.Plan);
    }

    private static int CountLeaves(PhysicalPlanNode node) =>
        node.Children.Count == 0 ? 1 : node.Children.Sum(CountLeaves);
}

public sealed class JoinEliminationForeignKeyShapeOnDockerTests : JoinEliminationForeignKeyShapeEngineAgreementTests
{
}

public sealed class JoinEliminationForeignKeyShapeOnLatestTests : JoinEliminationForeignKeyShapeEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
