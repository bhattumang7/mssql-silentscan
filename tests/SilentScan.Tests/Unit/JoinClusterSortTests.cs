using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class JoinClusterSortTests
{
    [Theory]
    [InlineData("SELECT a.Id FROM dbo.OjA a CROSS JOIN dbo.OjB b CROSS JOIN dbo.OjC c", "((c*b)*a)", 36000000.0)]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = a.k", "((c*b)*a)", 3200000.0)]
    [InlineData("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = a.k OPTION (FORCE ORDER)", "((a*b)*c)", 3200000.0)]
    public void The_pair_and_each_next_input_are_taken_by_the_lowest_rank(string sql, string tree, double rows)
    {
        var (memo, group) = Insert(sql);

        Assert.Equal(tree, Describe(memo, group));
        Assert.InRange(memo.GetGroup(group).EstimatedRows, rows * 0.99, rows * 1.01);
    }

    [Fact]
    public void A_filtered_input_goes_into_the_first_pair()
    {
        var (memo, group) = Insert("SELECT a.Id FROM dbo.OjA a JOIN dbo.OjB b ON a.k = b.k JOIN dbo.OjC c ON c.k = a.k WHERE a.g = 1");

        Assert.Equal("((s(a)*c)*b)", Describe(memo, group));
    }

    [Theory]
    [InlineData("", 2)]
    [InlineData(" OPTION (FORCE ORDER)", 3)]
    public void A_parent_under_a_cross_join_is_dropped_unless_the_join_order_is_forced(string hint, int tables)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("fk.sql", """
            CREATE TABLE dbo.Parent (Id INT NOT NULL PRIMARY KEY);
            CREATE TABLE dbo.Child (Id INT NOT NULL PRIMARY KEY, ParentId INT NOT NULL);
            CREATE TABLE dbo.Line (Id INT NOT NULL PRIMARY KEY, ChildId INT NOT NULL);
            """)]);
        catalog.AddForeignKey(new ForeignKeyRelationship("FK_Child_Parent", "dbo.Child", "ParentId", "dbo.Parent", "Id"));
        var bound = SqlAlgebrizer.Bind(
            Parse("SELECT c.Id, l.Id FROM dbo.Parent p CROSS JOIN dbo.Line l JOIN dbo.Child c ON l.ChildId = c.Id AND c.ParentId = p.Id" + hint),
            catalog);

        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog, hints: bound.QueryHints);

        Assert.Equal(tables, CountTables(normalized));
    }

    private static int CountTables(RelOp op) => op switch
    {
        RelGet => 1,
        RelJoin join => CountTables(join.Left) + CountTables(join.Right),
        RelProject project => CountTables(project.Child),
        RelSelect select => CountTables(select.Child),
        _ => throw new InvalidOperationException($"Unexpected {op.GetType().Name}."),
    };

    private static (EngineMemo Memo, int Group) Insert(string sql)
    {
        var catalog = Catalog();
        var bound = SqlAlgebrizer.Bind(Parse(sql), catalog);
        var root = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog, hints: bound.QueryHints);
        var memo = new EngineMemo(bound.ColRefs, catalog) { ExpandNAryJoins = false };
        var group = memo.InsertRelOp(root, CardinalityModelOptions.Legacy(170));
        while (memo.GetGroup(group).Expressions[0] is { Op: not RelJoin, ChildGroupIds.Count: 1 } single)
        {
            group = single.ChildGroupIds[0];
        }

        return (memo, group);
    }

    private static string Describe(EngineMemo memo, int group)
    {
        var expression = memo.GetGroup(group).Expressions[0];
        return expression.Op switch
        {
            RelGet get => get.Alias,
            RelSelect => $"s({Describe(memo, expression.ChildGroupIds[0])})",
            RelJoin => $"({Describe(memo, expression.ChildGroupIds[0])}*{Describe(memo, expression.ChildGroupIds[1])})",
            _ => Describe(memo, expression.ChildGroupIds[0]),
        };
    }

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
        catalog.AddOrReplace(Table("OjB", false, (1, 400), (2, 200)));
        catalog.AddOrReplace(Table("OjC", false, (1, 10), (2, 20), (3, 30)));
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
            HistogramStepsRaw: [.. steps.Select(step => new CatalogHistogramStep(step.Key, step.Key.ToString(CultureInfo.InvariantCulture), 0.0, step.Rows, 0.0, 1.0))],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["k"], 1.0 / steps.Length, 4.0)]);
        return new CatalogTable("dbo", name, CatalogTableKind.Table, columns, [], "t.sql", 1, RowCount: rows, Statistics: [statistics]);
    }
}
