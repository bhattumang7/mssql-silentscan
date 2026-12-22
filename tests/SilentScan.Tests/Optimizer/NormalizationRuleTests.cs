using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Normalization;
using SilentScan.Core.Optimizer.Ir.Operators;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Optimizer;

public sealed class NormalizationRuleTests
{
    private const string Schema = """
        CREATE TABLE dbo.a (id int NOT NULL, x int NOT NULL, y int NOT NULL);
        GO
        CREATE TABLE dbo.u (pk int NOT NULL PRIMARY KEY, x int NOT NULL, y int NOT NULL);
        GO
        """;

    private sealed class Supplied(BindSession session) : Normalizer(session)
    {
        public bool Constrained { get; set; }

        public bool Facts { get; set; }

        public Func<BoundExpression, object?> Mark { get; set; } = _ => null;

        public ColRefSet Rejected { get; set; }

        public int TablesVisited { get; private set; }

        protected internal override bool HoldsConstantOrBound(BoundExpression group, ColRefId column) => Constrained;

        protected internal override bool HasConstraintFacts(BoundExpression group) => Facts;

        protected internal override object? SourceMarkOf(BoundExpression group) => Mark(group);

        protected internal override ColRefSet NullRejectedColumns(BoundExpression predicate) => Rejected;

        protected internal override bool IsDeterministic(BoundExpression expression) => true;

        protected internal override bool IsEmptyWithoutSideEffects(BoundExpression group)
        {
            if (group.Operator is GetOperator { Name.ObjectName: "a" })
            {
                TablesVisited++;
            }

            return false;
        }

        protected internal override GroupKeys? KeysOf(TableBinding table) => null;

        protected internal override double MaximumRowsOf(TableBinding table) => double.MaxValue;
    }

    private static (BoundExpression Project, Supplied Normalizer) Bound(string query)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);
        var parsed = SqlScriptParser.ParseText("query.sql", query);
        var statement = ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment).Batches[0].Statements.OfType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>().First();
        var tree = new QueryTreeBuilder(session, binder.Arena).Build(statement);
        binder.Bind(tree);
        var normalizer = new Supplied(session);
        var project = tree.Children[0]!;
        normalizer.Register(project);
        return (project, normalizer);
    }

    private static readonly ContextProperties Nothing = ContextProperties.Root(ColRefSet.Empty);

    private static BoundExpression Constant(byte type, bool isNull, int value) =>
        new(new BoundConstant(new object(), TypeInfoConstruction.Create(type, false), new RuleConstant(false, isNull, value), 5));

    private static List<BoundExpression> Conjuncts(BoundExpression predicate)
    {
        var output = new List<BoundExpression>();
        PredicateConjuncts.Collect(predicate, output);
        return output;
    }

    [Fact]
    public void ConjunctionYieldsItsDirectTermsAndOnlyTheTrueBitIsDropped()
    {
        var (project, _) = Bound("SELECT a.id FROM dbo.a WHERE a.x < a.y AND (a.x = a.id AND a.y = a.id);");
        var predicate = project.Children[0]!.Children[1]!;
        var terms = Conjuncts(predicate);
        Assert.Equal(3, terms.Count);
        Assert.Same(predicate.Children[1], terms[1]);
        var nested = new BoundExpression(
            new BoundLogical(new object(), BoundLogical.AndKind),
            new BoundExpression(new BoundLogical(new object(), BoundLogical.AndKind), terms[0], terms[1]),
            terms[2]);
        Assert.Equal(2, Conjuncts(nested).Count);
        var disjunction = new BoundExpression(new BoundLogical(new object(), BoundLogical.OrKind), terms[0], terms[1]);
        Assert.Same(disjunction, Assert.Single(Conjuncts(disjunction)));
        Assert.Empty(Conjuncts(Constant(TdsTypeCode.Bit, false, 1)));
        Assert.Single(Conjuncts(Constant(TdsTypeCode.Bit, false, 0)));
        Assert.Single(Conjuncts(Constant(TdsTypeCode.Bit, true, 1)));
        Assert.Single(Conjuncts(Constant(TdsTypeCode.SqlInt, false, 1)));
    }

    [Theory]
    [InlineData("a.id = u.pk", true)]
    [InlineData("a.id < u.pk", false)]
    public void KeyColumnsComeFromEqualitiesWithTheOtherSideOutsideTheKey(string condition, bool expected)
    {
        var (project, normalizer) = Bound($"SELECT a.id FROM dbo.a JOIN dbo.u ON {condition};");
        var join = project.Children[0]!;
        var keyColumns = normalizer.OutputColumns(join.Children[1]!);
        var predicate = join.Children[2]!;
        Assert.Equal(expected, PredicateConjuncts.IsEquality(predicate));
        ColRefId? ColumnOf(BoundExpression side) => side.Operator is IdentifierOperator identifier ? normalizer.Columns.Of(identifier.Value) : null;
        var keys = new List<ColRefId>();
        PredicateConjuncts.ExtractKeyColumns([predicate, predicate], keyColumns, ColumnOf, normalizer.UsedColumns, keys);
        Assert.Equal(expected ? 1 : 0, keys.Count);
        keys.Clear();
        PredicateConjuncts.ExtractKeyColumns([predicate], normalizer.OutputColumns(join), ColumnOf, normalizer.UsedColumns, keys);
        Assert.Empty(keys);
    }

    [Theory]
    [InlineData("LEFT JOIN", "u.x", BoundJoinType.Inner)]
    [InlineData("RIGHT JOIN", "a.x", BoundJoinType.Inner)]
    [InlineData("FULL JOIN", "u.x", BoundJoinType.RightOuter)]
    [InlineData("FULL JOIN", "a.x", BoundJoinType.LeftOuter)]
    [InlineData("LEFT JOIN", "a.x", null)]
    [InlineData("LEFT JOIN", "", null)]
    public void OuterJoinIsSimplifiedByNullRejectedColumns(string join, string rejected, BoundJoinType? expected)
    {
        var (project, normalizer) = Bound($"SELECT a.id, a.x, u.x AS ux FROM dbo.a {join} dbo.u ON u.pk = a.id;");
        var node = project.Children[0]!;
        var columns = rejected.Length == 0
            ? ColRefSet.Empty
            : ColRefSet.Singleton(normalizer.Columns.Of(((SelectElementOperator)project.Children[1]!.Children[rejected == "a.x" ? 1 : 2]!.Operator).Value));
        var context = new ContextProperties(ColRefSet.Empty, false, () => columns);
        var result = OuterJoinRules.Simplify(normalizer, node, context);
        Assert.Equal(expected, ((JoinOperator?)result?.Operator)?.JoinType);
    }

    [Fact]
    public void ProjectListIsReducedToTheRequiredColumns()
    {
        var (project, normalizer) = Bound("SELECT a.id, 1 AS one, 2 AS two FROM dbo.a;");
        var columns = project.Children[1]!.Children.Select(element => normalizer.Columns.Of(((SelectElementOperator)element!.Operator).Value)).ToList();
        ContextProperties Requiring(params int[] elements) => ContextProperties.Root(ColRefSet.From(elements.Select(index => columns[index])));
        Assert.Null(ProjectRules.Reduce(normalizer, project, Requiring(0, 1, 2)));
        Assert.Same(project.Children[0], ProjectRules.Reduce(normalizer, project, Requiring(0)));
        Assert.Equal(2, ProjectRules.Reduce(normalizer, project, Requiring(2))!.Children[1]!.Children.Length);
        Assert.Null(ProjectRules.RemoveEmpty(normalizer, project, Nothing));
    }

    [Fact]
    public void TrueFilterIsRemoved()
    {
        var (project, normalizer) = Bound("SELECT a.id FROM dbo.a WHERE a.x < a.y;");
        var filter = project.Children[0]!;
        Assert.Null(PredicateRules.RemoveTrueFilter(normalizer, filter, Nothing));
        var trivial = new BoundExpression(filter.Operator, filter.Children[0], Constant(TdsTypeCode.Bit, false, 1));
        Assert.Same(filter.Children[0], PredicateRules.RemoveTrueFilter(normalizer, trivial, Nothing));
    }

    [Theory]
    [InlineData("u.pk = a.id", true, false)]
    [InlineData("u.pk = a.id AND u.x = a.x", true, false)]
    [InlineData("u.pk > a.id AND u.x > a.x", true, false)]
    [InlineData("u.pk > a.id AND u.pk < a.x", false, false)]
    [InlineData("u.pk > a.id AND u.pk < a.x", true, true)]
    public void ContradictionCheckNeedsSharedColumnsAndAnInequality(string condition, bool facts, bool throws)
    {
        var (project, normalizer) = Bound($"SELECT a.id FROM dbo.a JOIN dbo.u ON {condition};");
        normalizer.Facts = facts;
        var join = project.Children[0]!;
        if (throws)
        {
            Assert.Throws<NotSupportedException>(() => PredicateRules.ContradictedJoin(normalizer, join, Nothing));
            return;
        }

        Assert.Null(PredicateRules.ContradictedJoin(normalizer, join, Nothing));
    }

    [Theory]
    [InlineData("u.pk = a.id", false, false)]
    [InlineData("u.pk = a.id", true, true)]
    [InlineData("u.pk > a.id", true, false)]
    public void ImpliedFilterNeedsAnEqualityAndAConstrainedSource(string condition, bool constrained, bool throws)
    {
        var (project, normalizer) = Bound($"SELECT a.id FROM dbo.a LEFT JOIN dbo.u ON {condition};");
        normalizer.Constrained = constrained;
        var join = project.Children[0]!;
        if (throws)
        {
            Assert.Throws<NotSupportedException>(() => ImpliedPredicateRules.Apply(normalizer, join, Nothing));
            return;
        }

        Assert.Null(ImpliedPredicateRules.Apply(normalizer, join, Nothing));
    }

    [Fact]
    public void MarkedSourcesDecideTheFilterMergingRules()
    {
        var (project, normalizer) = Bound("SELECT a.id FROM dbo.a WHERE a.x < a.y;");
        var filter = project.Children[0]!;
        Assert.Null(PredicateRules.SplitFilter(normalizer, filter, Nothing));
        Assert.Throws<NotSupportedException>(() => PredicateRules.CollapseFilters(normalizer, filter, Nothing));
        normalizer.Mark = node => node.Operator is GetOperator ? node : null;
        Assert.Throws<NotSupportedException>(() => PredicateRules.SplitFilter(normalizer, filter, Nothing));
        Assert.Null(PredicateRules.CollapseFilters(normalizer, filter, Nothing));
    }

    [Theory]
    [InlineData("u.x < u.y OR a.x < a.y", false)]
    [InlineData("u.x < u.y OR a.x = 1", true)]
    [InlineData("u.pk > a.id AND (u.x < a.x OR u.y < a.y)", false)]
    public void PredicateNormalFormStopsAtASingleColumnTerm(string condition, bool throws)
    {
        var (project, normalizer) = Bound($"SELECT a.id FROM dbo.a JOIN dbo.u ON {condition};");
        var join = project.Children[0]!;
        if (throws)
        {
            Assert.Throws<NotSupportedException>(() => PredicateRules.NormalizeJoin(normalizer, join, Nothing));
            return;
        }

        Assert.Null(PredicateRules.NormalizeJoin(normalizer, join, Nothing));
    }

    [Theory]
    [InlineData("JOIN", "78,131,132,363")]
    [InlineData("LEFT JOIN", "130,131,132,363")]
    [InlineData("RIGHT JOIN", "132,363")]
    [InlineData("FULL JOIN", "130,132,363")]
    public void JoinRulesMatchTheJoinKindsOfTheirPatterns(string join, string expected)
    {
        var (project, normalizer) = Bound($"SELECT a.id FROM dbo.a {join} dbo.u ON u.pk = a.id;");
        var node = project.Children[0]!;
        int[] wildcard = [78, 130, 131, 132, 363];
        var matched = NormalizationRules.All.Where(rule => wildcard.Contains(rule.Number) && rule.Matches(normalizer, node));
        Assert.Equal(expected, string.Join(",", matched.Select(rule => rule.Number)));
    }

    [Theory]
    [InlineData("LEFT JOIN", "u.pk", true)]
    [InlineData("LEFT JOIN", "1 AS one", false)]
    [InlineData("JOIN", "u.pk", false)]
    public void PlainColumnOfANullSuppliedProjectionIsNotRead(string join, string element, bool throws)
    {
        var (project, normalizer) = Bound($"SELECT {element} FROM dbo.a {join} dbo.u ON u.pk = a.id;");
        var node = project.Children[0]!;
        var input = new BoundExpression(project.Operator, node.Children[1], project.Children[1]);
        var tree = new BoundExpression(node.Operator, node.Children[0], input, node.Children[2]);
        if (throws)
        {
            var failure = Assert.Throws<NotSupportedException>(() => normalizer.Register(tree));
            Assert.Contains("null supplied", failure.Message, StringComparison.Ordinal);
            return;
        }

        normalizer.Register(tree);
    }

    [Fact]
    public void VariableInTheProjectListIsNotRead()
    {
        var (project, _) = Bound("SELECT 1 AS one FROM dbo.a;");
        var list = project.Children[1]!;
        var element = list.Children[0]!;
        Assert.Single(Normalizer.DefinedElements(project));
        var variable = new VariableValueReference("@v", 0);
        var identifier = new BoundExpression(new IdentifierOperator(
            element.Operator.Arena, TypeInfoConstruction.Create(TdsTypeCode.SqlInt, false), 0, variable));
        var changed = new BoundExpression(
            project.Operator, project.Children[0], new BoundExpression(list.Operator, new BoundExpression(element.Operator, identifier)));
        Assert.Throws<NotSupportedException>(() => Normalizer.DefinedElements(changed));
    }

    [Fact]
    public void ChangedInputWithoutAChangeAboveItIsNotNormalizedTwice()
    {
        var (project, normalizer) = Bound("SELECT a.id, u.x FROM dbo.a LEFT JOIN dbo.u ON u.pk = a.id;");
        var join = project.Children[0]!;
        var filtered = new BoundExpression(new SelectOperator(join.Operator.Arena, false, 0), join.Children[1], Constant(TdsTypeCode.Bit, false, 1));
        var tree = new BoundExpression(project.Operator, new BoundExpression(join.Operator, join.Children[0], filtered, join.Children[2]), project.Children[1]);
        var result = normalizer.Normalize(tree);
        Assert.Same(join.Children[1], result.Children[1]);
        Assert.Equal([119, 283], normalizer.Applied);
        Assert.Equal(1, normalizer.TablesVisited);
    }
}
