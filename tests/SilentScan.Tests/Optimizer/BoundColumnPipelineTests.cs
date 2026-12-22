using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Optimizer;

public sealed class BoundColumnPipelineTests
{
    private const string Schema = """
        CREATE TABLE t(id int NOT NULL, c AS id, rv rowversion NOT NULL, s varchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS);
        CREATE TABLE u(id int, n bigint);
        CREATE TABLE b(id int NOT NULL, s varchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS);
        CREATE TABLE w(id int, x int SPARSE NULL, cs xml COLUMN_SET FOR ALL_SPARSE_COLUMNS);
        CREATE TABLE p(id int, x int SPARSE NULL);
        CREATE TABLE h(id int, hidden int HIDDEN);
        CREATE TABLE i(id int IDENTITY, n int);
        """;

    private static (BoundExpression Tree, IReadOnlyList<BoundOutputColumn> Output, BindSession Session) Bind(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment).Batches[0].Statements.OfType<SelectStatement>().Single();
        AddView(catalog, "dbo.v", "CREATE VIEW v AS SELECT b.id, b.s, u.n FROM b JOIN u ON b.id = u.id;",
            Column("id", SqlTypeCategory.Int, false), Column("s", SqlTypeCategory.VarChar, true, 10), Column("n", SqlTypeCategory.BigInt, true));
        AddView(catalog, "dbo.outerv", "CREATE VIEW outerv AS SELECT * FROM v;",
            Column("id", SqlTypeCategory.Int, false), Column("s", SqlTypeCategory.VarChar, true, 10), Column("n", SqlTypeCategory.BigInt, true));
        AddView(catalog, "dbo.selfv", "CREATE VIEW selfv AS SELECT * FROM selfv;", Column("id", SqlTypeCategory.Int, false));
        AddView(catalog, "dbo.broken", "CREATE VIEW broken AS SELECT missing FROM u;", Column("missing", SqlTypeCategory.Int, false));
        AddView(catalog, "dbo.stale", "CREATE VIEW stale AS SELECT id FROM u;", Column("id", SqlTypeCategory.BigInt, true));
        AddView(catalog, "dbo.identityv", "CREATE VIEW identityv AS SELECT id FROM i;", Column("id", SqlTypeCategory.Int, false) with { IsIdentity = true });
        AddView(catalog, "dbo.plainv", "CREATE VIEW plainv AS SELECT id FROM i;", Column("id", SqlTypeCategory.Int, false));
        AddView(catalog, "dbo.computedv", "CREATE VIEW computedv AS SELECT id FROM t;", Column("id", SqlTypeCategory.Int, false));
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);
        var tree = new QueryTreeBuilder(session, binder.Arena).Build(statement);
        return (tree, binder.Bind(tree), session);
    }

    private static CatalogColumn Column(string name, SqlTypeCategory category, bool nullable, int? length = null) =>
        new(
            name,
            new SqlType(category, length) { Collation = category == SqlTypeCategory.VarChar ? new Collation("SQL_Latin1_General_CP1_CI_AS") : null },
            nullable,
            false,
            false,
            false);

    private static void AddView(DatabaseCatalog catalog, string name, string definition, params CatalogColumn[] columns)
    {
        catalog.AddViewDefinitionText(name, definition);
        catalog.AddViewStoredColumns(name, columns);
    }

    [Fact]
    public void ExpandingAColumnSetStopsAtTheXmlResult() =>
        Assert.Throws<NotSupportedException>(() => Bind("SELECT * FROM w;"));

    private static string Names(string sql) => string.Join(",", Bind(sql).Output.Select(column => column.Name));

    [Theory]
    [InlineData("SELECT * FROM t;", "id,c,rv,s")]
    [InlineData("SELECT t.* FROM t;", "id,c,rv,s")]
    [InlineData("SELECT dbo.t.* FROM t;", "id,c,rv,s")]
    [InlineData("SELECT x.*, x.id FROM t AS x;", "id,c,rv,s,id")]
    [InlineData("SELECT * FROM t, u;", "id,c,rv,s,id,n")]
    [InlineData("SELECT u.* FROM t JOIN u ON u.id = t.id;", "id,n")]
    [InlineData("SELECT s, * FROM t;", "s,id,c,rv,s")]
    [InlineData("SELECT * FROM p;", "id,x")]
    [InlineData("SELECT x FROM w;", "x")]
    [InlineData("SELECT * FROM h;", "id")]
    [InlineData("SELECT hidden FROM h;", "hidden")]
    [InlineData("SELECT * FROM computedv;", "id")]
    [InlineData("SELECT * FROM identityv;", "id")]
    public void ExpandsStars(string sql, string names)
    {
        Assert.Equal(names, Names(sql));
    }

    [Fact]
    public void ComputedAndRowVersionColumnsKeepTheirStoredTypes()
    {
        var (tree, output, _) = Bind("SELECT * FROM t;");

        Assert.Equal(
            [SqlTypeCategory.Int, SqlTypeCategory.Int, SqlTypeCategory.Timestamp, SqlTypeCategory.VarChar],
            output.Select(column => SqlTypeInfo.ToSqlType(column.Type, _ => null)!.Category));
        Assert.Equal("SelectQuery(Project(Project(Get)))", BoundSelectPipelineTests.Shape(tree));
    }

    [Theory]
    [InlineData("SELECT * FROM u LEFT JOIN t ON t.id = u.id;", 2, false)]
    [InlineData("SELECT t.* FROM u LEFT JOIN t ON t.id = u.id;", 0, false)]
    [InlineData("SELECT * FROM t LEFT JOIN u ON t.id = u.id;", 0, true)]
    public void StarsClearTheNotNullBitOfTheExtendedSide(string sql, int column, bool notNull)
    {
        Assert.Equal(notNull, (Bind(sql).Output[column].Type.Flags & 1) != 0);
    }

    [Theory]
    [InlineData("SELECT z.* FROM t;", 107)]
    [InlineData("SELECT u.* FROM t;", 107)]
    [InlineData("SELECT * FROM t GROUP BY id;", 8120)]
    public void ReportsStarErrors(string sql, int number)
    {
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Bind(sql)).Number);
    }

    [Theory]
    [InlineData("SELECT * FROM v;", "id,s,n")]
    [InlineData("SELECT x.* FROM v AS x;", "id,s,n")]
    [InlineData("SELECT dbo.v.* FROM v;", "id,s,n")]
    [InlineData("SELECT s, id FROM v;", "s,id")]
    [InlineData("SELECT v.n FROM v;", "n")]
    [InlineData("SELECT * FROM outerv;", "id,s,n")]
    [InlineData("SELECT * FROM v JOIN u ON v.id = u.id;", "id,s,n,id,n")]
    public void BindsViews(string sql, string names)
    {
        Assert.Equal(names, Names(sql));
    }

    [Fact]
    public void AViewIsAnAnchorOverItsBody()
    {
        var (tree, _, _) = Bind("SELECT * FROM v;");

        Assert.Equal("SelectQuery(Project(ViewAnchor(Project(Join(Get,Get)))))", BoundSelectPipelineTests.Shape(tree));
    }

    [Theory]
    [InlineData("SELECT missing FROM v;", 207)]
    [InlineData("SELECT * FROM selfv;", 4429)]
    [InlineData("SELECT * FROM broken;", 207)]
    public void ReportsViewErrors(string sql, int number)
    {
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Bind(sql)).Number);
    }

    [Theory]
    [InlineData("SELECT * FROM stale;")]
    [InlineData("SELECT * FROM plainv;")]
    public void AViewWhoseStoredColumnsDifferFromItsBodyIsNotBound(string sql)
    {
        Assert.Throws<NotSupportedException>(() => Bind(sql));
    }

    private static DatabaseCatalog Derived(params string[] scripts)
    {
        var parsed = scripts.Select((script, index) => SqlScriptParser.ParseText($"{index}.sql", script)).ToList();
        var catalog = CatalogBuilder.Build(parsed);
        ScriptViewColumns.Fill(catalog, parsed);
        return catalog;
    }

    [Fact]
    public void ScriptViewColumnsAreBoundAtTheCreateStatement()
    {
        var catalog = Derived("""
            CREATE TABLE a(id int IDENTITY, s varchar(5) COLLATE SQL_Latin1_General_CP1_CI_AS NULL);
            GO
            CREATE VIEW v AS SELECT id, s FROM a;
            GO
            CREATE VIEW w(k) AS SELECT id FROM v;
            GO
            ALTER TABLE a ADD later int;
            """);

        Assert.True(catalog.TryGetViewStoredColumns("dbo.v", out var columns));
        Assert.Equal(["id", "s"], columns.Select(column => column.Name));
        Assert.Equal([true, false], columns.Select(column => column.IsIdentity));
        Assert.Equal([false, true], columns.Select(column => column.IsNullable));
        Assert.True(catalog.TryGetViewStoredColumns("dbo.w", out var outer));
        Assert.Equal("k", Assert.Single(outer).Name);
    }

    [Theory]
    [InlineData("CREATE VIEW v AS SELECT id FROM a;\nGO\nCREATE TABLE a(id int);", null)]
    [InlineData("CREATE VIEW v AS SELECT id FROM a;", "CREATE TABLE a(id int);")]
    [InlineData("CREATE TABLE a(id int);\nGO\nCREATE VIEW v AS SELECT id FROM a;", "ALTER TABLE a ADD n int;")]
    [InlineData("CREATE TABLE a(id int);\nGO\nCREATE VIEW v AS SELECT id FROM a;", "EXEC sp_rename 'a', 'b';")]
    [InlineData("CREATE TABLE a(id int);\nGO\nCREATE VIEW v AS SELECT id + 1 FROM a;", null)]
    public void ScriptViewColumnsStayEmptyWithoutAKnownOrder(string first, string? second)
    {
        var scripts = new[] { first, second }.OfType<string>().Select(script => script.Replace("\\n", "\n", StringComparison.Ordinal));

        Assert.False(Derived([.. scripts]).TryGetViewStoredColumns("dbo.v", out _));
    }

    [Fact]
    public void TheShadowBindsAViewFromItsScript()
    {
        var parsed = SqlScriptParser.ParseText("q.sql", "CREATE TABLE a(id int);\nGO\nCREATE VIEW v AS SELECT id FROM a;\nGO\nSELECT * FROM v;");
        var shadow = new BoundPipelineShadow();

        shadow.Run([parsed], CatalogBuilder.Build([parsed]));

        Assert.Equal(BoundPipelineOutcome.Bound, shadow.Records[^1].Outcome);
    }

    [Theory]
    [InlineData("SELECT v.s FROM v LEFT JOIN b AS x ON x.id = v.id WHERE v.s = N'z' GROUP BY v.s;", 0)]
    [InlineData("SELECT v.s, SUM(v.n) FROM v LEFT JOIN b AS x ON x.id = v.id WHERE v.s = N'z' GROUP BY v.s;", 0)]
    [InlineData("SELECT v.id FROM v LEFT JOIN b AS x ON x.id = v.id WHERE v.s = N'z' GROUP BY v.s;", 8120)]
    public void BindsAFilteredGroupedViewJoin(string sql, int error)
    {
        if (error != 0)
        {
            Assert.Equal(error, Assert.Throws<EngineErrorException>(() => Bind(sql)).Number);
            return;
        }

        var output = Bind(sql).Output[0];
        Assert.Equal(SqlTypeCategory.VarChar, SqlTypeInfo.ToSqlType(output.Type, _ => null)!.Category);
    }

    [Fact]
    public void AStarMarksTheTableAndTheQuery()
    {
        var (tree, _, _) = Bind("SELECT * FROM u;");

        Assert.Equal("SelectQuery(Project(Get))", BoundSelectPipelineTests.Shape(tree));
    }
}
