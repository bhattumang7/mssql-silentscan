using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class BoundSelectPipelineTests
{
    private const string Schema = """
        CREATE TABLE a(id int NOT NULL, k varchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS);
        CREATE TABLE b(id int, n bigint);
        GO
        CREATE TYPE code FROM int;
        """;

    private const string View = "CREATE VIEW v AS SELECT a.id, a.k, b.n FROM a JOIN b ON a.id = b.id;";

    [Theory]
    [InlineData("CREATE TABLE t(id int NOT NULL PRIMARY KEY NONCLUSTERED) WITH (MEMORY_OPTIMIZED = ON);", "expression checks for memory-optimized tables")]
    [InlineData("CREATE TABLE t(id int, x varchar(max) COLLATE Latin1_General_BIN2, INDEX i CLUSTERED COLUMNSTORE);", "LoadColumnsHelper: large column under a clustered columnstore index")]
    public void LoadingAColumnNamesTheStepThatIsNotPorted(string table, string member)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", table)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", "SELECT id FROM t;").Fragment).Batches[0].Statements.OfType<SelectStatement>().Single();
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);

        var raised = Assert.Throws<NotSupportedException>(() => binder.Bind(new QueryTreeBuilder(session, binder.Arena).Build(statement)));

        Assert.Equal(member, raised.Message);
    }

    private static (BoundExpression Tree, IReadOnlyList<BoundOutputColumn> Output) Bind(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        catalog.AddViewDefinitionText("dbo.v", View);
        catalog.AddViewCompiledColumns("dbo.v", ["id", "k", "n"]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment).Batches[0].Statements.OfType<SelectStatement>().Single();
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);
        var tree = new QueryTreeBuilder(session, binder.Arena).Build(statement);
        var output = binder.Bind(tree);
        return (tree, output);
    }

    [Theory]
    [InlineData("SELECT k FROM a GROUP BY id;", 8120)]
    [InlineData("SELECT k FROM a GROUP BY k HAVING id > 1;", 8121)]
    [InlineData("SELECT 1 FROM a GROUP BY 1;", 164)]
    [InlineData("SELECT SUM(id), k FROM a;", 8120)]
    [InlineData("SELECT nosuch FROM a;", 207)]
    public void ReportsTheEngineErrorNumber(string sql, int number)
    {
        var raised = Assert.Throws<EngineErrorException>(() => Bind(sql));

        Assert.Equal(number, raised.Number);
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM a;", TdsTypeCode.SqlInt)]
    [InlineData("SELECT COUNT_BIG(id) FROM a;", TdsTypeCode.BigInt)]
    [InlineData("SELECT MAX(n) FROM b;", TdsTypeCode.BigInt)]
    public void TypesAggregates(string sql, byte type)
    {
        Assert.Equal(type, Assert.Single(Bind(sql).Output).Type.Xvt);
    }

    [Theory]
    [InlineData("SELECT SUM(COUNT(id)) FROM a;", 130)]
    [InlineData("SELECT k FROM a GROUP BY COUNT(id);", 144)]
    [InlineData("SELECT id FROM a WHERE COUNT(id) > 1;", 147)]
    [InlineData("SELECT a.id FROM a JOIN b ON COUNT(a.id) > 1;", 1015)]
    [InlineData("SELECT SUM(id), k FROM a;", 8120)]
    public void RaisesTheAggregateErrors(string sql, int number)
    {
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Bind(sql)).Number);
    }

    [Theory]
    [InlineData("SELECT 1 FROM a x, b x;", 1011)]
    [InlineData("SELECT 1 FROM a, b a;", 1012)]
    [InlineData("SELECT 1 FROM b a, a;", 1012)]
    [InlineData("SELECT 1 FROM a, a;", 1013)]
    [InlineData("SELECT 1 FROM a, dbo.a;", 1013)]
    [InlineData("SELECT 1 FROM a JOIN a ON 1 = 0;", 1013)]
    [InlineData("SELECT 1 FROM a CROSS APPLY a;", 1013)]
    [InlineData("SELECT id FROM a, b;", 209)]
    public void RaisesTheJoinErrors(string sql, int number)
    {
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Bind(sql)).Number);
    }

    [Theory]
    [InlineData("SELECT a.id FROM a, b;", "SelectQuery(Project(Join(Get,Get)))")]
    [InlineData("SELECT a.id FROM a JOIN b ON a.id = b.id;", "SelectQuery(Project(Join(Get,Get)))")]
    [InlineData("SELECT a.id FROM a CROSS JOIN b;", "SelectQuery(Project(Join(Get,Get)))")]
    [InlineData("SELECT a.id FROM a CROSS APPLY b;", "SelectQuery(Project(Apply(Get,Get)))")]
    [InlineData("SELECT a.id FROM a, b, b c;", "SelectQuery(Project(Join(Join(Get,Get),Get)))")]
    [InlineData("SELECT DISTINCT a.k FROM a;", "SelectQuery(GroupBy(Project(Get)))")]
    [InlineData("SELECT COUNT(*), MAX(id), COUNT(*) FROM a;", "SelectQuery(Project(GroupBy(Get)))")]
    [InlineData("SELECT a.k, COUNT(*) FROM a GROUP BY a.k HAVING MAX(a.id) > 1;", "SelectQuery(Project(Select(GroupBy(Get))))")]
    [InlineData("SELECT a.k FROM a WHERE a.id > 1 GROUP BY a.k HAVING a.k > 1;", "SelectQuery(Project(Select(GroupBy(Select(Get)))))")]
    public void BindsJoinTrees(string sql, string shape)
    {
        Assert.Equal(shape, Shape(Bind(sql).Tree));
    }

    [Theory]
    [InlineData("SELECT a.id FROM a LEFT JOIN b ON a.id = b.id;", true)]
    [InlineData("SELECT a.id FROM b RIGHT JOIN a ON a.id = b.id;", true)]
    [InlineData("SELECT a.id FROM b LEFT JOIN a ON a.id = b.id;", false)]
    public void OuterJoinsClearTheNotNullBitOfTheExtendedSide(string sql, bool notNull)
    {
        Assert.Equal(notNull, (Bind(sql).Output[0].Type.Flags & 1) != 0);
    }

    [Theory]
    [InlineData("SELECT NEWSEQUENTIALID() FROM a;", 302)]
    [InlineData("SELECT CAST(id AS code) FROM a;", 243)]
    [InlineData("SELECT CAST(id AS nvarchar(4001)) FROM a;", 131)]
    public void RaisesTheScalarBindErrors(string sql, int number)
    {
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Bind(sql)).Number);
    }

    [Theory]
    [InlineData("SELECT id FROM a WHERE k IS NULL;", 0x42)]
    [InlineData("SELECT id FROM a WHERE k IS NOT NULL;", 0x25)]
    public void BindsTheNullTestsWithTheEngineOperatorCodes(string sql, int kind)
    {
        var predicate = Bind(sql).Tree.Children[0]!.Children[0]!.Children[1]!;

        Assert.Equal(kind, Assert.IsType<BoundComparison>(predicate.Operator).Kind);
    }

    [Fact]
    public void PushesANegationDownToTheComparisons()
    {
        var tree = Bind("SELECT id FROM a WHERE NOT (id = 1 AND (k IS NULL AND id > 2));").Tree;
        var filter = tree.Children[0]!.Children[0]!;
        var predicate = filter.Children[1]!;

        Assert.Equal(BoundLogical.OrKind, Assert.IsType<BoundLogical>(predicate.Operator).Kind);
        Assert.Equal(
            [OperatorTypeCallbacks.NotEqualKind, OperatorTypeCallbacks.IsNotKind, BoundComparison.LessOrEqualKind],
            predicate.Children.Select(child => Assert.IsType<BoundComparison>(child!.Operator).Kind));
    }

    [Fact]
    public void ReadsLeftAsSubstring()
    {
        var tree = Bind("SELECT LEFT(k, 1) FROM a;").Tree;
        var element = tree.Children[0]!.Children[1]!.Children[0]!;

        Assert.Equal("substring", Assert.IsType<BoundIntrinsic>(element.Children[0]!.Operator).Entry.Name, ignoreCase: true);
        Assert.Equal(3, element.Children[0]!.Children.Length);
    }

    [Fact]
    public void DropsAConversionToTheOwnTypeOfTheOperand()
    {
        var tree = Bind("SELECT CAST(1 AS int) FROM a;").Tree;
        var element = tree.Children[0]!.Children[1]!.Children[0]!;

        Assert.IsType<BoundConstant>(element.Children[0]!.Operator);
    }
    [Theory]
    [InlineData("SELECT CAST(id AS decimal) FROM a;", TdsTypeCode.SqlDecimal, 18, 0, 0)]
    [InlineData("SELECT CAST(id AS float(24)) FROM a;", TdsTypeCode.Real, 0, 0, 0)]
    [InlineData("SELECT CAST(id AS float) FROM a;", TdsTypeCode.SqlFloat, 0, 0, 0)]
    [InlineData("SELECT CAST(id AS varchar) FROM a;", TdsTypeCode.VarChar, 0, 0, 30)]
    public void CompletesAConversionTarget(string sql, byte type, int precision, int scale, int length)
    {
        var target = Assert.Single(Bind(sql).Output).Type;

        Assert.Equal(type, target.Xvt);
        if (precision != 0)
        {
            Assert.Equal((precision, scale), (target.Precision, target.Scale));
        }

        if (length != 0)
        {
            Assert.Equal(length, target.Length);
        }
    }

    internal static string Shape(BoundExpression node)
    {
        var name = node.Operator.GetType().Name.Replace("Operator", string.Empty, StringComparison.Ordinal);
        var children = node.Children.Where(child => child?.Operator is SilentScan.Core.Optimizer.Ir.Operators.RelationalOperator).ToArray();
        return children.Length == 0 ? name : $"{name}({string.Join(",", children.Select(child => Shape(child!)))})";
    }

    [Fact]
    public void AColumnBeforeTheFirstAggregateNamesTheStepThatIsNotRead()
    {
        Assert.StartsWith("SetGrouped", Assert.Throws<NotSupportedException>(() => Bind("SELECT k, SUM(id) FROM a;")).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT id + 1 FROM a;", TdsTypeCode.SqlInt)]
    [InlineData("SELECT LEFT(k, 1) FROM a;", TdsTypeCode.VarChar)]
    [InlineData("SELECT LEN(k) FROM a;", TdsTypeCode.SqlInt)]
    [InlineData("SELECT DATEPART(year, GETDATE()) FROM a;", TdsTypeCode.SqlInt)]
    [InlineData("SELECT CAST(id AS bigint) FROM a;", TdsTypeCode.BigInt)]
    [InlineData("SELECT CASE WHEN id > 1 THEN 1 ELSE 2 END FROM a;", TdsTypeCode.SqlInt)]
    [InlineData("SELECT CASE id WHEN 1 THEN n END FROM b;", TdsTypeCode.BigInt)]
    [InlineData("SELECT COALESCE(n, id) FROM b;", TdsTypeCode.BigInt)]
    [InlineData("SELECT id FROM a WHERE k IS NULL;", TdsTypeCode.SqlInt)]
    [InlineData("SELECT id FROM a WHERE id IN (1, 2) AND id NOT BETWEEN 3 AND 4;", TdsTypeCode.SqlInt)]
    [InlineData("SELECT CHOOSE(id, 1, 2) FROM a;", TdsTypeCode.SqlInt)]
    [InlineData("SELECT id + -id * 2 FROM a;", TdsTypeCode.SqlInt)]
    [InlineData("SELECT id + (1 + 2) FROM a;", TdsTypeCode.SqlInt)]
    public void BindsScalarForms(string sql, byte type)
    {
        Assert.Equal(type, Assert.Single(Bind(sql).Output).Type.Xvt);
    }

    [Fact]
    public void AColumnOutsideTheAggregateInItsElementRaises8120()
    {
        Assert.Equal(8120, Assert.Throws<EngineErrorException>(() => Bind("SELECT id + COUNT(k) FROM a;")).Number);
    }

    [Theory]
    [InlineData("SELECT z.id FROM a;", "multi-part name that no table prefix matches")]
    [InlineData("SELECT v.k FROM v;", "LoadViewColumns: stored view column descriptors")]
    [InlineData("SELECT TOP 3 a.k FROM a;", "BindTop")]
    [InlineData("SELECT id FROM a WHERE k LIKE 'x%';", "transform of function like")]
    [InlineData("SELECT CAST(id AS int) FROM a;", "conversion of a column to its own type: the column guard of the conversion transform")]
    [InlineData("SELECT CAST(k AS vector(3)) FROM a;", "conversion to vector")]
    [InlineData("SELECT BINARY_CHECKSUM(id) FROM a;", "result type derivation of binary_checksum")]
    [InlineData("SELECT k COLLATE Latin1_General_BIN2 FROM a;", "COLLATE clause")]
    public void NamesWhatIsNotBound(string sql, string member)
    {
        Assert.Equal(member, Assert.Throws<NotSupportedException>(() => Bind(sql)).Message);
    }
}
