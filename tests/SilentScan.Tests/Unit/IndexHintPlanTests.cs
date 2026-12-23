using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class IndexHintPlanTests
{
    private const string Ddl = """
        CREATE TABLE dbo.t(a int NOT NULL PRIMARY KEY CLUSTERED, b int NULL, c int NULL, s int NOT NULL);
        CREATE INDEX ix_b ON dbo.t(b);
        CREATE INDEX ix_c ON dbo.t(c);
        CREATE INDEX ix_f ON dbo.t(c) WHERE s = 1;
        CREATE TABLE dbo.h(b int NOT NULL, c int NULL);
        CREATE INDEX ix_hb ON dbo.h(b);
        CREATE TABLE dbo.m(a int NOT NULL PRIMARY KEY CLUSTERED, b int NOT NULL, comp AS (b + 1) PERSISTED);
        CREATE INDEX ix_comp ON dbo.m(comp);
        """;

    [Theory]
    [InlineData("SELECT a FROM dbo.t WITH (INDEX(nope))", 308)]
    [InlineData("SELECT b FROM dbo.h WITH (INDEX(1))", 307)]
    [InlineData("SELECT b FROM dbo.h WITH (INDEX(0, ix_hb))", 8622)]
    [InlineData("SELECT a FROM dbo.t WITH (FORCESEEK(ix_b(c))) WHERE c = 1", 362)]
    [InlineData("SELECT a FROM dbo.t WITH (FORCESEEK(ix_b(b, c))) WHERE b = 1", 365)]
    [InlineData("SELECT a FROM dbo.t WITH (FORCESEEK)", 8622)]
    [InlineData("SELECT b FROM dbo.h WITH (INDEX(0), FORCESEEK) WHERE b = 1", 8622)]
    [InlineData("SELECT a FROM dbo.t WITH (INDEX(ix_f))", 8622)]
    [InlineData("SELECT a FROM dbo.t WITH (NOEXPAND)", 8171)]
    [InlineData("SELECT c FROM dbo.h WITH (FORCESEEK) WHERE c = 1", 8622)]
    [InlineData("SELECT a FROM dbo.t WITH (FORCESEEK, FORCESCAN) WHERE b = 1", 10746)]
    [InlineData("SELECT a FROM dbo.m WITH (FORCESEEK) WHERE b + 1 = 5", 8622)]
    [InlineData("SELECT t.c FROM dbo.t t WITH (FORCESEEK) LEFT JOIN dbo.h h ON h.b = t.a", 8622)]
    [InlineData("SELECT t.c FROM dbo.h h JOIN dbo.t t ON t.a < h.b OPTION (HASH JOIN)", 8622)]
    [InlineData("SELECT t.c FROM dbo.h h JOIN dbo.t t WITH (FORCESEEK) ON t.a + 0 = h.b", 8622)]
    public void AHintThatCannotBeSatisfiedRaisesTheServerErrorAndGivesNoPlan(string sql, int number)
    {
        var result = Optimize(sql);

        Assert.Equal(number, result.ErrorNumber);
        Assert.Null(result.Plan);
    }

    [Theory]
    [InlineData("SELECT b FROM dbo.h WITH (INDEX(0)) WHERE b = 1", "TableScan")]
    [InlineData("SELECT a FROM dbo.t WITH (INDEX(0)) WHERE b = 1", "ClusteredIndexScan PK")]
    [InlineData("SELECT a FROM dbo.t WITH (INDEX(1)) WHERE a = 1", "ClusteredIndexSeek PK")]
    [InlineData("SELECT a FROM dbo.t WITH (INDEX(ix_b))", "IndexScan ix_b")]
    [InlineData("SELECT a FROM dbo.t WITH (FORCESEEK) WHERE b = 1", "IndexSeek ix_b")]
    public void TheForcedIndexIsTheOneThePlanReads(string sql, string access)
    {
        var result = Optimize(sql);

        Assert.Null(result.ErrorNumber);
        Assert.NotNull(result.Plan);
        var leaf = Assert.Single(Leaves(result.Plan));
        var name = leaf.Details.Index is { } index ? index.IsClustered ? " PK" : $" {index.Name}" : string.Empty;
        Assert.Equal(access, $"{leaf.Kind}{name}");
    }

    [Theory]
    [InlineData("SELECT t.c FROM dbo.h h JOIN dbo.t t WITH (FORCESEEK) ON t.a = h.b + 1")]
    [InlineData("SELECT t.c FROM dbo.h h JOIN dbo.t t WITH (FORCESEEK) ON t.a = h.b OR t.b = h.c + 1")]
    public void ASeekTheSearchCannotBuildRaisesNoHintError(string sql) =>
        Assert.Null(Optimize(sql).ErrorNumber);

    [Theory]
    [InlineData("SELECT a FROM dbo.t WITH (INDEX(ix_b, ix_c))")]
    [InlineData("SELECT b, c FROM dbo.t WITH (INDEX(ix_b, ix_c))")]
    public void SeveralForcedIndexesWithoutAPredicateAreIntersected(string sql)
    {
        var result = Optimize(sql);

        Assert.Null(result.ErrorNumber);
        Assert.NotNull(result.Plan);
        Assert.Equal("ix_b, ix_c", string.Join(", ", Leaves(result.Plan).Select(leaf => leaf.Details.Index?.Name).Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData(false, 1934)]
    [InlineData(true, null)]
    public void AHintedFilteredIndexNeedsTheStoredSetOptions(bool quotedIdentifier, int? number)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        catalog.AddModuleUsesQuotedIdentifier("dbo.p", quotedIdentifier);

        var bound = SqlAlgebrizer.Bind(Statement("SELECT a FROM dbo.t WITH (INDEX(ix_f)) WHERE s = 1"), catalog, "dbo.p");

        Assert.Equal(number, bound.ColRefs.HintError);
    }

    [Theory]
    [InlineData("0", "cci", false)]
    [InlineData("ix", "ix", false)]
    public void IndexZeroOnAClusteredColumnstoreNamesTheColumnstore(string hinted, string expected, bool heap)
    {
        var table = new CatalogTable(
            "dbo",
            "c",
            CatalogTableKind.Table,
            [],
            [
                new CatalogIndex("cci", CatalogIndexKind.Index, false, [], [], IsColumnstore: true, IsClustered: true, IndexId: 1),
                new CatalogIndex("ix", CatalogIndexKind.Index, false, ["k"], [], IndexId: 2),
            ],
            "ddl.sql",
            1);
        var hints = new TableHintState();
        hints.AddIndexHint(hinted == "0" ? new IndexHint(null, 0) : new IndexHint(hinted, -1));

        var resolved = IndexHintResolution.Select(table, new IndexHintSubject("c", 1), hints, StringComparer.OrdinalIgnoreCase, new BindErrors());

        Assert.Equal(expected, Assert.Single(resolved.Indexes).Name);
        Assert.Equal(heap, resolved.Heap);
    }

    private static OptimizationResult Optimize(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        return CascadesEngine.Optimize(
            Statement(sql),
            catalog,
            CardinalityModelOptions.New(170),
            CostModelContext.From(catalog, statementMaxDop: 1));
    }

    private static SelectStatement Statement(string sql) =>
        ((TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!).Batches[0].Statements.OfType<SelectStatement>().Single();

    private static IEnumerable<PhysicalPlanNode> Leaves(PhysicalPlanNode node) =>
        node.Kind is PhysicalOperatorKind.TableScan or PhysicalOperatorKind.ClusteredIndexScan or PhysicalOperatorKind.ClusteredIndexSeek
            or PhysicalOperatorKind.IndexScan or PhysicalOperatorKind.IndexSeek
            ? [node]
            : node.Children.SelectMany(Leaves);
}
