using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class ConstantFoldingPipelineTests
{
    internal const string Schema = "CREATE TABLE dbo.a(id int NOT NULL, k varchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS);";

    private const string Arena = "arena";

    internal static BoundExpression Projected(string expression)
    {
        var tree = Bind($"SELECT {expression} FROM a;");
        return tree.Children[0]!.Children[1]!.Children[0]!.Children[0]!;
    }

    private static BoundExpression Bind(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment).Batches[0].Statements.OfType<SelectStatement>().Single();
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);
        var tree = new QueryTreeBuilder(session, binder.Arena).Build(statement);
        binder.Bind(tree);
        return tree;
    }

    [Theory]
    [InlineData("1 + 2", "3", TdsTypeCode.SqlInt)]
    [InlineData("7 / 2", "3", TdsTypeCode.SqlInt)]
    [InlineData("-7 / 2", "-3", TdsTypeCode.SqlInt)]
    [InlineData("-7 % 2", "-1", TdsTypeCode.SqlInt)]
    [InlineData("6 & 3", "2", TdsTypeCode.SqlInt)]
    [InlineData("6 | 3", "7", TdsTypeCode.SqlInt)]
    [InlineData("6 ^ 3", "5", TdsTypeCode.SqlInt)]
    [InlineData("~5", "-6", TdsTypeCode.SqlInt)]
    [InlineData("-(1 + 2)", "-3", TdsTypeCode.SqlInt)]
    [InlineData("(1 + 2) * 3", "9", TdsTypeCode.SqlInt)]
    [InlineData("1.5 + 2.25", "3.75", TdsTypeCode.SqlDecimal)]
    [InlineData("1.5 * 1.5", "2.25", TdsTypeCode.SqlDecimal)]
    [InlineData("1.0 / 4", "0.250000", TdsTypeCode.SqlDecimal)]
    [InlineData("'ab' + 'cd'", "abcd", TdsTypeCode.VarChar)]
    [InlineData("N'a' + 'b'", "ab", TdsTypeCode.NVarChar)]
    [InlineData("CAST(1.25 AS decimal(3,1))", "1.3", TdsTypeCode.SqlDecimal)]
    [InlineData("CAST(-1.25 AS decimal(3,1))", "-1.3", TdsTypeCode.SqlDecimal)]
    [InlineData("CAST(1.9 AS int)", "1", TdsTypeCode.SqlInt)]
    [InlineData("CAST(-1.9 AS int)", "-1", TdsTypeCode.SqlInt)]
    [InlineData("CAST('  12 ' AS int)", "12", TdsTypeCode.SqlInt)]
    [InlineData("CAST('' AS int)", "0", TdsTypeCode.SqlInt)]
    [InlineData("CAST(2 AS bit)", "1", TdsTypeCode.Bit)]
    [InlineData("CAST(123 AS char(5))", "123  ", TdsTypeCode.SqlChar)]
    [InlineData("CAST('abcdef' AS varchar(3))", "abc", TdsTypeCode.VarChar)]
    [InlineData("CONVERT(varchar(10), 42)", "42", TdsTypeCode.VarChar)]
    public void FoldsToTheValue(string expression, string value, byte type)
    {
        var constant = Assert.IsType<BoundConstant>(Projected(expression).Operator);

        Assert.Equal(value, constant.Value.Text);
        Assert.Equal(type, constant.Type.Xvt == TdsTypeCode.Numeric ? TdsTypeCode.SqlDecimal : constant.Type.Xvt);
        Assert.False(constant.Value.IsNull);
        Assert.True(constant.ProducedByFold);
    }

    [Theory]
    [InlineData("1 + NULL")]
    [InlineData("CAST(NULL AS int)")]
    public void ANullOperandFoldsToNull(string expression)
    {
        var constant = Assert.IsType<BoundConstant>(Projected(expression).Operator);

        Assert.True(constant.Value.IsNull);
        Assert.Equal(0, constant.Type.Flags & 1);
    }

    [Theory]
    [InlineData("1 / 0")]
    [InlineData("1 % 0")]
    [InlineData("2147483647 + 1")]
    [InlineData("CAST(300 AS tinyint)")]
    [InlineData("CAST('abc' AS int)")]
    [InlineData("CAST('1' AS float)")]
    [InlineData("10.0 / 3")]
    public void LeavesWhatFailsOrIsNotEvaluatedExactly(string expression)
    {
        Assert.IsNotType<BoundConstant>(Projected(expression).Operator);
    }

    [Theory]
    [InlineData("1 = 1", 1)]
    [InlineData("1 > 2", 0)]
    [InlineData("1 <> 1.0", 0)]
    [InlineData("'a' = 'a  '", 1)]
    public void FoldsAComparisonOfConstants(string predicate, int truth)
    {
        var filtered = Bind($"SELECT id FROM a WHERE {predicate};").Children[0]!.Children[0]!.Children[1]!;

        var constant = Assert.IsType<BoundConstant>(filtered.Operator);
        Assert.Equal(truth, constant.Value.Value);
        Assert.Equal(TdsTypeCode.Bit, constant.Type.Xvt);
    }

    [Theory]
    [InlineData("'a' = 'b'")]
    [InlineData("'a' < 'A'")]
    public void LeavesAComparisonThatDependsOnTheCollation(string predicate)
    {
        var filtered = Bind($"SELECT id FROM a WHERE {predicate};").Children[0]!.Children[0]!.Children[1]!;

        Assert.IsType<BoundComparison>(filtered.Operator);
    }

    [Fact]
    public void FoldsTheConstantSideOfAColumnComparison()
    {
        var filtered = Bind("SELECT id FROM a WHERE id = 1 + 2;").Children[0]!.Children[0]!.Children[1]!;

        Assert.Equal("3", Assert.IsType<BoundConstant>(filtered.Children[1]!.Operator).Value.Text);
    }

    private static BoundExpression Constant(byte type, string? text, bool isNull = false) =>
        new(new BoundConstant(Arena, TypeInfoConstruction.Create(type, true), new RuleConstant(false, isNull, 0, 0, text), 5));

    private static BoundExpression Operation(int operation, byte type, params BoundExpression[] children) =>
        new(new ArithmeticOperator(Arena, operation, TypeInfoConstruction.Create(type, true), 0), children);

    [Theory]
    [InlineData(3, TdsTypeCode.SqlInt, "1", "0", 81, 34)]
    [InlineData(4, TdsTypeCode.SqlInt, "1", "0", 81, 34)]
    [InlineData(0, TdsTypeCode.SqlInt, "2147483647", "1", 81, 15)]
    [InlineData(0, TdsTypeCode.TinyInt, "255", "1", 2, 20)]
    [InlineData(1, TdsTypeCode.TinyInt, "0", "1", 2, 20)]
    [InlineData(3, TdsTypeCode.SqlInt, "-2147483648", "-1", 81, 15)]
    public void ReportsTheErrorOfTheOperation(int operation, byte type, string left, string right, int major, int minor)
    {
        var result = ConstantEvaluator.Evaluate(Operation(operation, type, Constant(type, left), Constant(type, right)));

        Assert.NotNull(result);
        Assert.Equal(new FoldError(major, minor), result.Value.Error);
        Assert.True(ConstantFold.IsKnownFoldError(new FoldError(major, minor)));
    }

    [Fact]
    public void AnImplicitConversionReportsItsOverflowAndAnExplicitOneIsRefused()
    {
        var target = TypeInfoConstruction.Create(TdsTypeCode.TinyInt, true);
        var implicitly = new BoundExpression(new BoundConvert(Arena, target, 0, 0, 0) { Inserted = true }, Constant(TdsTypeCode.SqlInt, "300"));
        var explicitly = new BoundExpression(new BoundConvert(Arena, target, 0, 0, 0), Constant(TdsTypeCode.SqlInt, "300"));

        Assert.Equal(new FoldError(2, 20), ConstantEvaluator.Evaluate(implicitly)?.Error);
        Assert.Null(ConstantEvaluator.Evaluate(explicitly));
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlFloat)]
    [InlineData(TdsTypeCode.Money)]
    [InlineData(TdsTypeCode.DateTime)]
    public void RefusesTheTypesItCannotEvaluate(byte type)
    {
        Assert.Null(ConstantEvaluator.Evaluate(Operation(0, type, Constant(type, "1"), Constant(type, "1"))));
    }

    [Theory]
    [InlineData(0x8a, true)]
    [InlineData(0xbe, true)]
    [InlineData(0x150, true)]
    [InlineData(0x151, false)]
    public void OnlyThreeBuiltinsRunWhenNotEvaluable(int id, bool runs)
    {
        var call = new BoundExpression(new BoundIntrinsic(Arena, new BuiltinRuleEntry("call", id, 0, 0, 0, 0)));

        Assert.Equal(runs, new BindSession().EvaluatesWhenNotEvaluable(call));
    }

    [Fact]
    public void AConversionToTheSameTypeIsDroppedAndHandsOnItsCoercibility()
    {
        var child = Constant(TdsTypeCode.SqlInt, "1");
        var convert = new BoundConvert(Arena, child.Operator.Type, 0, 0, 0) { Coercibility = 2 };

        var transformed = new BindSession().TransformPlainConvert(new BoundExpression(convert, child));

        Assert.Same(child, transformed);
        Assert.Equal(2, child.Operator.Coercibility);
    }
}
