using SilentScan.Core.Optimizer.Costing;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class OuterAndAntiJoinReorderTests
{
    private const string AntiOverJoin =
        "SELECT a.Id FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k WHERE NOT EXISTS (SELECT 1 FROM dbo.OjB b WHERE b.k = a.k)";

    private const string LeftThenInner =
        "SELECT a.Id FROM dbo.OjA a LEFT JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = a.k";

    private const string FullThenInnerOnLeft =
        "SELECT a.Id FROM dbo.OjA a FULL JOIN dbo.OjD d ON a.k = d.k JOIN dbo.OjC c ON c.k = a.k";

    private const string FullThenInnerOnRight =
        "SELECT a.Id FROM dbo.OjA a FULL JOIN dbo.OjD d ON a.k = d.k JOIN dbo.OjC c ON c.k = d.k";

    [Theory]
    [InlineData("SELECT a.Id, (SELECT MAX(d.k) FROM dbo.OjD d WHERE d.k = a.k) FROM dbo.OjA a", false)]
    [InlineData("SELECT a.Id, (SELECT COUNT(*) FROM dbo.OjD d WHERE d.k = a.k) FROM dbo.OjA a", false)]
    [InlineData("SELECT a.Id, (SELECT MAX(k) FROM dbo.OjD) FROM dbo.OjA a", false)]
    [InlineData("SELECT (SELECT MAX(a.k)) FROM dbo.OjA a", true)]
    [InlineData("SELECT (SELECT TOP (1) MAX(a.k) FROM dbo.OjD d) FROM dbo.OjA a", true)]
    [InlineData("SELECT MAX(a.k), (SELECT MAX(d.k) FROM dbo.OjD d) FROM dbo.OjA a", true)]
    public void An_aggregate_in_a_subquery_groups_the_outer_query_only_over_outer_columns(string sql, bool groups)
    {
        var root = SqlAlgebrizer.Bind(Parse(sql), Catalog()).Root;
        while (root is RelProject project)
        {
            root = project.Child;
        }

        Assert.Equal(groups, root is RelGroupBy);
    }
    [Theory]
    [InlineData(AntiOverJoin, JoinKind.Inner, JoinKind.LeftAntiSemi)]
    [InlineData(LeftThenInner, JoinKind.LeftOuter, JoinKind.Inner)]
    [InlineData(FullThenInnerOnLeft, JoinKind.LeftOuter, JoinKind.Inner)]
    [InlineData(FullThenInnerOnRight, JoinKind.RightOuter, JoinKind.Inner)]
    [InlineData(LeftThenInner + " OPTION (FORCE ORDER)", JoinKind.Inner, JoinKind.LeftOuter)]
    public void The_join_tree_is_rearranged_before_estimation(string sql, JoinKind top, JoinKind below)
    {
        var bound = SqlAlgebrizer.Bind(Parse(sql), Catalog());
        var root = TopJoin(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, Catalog()));

        Assert.Equal(top, root.Kind);
        var child = root.Left is RelJoin left ? left : Assert.IsType<RelJoin>(root.Right);
        Assert.Equal(below, child.Kind);
    }

    [Theory]
    [InlineData(AntiOverJoin, 4555.5557)]
    [InlineData(LeftThenInner, 3206000.0)]
    [InlineData(LeftThenInner + " OPTION (FORCE ORDER)", 3202461.5)]
    [InlineData(FullThenInnerOnLeft, 311000.0)]
    [InlineData(FullThenInnerOnRight, 300000.0)]
    [InlineData(LeftThenInner + " WHERE a.g + ISNULL(b.g, 0) > 5", 961800.06)]
    public void Legacy_rows_follow_the_rearranged_tree(string sql, double expected)
    {
        var catalog = Catalog();
        var result = CascadesEngine.Optimize(
            Parse(sql), catalog, CardinalityModelOptions.Legacy(170), CostModelContext.From(catalog, statementMaxDop: 1), EngineRuleRegistry.CreateDefault());

        Assert.NotNull(result.Plan);
        Assert.InRange(result.Plan.EstimatedRows, expected * 0.9999, expected * 1.0001);
    }

    [Theory]
    [InlineData("SELECT a.Id, (SELECT MAX(d.k) FROM dbo.OjD d WHERE d.k = a.k) FROM dbo.OjA a CROSS JOIN dbo.OjC c", JoinKind.LeftOuter)]
    [InlineData("SELECT a.Id, x.k FROM dbo.OjA a CROSS JOIN dbo.OjC c OUTER APPLY (SELECT TOP (1) d.k FROM dbo.OjD d WHERE d.k < a.k ORDER BY d.k) x", JoinKind.LeftOuter)]
    [InlineData("SELECT a.Id, x.k FROM dbo.OjA a CROSS JOIN dbo.OjC c CROSS APPLY (SELECT TOP (1) d.k FROM dbo.OjD d WHERE d.k < a.k ORDER BY d.k) x", JoinKind.Inner)]
    public void An_apply_moves_below_the_join_to_the_input_it_reads(string sql, JoinKind applyKind)
    {
        var bound = SqlAlgebrizer.Bind(Parse(sql), Catalog());
        var root = TopJoin(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, Catalog()));

        Assert.False(root.IsApply);
        var apply = Assert.IsType<RelJoin>(root.Left);
        Assert.True(apply.IsApply);
        Assert.Equal(applyKind, apply.Kind);
    }

    [Theory]
    [InlineData("SELECT a.Id, (SELECT MAX(d.k) FROM dbo.OjD d WHERE d.k = a.k) FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k")]
    [InlineData("SELECT a.Id, x.k FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k OUTER APPLY (SELECT TOP (1) d.k FROM dbo.OjD d WHERE d.k < a.k ORDER BY d.k) x")]
    public void An_outer_apply_ends_above_the_join_that_reads_its_preserved_input(string sql)
    {
        var bound = SqlAlgebrizer.Bind(Parse(sql), Catalog());
        var root = TopJoin(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, Catalog()));

        Assert.True(root.IsApply);
        Assert.Equal(JoinKind.LeftOuter, root.Kind);
        var join = Assert.IsType<RelJoin>(root.Left);
        Assert.Equal(JoinKind.Inner, join.Kind);
        Assert.False(join.IsApply);
    }

    [Fact]
    public void A_cross_apply_stays_below_the_join()
    {
        const string sql = "SELECT a.Id, x.k FROM dbo.OjA a JOIN dbo.OjC c ON c.k = a.k CROSS APPLY (SELECT TOP (1) d.k FROM dbo.OjD d WHERE d.k < a.k ORDER BY d.k) x";
        var bound = SqlAlgebrizer.Bind(Parse(sql), Catalog());
        var root = TopJoin(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, Catalog()));

        Assert.False(root.IsApply);
        var apply = Assert.IsType<RelJoin>(root.Left);
        Assert.True(apply.IsApply);
        Assert.Equal(JoinKind.Inner, apply.Kind);
    }

    [Fact]
    public void A_parent_joined_above_the_join_that_holds_its_child_is_dropped_by_its_trusted_foreign_key()
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("fk.sql", """
            CREATE TABLE dbo.Parent (Id INT NOT NULL PRIMARY KEY);
            CREATE TABLE dbo.Child (Id INT NOT NULL PRIMARY KEY, ParentId INT NOT NULL);
            CREATE TABLE dbo.Line (Id INT NOT NULL PRIMARY KEY, ChildId INT NOT NULL);
            """)]);
        catalog.AddForeignKey(new ForeignKeyRelationship("FK_Child_Parent", "dbo.Child", "ParentId", "dbo.Parent", "Id"));
        var bound = SqlAlgebrizer.Bind(
            Parse("SELECT c.Id, l.Id FROM dbo.Child c JOIN dbo.Line l ON l.ChildId = c.Id JOIN dbo.Parent p ON p.Id = c.ParentId"),
            catalog);

        var join = TopJoin(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog));

        Assert.IsType<RelGet>(join.Left);
        Assert.IsType<RelGet>(join.Right);
    }

    private static RelJoin TopJoin(RelOp op) => op switch
    {
        RelJoin join => join,
        RelProject project => TopJoin(project.Child),
        RelSelect select => TopJoin(select.Child),
        _ => throw new InvalidOperationException($"No join under {op.GetType().Name}."),
    };

    private static SelectStatement Parse(string sql)
    {
        var parsed = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
    }

    private static DatabaseCatalog Catalog()
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(Table("OjA", true, (1, 500), (2, 300), (3, 200)));
        catalog.AddOrReplace(Table("OjB", true, (1, 400), (2, 200)));
        catalog.AddOrReplace(Table("OjC", false, (1, 10), (2, 20), (3, 30)));
        catalog.AddOrReplace(Table("OjD", false, (2, 50), (4, 500)));
        return catalog;
    }

    private static CatalogTable Table(string name, bool hasG, params (int Key, double Rows)[] steps)
    {
        var type = new SqlType(SqlTypeCategory.Int);
        var rows = (long)steps.Sum(step => step.Rows);
        List<CatalogColumn> columns =
        [
            new("Id", type, false, true, false, false),
            new("k", type, false, false, false, false),
        ];
        if (hasG)
        {
            columns.Add(new CatalogColumn("g", type, false, false, false, false));
        }

        var statistics = new CatalogStatisticsInfo(
            $"ST_{name}", false, false, ["k"],
            Properties: new CatalogStatisticsProperties(rows, rows, steps.Length, rows, 0),
            HistogramStepsRaw: [.. steps.Select(step => new CatalogHistogramStep(step.Key, step.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), 0.0, step.Rows, 0.0, 1.0))],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["k"], 1.0 / steps.Length, 4.0)]);
        return new CatalogTable("dbo", name, CatalogTableKind.Table, columns, [], "t.sql", 1, RowCount: rows, Statistics: [statistics]);
    }
}
