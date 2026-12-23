using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Unit;

public sealed class DataChangeSetOptionsTests
{
    private const string Module = "dbo.p";

    private const int IncorrectSetOptions = 1934;

    private const string Ddl = """
        CREATE TABLE dbo.Filtered (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
        CREATE NONCLUSTERED INDEX IX_F ON dbo.Filtered (Val) WHERE Val > 0;
        CREATE TABLE dbo.Persisted (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL, Twice AS (Val * 2) PERSISTED);
        CREATE TABLE dbo.Computed (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL, Twice AS (Val * 2));
        CREATE TABLE dbo.Plain (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
        CREATE TABLE dbo.Indexed (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL, Other INT NOT NULL, Twice AS (Val * 2));
        CREATE NONCLUSTERED INDEX IX_I ON dbo.Indexed (Twice);
        CREATE TABLE dbo.Viewed (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL, Flt INT NOT NULL, Grp INT NOT NULL, Other INT NOT NULL);
        """;

    private const string ViewText = """
        CREATE VIEW dbo.V WITH SCHEMABINDING AS
            SELECT Grp, COUNT_BIG(*) AS C, SUM(Val) AS S FROM dbo.Viewed WHERE Flt > 0 GROUP BY Grp;
        """;

    [Theory]
    [InlineData("INSERT dbo.Filtered (Id, Val) VALUES (1, 1);", true)]
    [InlineData("INSERT dbo.Filtered (Id, Val) SELECT Id, Val FROM dbo.Plain;", true)]
    [InlineData("UPDATE dbo.Filtered SET Val = 1 WHERE Id = 1;", true)]
    [InlineData("UPDATE f SET Val = 1 FROM dbo.Filtered AS f;", true)]
    [InlineData("DELETE dbo.Filtered WHERE Id = 1;", true)]
    [InlineData("MERGE dbo.Filtered AS t USING dbo.Plain AS s ON s.Id = t.Id WHEN MATCHED THEN DELETE;", true)]
    [InlineData("UPDATE dbo.Persisted SET Val = 1 WHERE Id = 1;", true)]
    [InlineData("DELETE dbo.Persisted WHERE Id = 1;", true)]
    [InlineData("UPDATE dbo.Computed SET Val = 1 WHERE Id = 1;", false)]
    [InlineData("UPDATE dbo.Plain SET Val = 1 WHERE Id = 1;", false)]
    [InlineData("DELETE dbo.Plain WHERE Id IN (SELECT Id FROM dbo.Filtered);", false)]
    [InlineData("INSERT dbo.Indexed (Id, Val, Other) VALUES (1, 1, 1);", true)]
    [InlineData("UPDATE dbo.Indexed SET Val = 1 WHERE Id = 1;", true)]
    [InlineData("UPDATE dbo.Indexed SET Other = 1 WHERE Id = 1;", false)]
    [InlineData("UPDATE dbo.Indexed SET Id = 2 WHERE Id = 1;", true)]
    [InlineData("DELETE dbo.Indexed WHERE Id = 1;", true)]
    [InlineData("UPDATE dbo.Persisted SET Id = 2 WHERE Id = 1;", true)]
    [InlineData("INSERT dbo.Viewed (Id, Val, Flt, Grp, Other) VALUES (1, 1, 1, 1, 1);", true)]
    [InlineData("DELETE dbo.Viewed WHERE Id = 1;", true)]
    [InlineData("UPDATE dbo.Viewed SET Val = 1 WHERE Id = 1;", true)]
    [InlineData("UPDATE dbo.Viewed SET Flt = 1 WHERE Id = 1;", true)]
    [InlineData("UPDATE dbo.Viewed SET Grp = 1 WHERE Id = 1;", true)]
    [InlineData("UPDATE dbo.Viewed SET Other = 1 WHERE Id = 1;", false)]
    public void DataChangeInAModuleWithQuotedIdentifierOff(string sql, bool raises)
    {
        var catalog = Catalog();
        catalog.AddModuleUsesQuotedIdentifier(Module, false);

        Assert.Equal(raises ? (int?)IncorrectSetOptions : null, SqlAlgebrizer.Bind(Parse(sql), catalog, Module).ColRefs.HintError);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public void StoredModuleOptionsDecide(bool quotedIdentifier, bool ansiNulls, bool raises)
    {
        var catalog = Catalog();
        catalog.AddModuleUsesQuotedIdentifier(Module, quotedIdentifier);
        catalog.AddModuleUsesAnsiNulls(Module, ansiNulls);

        var bound = SqlAlgebrizer.Bind(Parse("DELETE dbo.Filtered WHERE Id = 1;"), catalog, Module);

        Assert.Equal(raises ? (int?)IncorrectSetOptions : null, bound.ColRefs.HintError);
    }

    [Fact]
    public void StatementOutsideAModuleIsNotJudged()
    {
        var catalog = Catalog();
        catalog.AddModuleUsesQuotedIdentifier(Module, false);

        Assert.Null(SqlAlgebrizer.Bind(Parse("DELETE dbo.Filtered WHERE Id = 1;"), catalog).ColRefs.HintError);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void SelfReferencingScannerStatesNoPlanProtectionForAStatementThatDoesNotCompile(bool quotedIdentifier, bool stated)
    {
        var result = SqlScriptParser.ParseText(
            "test.sql",
            Ddl + "\nGO\nCREATE PROCEDURE dbo.p AS DELETE dbo.Persisted WHERE Val IN (SELECT Val FROM dbo.Persisted);");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        catalog.AddOrReplace(catalog.Find("dbo.Persisted")! with { RowCount = 100_000, DataPageCount = 500 });
        catalog.AddModuleUsesQuotedIdentifier(Module, quotedIdentifier);
        var (views, _) = ViewDefinitionExtractor.Extract([result], catalog.DefaultCollation, catalog.TypeAliases, ledger: null);

        var finding = Assert.Single(SelfReferencingDmlScanner.Scan(result, catalog, ViewExpansionMap.Build(views, catalog)));

        Assert.Equal(stated, finding.PlanProtection is not null);
    }

    private static DatabaseCatalog Catalog()
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        catalog.AddIndexedViewBaseTables("dbo.V", ["dbo.Viewed"]);
        catalog.AddViewDefinitionText("dbo.V", ViewText);
        return catalog;
    }

    private static TSqlStatement Parse(string sql) =>
        ((TSqlScript)SqlScriptParser.ParseText("test.sql", sql).Fragment!).Batches[0].Statements[0];
}
