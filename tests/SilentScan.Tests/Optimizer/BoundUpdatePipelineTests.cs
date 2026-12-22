using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class BoundUpdatePipelineTests
{
    private const string Schema = """
        CREATE TABLE t(id int IDENTITY, a int, b varchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS, d date);
        CREATE TABLE u(id int, c varchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS);
        """;

    private static (BoundExpression Tree, TableBinding Target) Bind(string sql, BindSettings? settings = null)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment).Batches[0].Statements.OfType<UpdateStatement>().Single();
        var session = BindSession.For(catalog);
        if (settings is not null)
        {
            session = new BindSession { Settings = settings, Catalog = session.Catalog, Collations = session.Collations };
        }

        var binder = new SelectBinder(session);
        var tree = new QueryTreeBuilder(session, binder.Arena).Build(statement);
        return (tree, binder.BindModification(tree));
    }

    private static IReadOnlyList<BoundExpression> Elements(BoundExpression tree)
    {
        var project = tree.Children[0]!.Children[0]!;
        Assert.IsType<ProjectOperator>(project.Operator);
        return [.. project.Children[1]!.Children.Select(child => child!)];
    }

    [Fact]
    public void AnUpdateThroughAJoinProjectsTheAssignedValues()
    {
        var (tree, target) = Bind("UPDATE t SET a = 1, b = c FROM t JOIN u ON t.id = u.id;");

        var elements = Elements(tree);
        Assert.Equal("t", target.DisplayName);
        Assert.Equal(["a", "b"], elements.Select(element => ((SelectElementOperator)element.Operator).Value.Name));
        Assert.IsType<BoundConstant>(elements[0].Children[0]!.Operator);
        Assert.IsType<IdentifierOperator>(elements[1].Children[0]!.Operator);
    }

    [Theory]
    [InlineData("UPDATE t SET a = 'x';", null)]
    [InlineData("UPDATE t SET b = 1;", false)]
    [InlineData("UPDATE t SET b = 1;", true)]
    public void AValueOfAnotherTypeIsConvertedToTheColumnType(string sql, bool? largeLiteral) =>
        Assert.IsType<BoundConvert>(Elements(Bind(sql, new BindSettings { LargeLiteralOption = largeLiteral }).Tree)[0].Children[0]!.Operator);

    [Fact]
    public void AStringConversionNeedsTheSessionOption() =>
        Assert.Equal(
            "LargeLiteralOptionOn is not supplied by the tool.",
            Assert.Throws<NotSupportedException>(() => Bind("UPDATE t SET b = 1;")).Message);

    [Theory]
    [InlineData("UPDATE t SET a = 1 WHERE b = 'x';")]
    [InlineData("UPDATE x SET a = 1 FROM t AS x;")]
    [InlineData("UPDATE x SET x.a = 1 FROM t AS x;")]
    [InlineData("UPDATE t SET t.a = 1 FROM t AS x;")]
    [InlineData("UPDATE t SET a = NULL FROM u;")]
    public void TheTargetResolvesAgainstTheSource(string sql) => Assert.Equal("t", Bind(sql).Target.DisplayName);

    [Theory]
    [InlineData("UPDATE t SET nosuch = 1;", 207)]
    [InlineData("UPDATE t SET a = 1 WHERE nosuch = 1;", 207)]
    [InlineData("UPDATE t SET a = 1, a = 2;", 264)]
    [InlineData("UPDATE t SET id = 1;", 8102)]
    [InlineData("UPDATE t SET a = d;", 206)]
    [InlineData("UPDATE t SET a = 1 WHERE SUM(a) = 1;", 147)]
    public void ReportsTheEngineErrorNumber(string sql, int number) =>
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Bind(sql)).Number);

    [Fact]
    public void AnInternalStatementSkipsTheHistoryChecks() =>
        Assert.Equal("t", Bind("UPDATE t SET a = 1;", new BindSettings { InternalExecution = true }).Target.DisplayName);

    [Theory]
    [InlineData("UPDATE t SET @v = 1;", "a SET item that assigns a variable or calls a mutator")]
    [InlineData("UPDATE t SET a += 1;", "a compound assignment")]
    [InlineData("UPDATE t SET a = DEFAULT;", "SET column = DEFAULT")]
    [InlineData("UPDATE t SET a = SUM(a);", "FValidateAggregate in state 4")]
    [InlineData("UPDATE TOP (1) t SET a = 1;", "TOP in a data modification statement")]
    [InlineData("UPDATE t SET a = 1 OUTPUT inserted.a;", "OUTPUT")]
    public void AnUnportedClauseIsNamed(string sql, string name) =>
        Assert.Equal(name, Assert.Throws<NotSupportedException>(() => Bind(sql)).Message);

    [Theory]
    [InlineData("data modification binding on a warehouse instance", true, false, false)]
    [InlineData("security policies on a data modification target", false, true, false)]
    [InlineData("the column fix up of an internal assignment after ALTER TABLE", false, false, true)]
    public void AnUnportedStepOfTheStatementIsNamed(string name, bool warehouse, bool policies, bool fixUp) =>
        Assert.Equal(
            name,
            Assert.Throws<NotSupportedException>(() => Bind(
                "UPDATE t SET a = 1;",
                new BindSettings { WarehouseInstance = warehouse, HasSecurityPolicies = policies, InternalColumnAssignment = fixUp })).Message);

    [Fact]
    public void TheTargetColumnsAreMarkedAsUsed()
    {
        var (tree, target) = Bind("UPDATE t SET a = 1;");

        var grouping = ((GroupByOperator)tree.Children[0]!.Children[0]!.Children[0]!.Operator).Grouping;
        Assert.True(target.IsModificationTarget);
        Assert.All(grouping, column => Assert.True(Assert.IsType<TableColumnValueReference>(column).MarkedUsed));
    }

    [Theory]
    [InlineData(true, 3, ModificationTargetChecks.ReadOnlyParameterModification)]
    [InlineData(false, 3, null)]
    public void AReadOnlyParameterIsNotModified(bool readOnly, int state, int? number)
    {
        var errors = new BindErrors();

        ModificationTargetChecks.CheckReadOnlyParameter(new TableBinding { IsReadOnlyParameter = readOnly }, state, errors);

        Assert.Equal(number is { } expected ? [expected] : [], errors.Raised.Select(raised => raised.Number));
    }

    [Fact]
    public void ATargetOutsideAViewHasNoCheckOption()
    {
        var (tree, target) = Bind("UPDATE t SET a = 1;");

        Assert.Null(CheckOptionSearch.Find(tree, target));
    }

    [Theory]
    [InlineData(false, ModificationTargetChecks.SeveralBaseTables)]
    [InlineData(true, ModificationTargetChecks.SeveralBaseTablesInView)]
    public void AssignedColumnsOfTwoTablesAreNotUpdatable(bool viewAnchor, int number)
    {
        var errors = new BindErrors();
        var columns = new[] { Column(new TableBinding()), Column(new TableBinding()) };

        var raised = Assert.Throws<EngineErrorException>(() => ModificationTargetChecks.SingleAssignedTable(columns, viewAnchor, errors));

        Assert.Equal(number, raised.Number);
    }

    [Fact]
    public void AssignedColumnsOfOneTableChooseIt()
    {
        var table = new TableBinding();

        Assert.Same(table, ModificationTargetChecks.SingleAssignedTable([Column(table), Column(table)], false, new BindErrors()));
    }

    [Theory]
    [InlineData(TdsTypeCode.Timestamp, false, false, new[] { ModificationTargetChecks.TimestampAssignment })]
    [InlineData(TdsTypeCode.Timestamp, false, true, new int[0])]
    [InlineData(TdsTypeCode.VarChar, true, false, new[] { ModificationTargetChecks.IdentityAssignment })]
    [InlineData(TdsTypeCode.VarChar, false, false, new int[0])]
    public void SomeColumnsDoNotAcceptAValue(byte typeCode, bool identity, bool internalAssignment, int[] numbers)
    {
        var errors = new BindErrors();
        var column = new TableColumnValueReference(
            "a", TypeInfoConstruction.Init(typeCode), new TableBinding(), 0, StringComparer.OrdinalIgnoreCase);

        ModificationTargetChecks.CheckAssignable(column, identity, 1, new BindSettings { InternalColumnAssignment = internalAssignment }, errors);

        Assert.Equal(numbers, errors.Raised.Select(raised => raised.Number));
    }

    private static TableColumnValueReference Column(TableBinding table) =>
        new("a", BoundOperator.EmptyType, table, 0, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void AssignedColumnsBelongToTheTargetCopyAndValuesToTheTableThatIsRead()
    {
        var (tree, target) = Bind("UPDATE t SET a = id;");

        var element = Elements(tree)[0];
        var value = (TableColumnValueReference)((IdentifierOperator)element.Children[0]!.Operator).Value;
        Assert.NotSame(target, value.Table);
        Assert.Equal(target.ObjectId, value.Table.ObjectId);
        Assert.Equal(3, tree.Children[0]!.Children.Length);
        Assert.IsType<ConstantListOperator>(tree.Children[0]!.Children[1]!.Operator);
        Assert.IsType<ExpressionListOperator>(tree.Children[0]!.Children[2]!.Operator);
    }
}
