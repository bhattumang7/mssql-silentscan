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
public abstract class JoinEliminationLedgerEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Statement, bool ParentRead);

    private static readonly Case[] Cases =
    [
        new("PlainChildPlainParent", "SELECT c.Id FROM dbo.LgPlainChild AS c JOIN dbo.LgParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", false),
        new("UpdatableLedgerChild", "SELECT c.Id FROM dbo.LgUpdatableChild AS c JOIN dbo.LgParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", true),
        new("AppendOnlyLedgerChild", "SELECT c.Id FROM dbo.LgAppendOnlyChild AS c JOIN dbo.LgParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", true),
        new("UpdatableLedgerParent", "SELECT c.Id FROM dbo.LgPlainChildOfLedger AS c JOIN dbo.LgLedgerParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", true),
        new("AppendOnlyLedgerParent", "SELECT c.Id FROM dbo.LgPlainChildOfAppendOnly AS c JOIN dbo.LgAppendOnlyParent AS p ON p.Id = c.P OPTION (MAXDOP 1);", true),
    ];

    protected override string Ddl =>
        """
        CREATE TABLE dbo.LgParent (Id INT NOT NULL PRIMARY KEY);
        GO
        CREATE TABLE dbo.LgLedgerParent (Id INT NOT NULL PRIMARY KEY) WITH (SYSTEM_VERSIONING = ON, LEDGER = ON);
        GO
        CREATE TABLE dbo.LgAppendOnlyParent (Id INT NOT NULL PRIMARY KEY) WITH (LEDGER = ON (APPEND_ONLY = ON));
        GO
        CREATE TABLE dbo.LgPlainChild (Id INT NOT NULL PRIMARY KEY, P INT NOT NULL CONSTRAINT FK_LgPlain FOREIGN KEY REFERENCES dbo.LgParent (Id));
        GO
        CREATE TABLE dbo.LgUpdatableChild (Id INT NOT NULL PRIMARY KEY, P INT NOT NULL CONSTRAINT FK_LgUpdatable FOREIGN KEY REFERENCES dbo.LgParent (Id)) WITH (SYSTEM_VERSIONING = ON, LEDGER = ON);
        GO
        CREATE TABLE dbo.LgAppendOnlyChild (Id INT NOT NULL PRIMARY KEY, P INT NOT NULL CONSTRAINT FK_LgAppendOnly FOREIGN KEY REFERENCES dbo.LgParent (Id)) WITH (LEDGER = ON (APPEND_ONLY = ON));
        GO
        CREATE TABLE dbo.LgPlainChildOfLedger (Id INT NOT NULL PRIMARY KEY, P INT NOT NULL CONSTRAINT FK_LgOfLedger FOREIGN KEY REFERENCES dbo.LgLedgerParent (Id));
        GO
        CREATE TABLE dbo.LgPlainChildOfAppendOnly (Id INT NOT NULL PRIMARY KEY, P INT NOT NULL CONSTRAINT FK_LgOfAppendOnly FOREIGN KEY REFERENCES dbo.LgAppendOnlyParent (Id));
        GO
        """;

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ModelKeepsTheParentExactlyWhereTheEngineKeepsItAcrossLedgerKinds(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var plan = await PlanInSessionAsync(string.Empty, match.Statement);
        var engineReadsParent = plan.Descendants().Any(e => e.Name.LocalName == "Object" && ((string?)e.Attribute("Table"))?.Contains("Parent", StringComparison.Ordinal) == true);

        var liveCatalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();

        Assert.Equal(match.ParentRead, engineReadsParent);
        Assert.Equal(match.ParentRead, ModelKeepsJoin(liveCatalog, match.Statement));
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

public sealed class JoinEliminationLedgerOnDockerTests : JoinEliminationLedgerEngineAgreementTests
{
}

public sealed class JoinEliminationLedgerOnLatestTests : JoinEliminationLedgerEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
