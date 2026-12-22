using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class BoundModificationPipelineTests
{
    private const string Schema = """
        CREATE TABLE t(x int NOT NULL, y varchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS);
        CREATE TABLE u(x int, z int);
        CREATE TABLE w(x int, y AS x);
        """;

    private static (BoundExpression Tree, TableBinding Target) Bind(string sql, BindSettings? settings = null)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment).Batches[0].Statements.OfType<DeleteStatement>().Single();
        var session = BindSession.For(catalog);
        if (settings is not null)
        {
            session = new BindSession { Settings = settings, Catalog = session.Catalog, Collations = session.Collations };
        }

        var binder = new SelectBinder(session);
        var tree = new QueryTreeBuilder(session, binder.Arena).Build(statement);
        return (tree, binder.BindModification(tree));
    }

    [Fact]
    public void ADeleteWithAFilterBindsTheTargetAndGroupsItsRows()
    {
        var (tree, target) = Bind("DELETE FROM t WHERE x = 1;");

        var delete = Assert.IsType<BoundExpression>(tree.Children[0]);
        var top = delete.Children[0]!;
        var grouping = Assert.IsType<GroupByOperator>(top.Operator).Grouping;
        var filter = top.Children[0]!;
        Assert.Equal("t", target.DisplayName);
        Assert.Equal(["x", "y"], grouping.Select(column => column.Name));
        Assert.IsType<SelectOperator>(filter.Operator);
        Assert.IsType<GetOperator>(filter.Children[0]!.Operator);
    }

    [Theory]
    [InlineData("DELETE t;")]
    [InlineData("DELETE FROM t FROM t;")]
    [InlineData("DELETE a FROM t AS a;")]
    [InlineData("DELETE FROM t FROM t AS a WHERE a.x = 1;")]
    [InlineData("DELETE FROM t FROM u WHERE t.x = u.x;")]
    public void TheTargetResolvesAgainstTheSource(string sql) => Assert.Equal("t", Bind(sql).Target.DisplayName);

    [Theory]
    [InlineData("DELETE FROM t WHERE nosuch = 1;", 207)]
    [InlineData("DELETE FROM t FROM t AS a, t AS b;", 8154)]
    [InlineData("DELETE FROM t FROM u WHERE x = 1;", 209)]
    public void ReportsTheEngineErrorNumber(string sql, int number) =>
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Bind(sql)).Number);

    [Theory]
    [InlineData("DELETE TOP (1) FROM t;", "TOP in a data modification statement")]
    [InlineData("DELETE FROM t OUTPUT deleted.x;", "OUTPUT")]
    [InlineData("DELETE FROM t WHERE CURRENT OF c;", "WHERE CURRENT OF")]
    public void AnUnportedClauseIsNamed(string sql, string name) =>
        Assert.Equal(name, Assert.Throws<NotSupportedException>(() => Bind(sql)).Message);

    [Fact]
    public void ARowCountLimitNamesTheStepThatIsNotPorted() =>
        Assert.Equal(
            "a row count TOP in a data modification statement",
            Assert.Throws<NotSupportedException>(() => Bind("DELETE FROM t;", new BindSettings { AddsRowCountTop = true })).Message);

    [Theory]
    [InlineData(true, false, ModificationTargetChecks.TemporalHistoryModification)]
    [InlineData(false, false, null)]
    [InlineData(true, true, null)]
    public void AHistoryTableIsNotModified(bool history, bool internalExecution, int? number)
    {
        var errors = new BindErrors();

        ModificationTargetChecks.CheckModified(new TableBinding(), history, true, new BindSettings { InternalExecution = internalExecution }, errors);

        Assert.Equal(number is { } expected ? [expected] : [], errors.Raised.Select(raised => raised.Number));
    }

    [Theory]
    [InlineData((byte)0x10, false, new[] { ModificationTargetChecks.AppendOnlyModification })]
    [InlineData((byte)0x10, true, new int[0])]
    [InlineData((byte)0x08, false, new int[0])]
    public void AnAppendOnlyLedgerTableIsNotModified(byte attributes, bool allowed, int[] numbers)
    {
        var errors = new BindErrors();
        var table = new TableBinding { TypeCode = TableObjectKinds.UserTable, AttributeByte28 = attributes };

        ModificationTargetChecks.CheckModified(table, false, true, new BindSettings { AllowsAppendOnlyModification = allowed }, errors);

        Assert.Equal(numbers, errors.Raised.Select(raised => raised.Number));
    }

    [Theory]
    [InlineData(false, 5, 4420)]
    [InlineData(true, 5, 4405)]
    [InlineData(false, 6, 4421)]
    public void ATargetWithoutOneBaseTableIsNotUpdatable(bool viewAnchor, int reason, int number)
    {
        var errors = new BindErrors();

        var raised = Assert.Throws<EngineErrorException>(() => ModificationTargetChecks.ReportNotUpdatable(viewAnchor, reason, errors));

        Assert.Equal(number, raised.Number);
        Assert.Equal([number, ModificationTargetChecks.DerivedColumnNotUpdatable], errors.Raised.Select(error => error.Number));
    }

    [Fact]
    public void TheDeletedTableIsACopyOfTheTableThatIsRead()
    {
        var (tree, target) = Bind("DELETE FROM t WHERE x = 1;");

        var delete = tree.Children[0]!;
        var top = delete.Children[0]!;
        var read = ((GetOperator)top.Children[0]!.Children[0]!.Operator).Table!;
        Assert.NotSame(read, target);
        Assert.Equal(read.ObjectId, target.ObjectId);
        Assert.NotEqual(read.QueryOrdinal, target.QueryOrdinal);
        Assert.All(
            ((GroupByOperator)top.Operator).Grouping,
            column => Assert.Same(read, Assert.IsType<TableColumnValueReference>(column).Table));
        Assert.Equal(2, delete.Children.Length);
        Assert.IsType<ConstantListOperator>(delete.Children[1]!.Operator);
    }

    [Theory]
    [InlineData(false, typeof(EngineErrorException))]
    [InlineData(true, typeof(NotSupportedException))]
    public void AnErrorEndsTheBindingOrNamesTheStepThatIsNotPorted(bool keepsBinding, Type expected) =>
        Assert.Throws(expected, () => Bind("DELETE FROM t WHERE nosuch = 1;", new BindSettings { KeepsBindingAfterErrors = keepsBinding }));

    [Theory]
    [InlineData(0u, TableObjectKinds.UserTable, false, true)]
    [InlineData(6u, TableObjectKinds.UserTable, false, false)]
    [InlineData(10u, TableObjectKinds.UserTable, false, false)]
    [InlineData(0u, TableObjectKinds.Synonym, false, false)]
    [InlineData(0u, TableObjectKinds.UserTable, true, false)]
    public void ColumnReferencesAreCopiedOnlyForTheKindsThatOwnThem(uint kind, ushort type, bool shares, bool copies) =>
        Assert.Equal(copies, new TableBinding { Kind = kind, TypeCode = type, SharesColumnReferences = shares }.CopiesColumnReferences);

    [Fact]
    public void ACopyKeepsTheAttributesAndIsNotYetRegistered()
    {
        var source = new TableBinding { ObjectId = 7, QueryOrdinal = 3, Enclosing = new TableBinding { ObjectId = 8 } };

        var copy = source.Copy();

        Assert.Equal(7u, copy.ObjectId);
        Assert.Equal(0u, copy.QueryOrdinal);
        Assert.NotSame(source.Enclosing, copy.Enclosing);
        Assert.Equal(8u, copy.Enclosing!.ObjectId);
    }

    [Fact]
    public void ACopyOfSpecialColumnReferencesIsNamed()
    {
        var (_, target) = Bind("DELETE FROM t;");
        var column = new ComputedValueReference("c", 0, false);

        Assert.Throws<NotSupportedException>(() => new TableBinding { Special4Column = column }.Copy());
        Assert.NotSame(target, target.Copy());
    }

    [Fact]
    public void ATargetWithAComputedColumnNamesTheStepThatIsNotPorted() =>
        Assert.Equal(
            "the copy of computed column expressions of table metadata",
            Assert.Throws<NotSupportedException>(() => Bind("DELETE FROM w;")).Message);
}
