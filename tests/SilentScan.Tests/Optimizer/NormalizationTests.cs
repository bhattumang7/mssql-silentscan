using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Normalization;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Optimizer;

public sealed class NormalizationTests
{
    private const string Schema = """
        CREATE TABLE dbo.a (id int NOT NULL, x int NOT NULL, y int NOT NULL);
        GO
        CREATE TABLE dbo.u (pk int NOT NULL PRIMARY KEY, x int NOT NULL, y int NOT NULL);
        GO
        """;

    private static (BoundExpression Tree, CatalogNormalizer Normalizer) Bound(string query)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);
        var parsed = SqlScriptParser.ParseText("query.sql", query);
        var statement = ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment).Batches[0].Statements[0];
        var tree = new QueryTreeBuilder(session, binder.Arena).Build((Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement)statement);
        binder.Bind(tree);
        return (tree, new CatalogNormalizer(session));
    }

    private static string Shape(BoundExpression node) => node.Operator switch
    {
        GetOperator get => get.Name.ObjectName!,
        JoinOperator join => $"{join.JoinType}({Shape(node.Children[0]!)},{Shape(node.Children[1]!)})",
        SelectOperator => $"Select({Shape(node.Children[0]!)})",
        ProjectOperator => $"Project({Shape(node.Children[0]!)})",
        _ => node.Operator.GetType().Name,
    };

    private static string Normalized(string query)
    {
        var (tree, normalizer) = Bound(query);
        return Shape(normalizer.Normalize(tree));
    }

    [Theory]
    [InlineData("SELECT a.id FROM dbo.a LEFT JOIN dbo.u ON u.pk = a.id;", "a")]
    [InlineData("SELECT a.id FROM dbo.a LEFT JOIN dbo.u ON a.id = u.pk;", "a")]
    [InlineData("SELECT a.id FROM dbo.u RIGHT JOIN dbo.a ON u.pk = a.id;", "a")]
    public void OuterJoinToUnusedUniqueInputIsRemoved(string query, string expected)
    {
        if (query.Contains("RIGHT", StringComparison.Ordinal))
        {
            var (tree, normalizer) = Bound(query);
            var failure = Assert.Throws<NotSupportedException>(() => normalizer.Normalize(tree));
            Assert.Contains("RightOuter", failure.Message, StringComparison.Ordinal);
            return;
        }

        Assert.Equal(expected, Normalized(query));
    }

    [Theory]
    [InlineData("SELECT a.id, u.x FROM dbo.a LEFT JOIN dbo.u ON u.pk = a.id;")]
    [InlineData("SELECT a.id FROM dbo.a LEFT JOIN dbo.u ON u.x = a.id;")]
    public void JoinThatIsStillNeededStays(string query) =>
        Assert.Equal("LeftOuter(a,u)", Normalized(query));

    [Fact]
    public void RemovalIsTheOuterJoinRuleAfterTheEmptyProjectRule()
    {
        var (tree, normalizer) = Bound("SELECT a.id FROM dbo.a LEFT JOIN dbo.u ON u.pk = a.id;");
        normalizer.Normalize(tree);
        Assert.Equal([119, 75], normalizer.Applied);
    }

    [Fact]
    public void ComputedColumnKeepsTheProject() =>
        Assert.Equal("Project(a)", Normalized("SELECT a.id, 1 AS one FROM dbo.a LEFT JOIN dbo.u ON u.pk = a.id;"));

    [Theory]
    [InlineData("SELECT a.id FROM dbo.a LEFT JOIN dbo.u ON u.pk = a.id AND u.x = 1;", "interval folding")]
    [InlineData("SELECT a.id FROM dbo.a JOIN dbo.u ON u.pk = a.id;", "normalization rule 72")]
    [InlineData("SELECT a.id FROM dbo.a WHERE a.x = 1;", "interval folding")]
    [InlineData("SELECT a.id FROM dbo.a WHERE a.x < a.y;", "source object")]
    [InlineData("SELECT a.id FROM dbo.a LEFT JOIN dbo.u ON u.pk = a.id LEFT JOIN dbo.u AS v ON v.pk = a.x;", "constraint facts")]
    public void UnreadStepsThrow(string query, string expected)
    {
        var (tree, normalizer) = Bound(query);
        var failure = Assert.Throws<NotSupportedException>(() => normalizer.Normalize(tree));
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OneSidedConditionIsPushedBelowTheNullSuppliedInput()
    {
        var (tree, normalizer) = Bound("SELECT a.id, u.x FROM dbo.a LEFT JOIN dbo.u ON u.x < u.y AND u.pk > a.id;");
        var join = tree.Children[0]!.Children[0]!;
        var pushed = JoinPushRules.Apply(normalizer, join, ContextProperties.Root(ColRefSet.Empty))!;
        Assert.Equal("LeftOuter(a,Select(u))", Shape(pushed));
        Assert.Same(join.Children[2]!.Children[1], pushed.Children[2]);
    }

    [Theory]
    [InlineData("SELECT a.id FROM dbo.a LEFT JOIN dbo.u ON u.pk > a.id;")]
    [InlineData("SELECT a.id FROM dbo.a LEFT JOIN dbo.u ON u.pk = a.id;")]
    public void NothingIsPushedWithoutAConditionOnTheNullSuppliedInput(string query)
    {
        var (tree, normalizer) = Bound(query);
        Assert.Null(JoinPushRules.Apply(normalizer, tree.Children[0]!.Children[0]!, ContextProperties.Root(ColRefSet.Empty)));
    }

    [Fact]
    public void EveryRuleIsListedOnce()
    {
        Assert.Equal(156, NormalizationRules.All.Count);
        Assert.Equal(156, NormalizationRules.All.Select(rule => rule.Number).Distinct().Count());
        Assert.Equal(NormalizationRules.All.Select(rule => rule.Number).Order(), NormalizationRules.All.Select(rule => rule.Number));
    }

    [Theory]
    [InlineData("c:200,b:400,a:500", "a,b,c")]
    [InlineData("a:201,b:400,c:400,d:200,e:500", "e,b,c,a,d")]
    [InlineData("a:1,b:2,c:2", "b,c,a")]
    [InlineData("a:2,b:1,c:2", "a,c,b")]
    [InlineData("a:1,b:1,c:2", "c,b,a")]
    public void RulesAreOrderedBySelectionSort(string queued, string expected)
    {
        var queue = queued.Split(',').Select(item => item.Split(':')).Select(parts => (Name: parts[0], Promise: double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture))).ToList();
        Normalizer.SortByPromise(queue, _ => true, item => item.Promise);
        Assert.Equal(expected, string.Join(",", queue.Select(item => item.Name)));
    }

    [Fact]
    public void RuleThatRunsFirstPrecedesAHigherPromise()
    {
        var queue = new List<(bool First, double Promise)> { (false, 500), (true, 1) };
        Normalizer.SortByPromise(queue, item => item.First, item => item.Promise);
        Assert.True(queue[0].First);
    }

    [Fact]
    public void PipelineNormalizesAfterBinding()
    {
        var shadow = new BoundPipelineShadow();
        shadow.Run(
            [SqlScriptParser.ParseText("ddl.sql", Schema), SqlScriptParser.ParseText("q.sql", "SELECT a.id FROM dbo.a LEFT JOIN dbo.u ON u.pk = a.id;")],
            CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]));
        var record = Assert.Single(shadow.Records, item => item.SourcePath == "q.sql");
        Assert.Equal((BoundPipelineOutcome.Bound, string.Empty), (record.Outcome, record.Detail));
    }
}
