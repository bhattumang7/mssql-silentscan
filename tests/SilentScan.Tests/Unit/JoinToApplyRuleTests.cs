using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class JoinToApplyRuleTests
{
    [Theory]
    [InlineData(JoinKind.LeftOuter)]
    [InlineData(JoinKind.LeftSemi)]
    [InlineData(JoinKind.LeftAntiSemi)]
    public void JoinOverAJoinedInnerBecomesAnApplyOverAFilteredInner(JoinKind kind)
    {
        var fixture = new Fixture();
        var (context, expression) = fixture.Context(fixture.Join(kind, fixture.InnerJoinTree(), fixture.OnAp()));

        Assert.True(new JoinToApplyRule().Matches(expression, context));
        var substitute = Assert.Single(new JoinToApplyRule().Apply(expression, context)).LogicalExpr!;

        var apply = Assert.IsType<RelJoin>(substitute.Op);
        Assert.True(apply.IsApply);
        Assert.Equal(kind, apply.Kind);
        Assert.Empty(apply.Predicates);
        Assert.Null(apply.ResidualPredicate);
        Assert.Equal(expression.ChildGroupIds[0], substitute.ChildGroupIds[0]);
        var select = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[1]).Expressions[0].Op);
        Assert.Equal(new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.AK), new ScaColRef(fixture.PK)), select.Predicate);
        Assert.True(context.Memo.GetGroup(substitute.ChildGroupIds[1]).Properties.OuterRefs.Contains(fixture.AK));
    }

    [Theory]
    [InlineData(JoinKind.Inner)]
    [InlineData(JoinKind.RightOuter)]
    [InlineData(JoinKind.FullOuter)]
    public void OtherJoinTypesAreNotRewritten(JoinKind kind)
    {
        var fixture = new Fixture();
        var (context, expression) = fixture.Context(fixture.Join(kind, fixture.InnerJoinTree(), fixture.OnAp()));

        Assert.False(new JoinToApplyRule().Matches(expression, context));
    }

    [Fact]
    public void AnApplyIsNotRewrittenAgain()
    {
        var fixture = new Fixture();
        var join = fixture.Join(JoinKind.LeftOuter, fixture.InnerJoinTree(), fixture.OnAp()) with { IsApply = true };
        var (context, expression) = fixture.Context(join);

        Assert.False(new JoinToApplyRule().Matches(expression, context));
    }

    [Fact]
    public void ANullAwareJoinIsNotRewritten()
    {
        var fixture = new Fixture();
        var join = fixture.Join(JoinKind.LeftAntiSemi, fixture.InnerJoinTree(), fixture.OnAp()) with { IsNullAware = true };
        var (context, expression) = fixture.Context(join);

        Assert.False(new JoinToApplyRule().Matches(expression, context));
    }

    [Fact]
    public void ASingleTableInnerIsLeftToTheIndexLookupRules()
    {
        var fixture = new Fixture();
        var (context, expression) = fixture.Context(fixture.Join(JoinKind.LeftOuter, fixture.GetP, fixture.OnAp()));

        Assert.False(new JoinToApplyRule().Matches(expression, context));
    }

    [Fact]
    public void AConditionThatReadsNoInnerColumnIsNotPushed()
    {
        var fixture = new Fixture();
        var join = new RelJoin(
            fixture.GetA,
            fixture.InnerJoinTree(),
            JoinKind.LeftOuter,
            EquatableList<JoinColPredicate>.Empty,
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.AK), Fixture.One()));
        var (context, expression) = fixture.Context(join);

        Assert.False(new JoinToApplyRule().Matches(expression, context));
    }

    [Fact]
    public void TheResidualPredicateIsPushedWithTheColumnPredicates()
    {
        var fixture = new Fixture();
        var residual = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.PId), Fixture.One());
        var join = fixture.Join(JoinKind.LeftOuter, fixture.InnerJoinTree(), fixture.OnAp()) with { ResidualPredicate = residual };
        var (context, expression) = fixture.Context(join);

        var substitute = Assert.Single(new JoinToApplyRule().Apply(expression, context)).LogicalExpr!;

        var select = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[1]).Expressions[0].Op);
        var both = Assert.IsType<ScaLogical>(select.Predicate);
        Assert.Equal(2, both.Children.Count);
        Assert.Equal(residual, both.Children[1]);
    }

    [Fact]
    public void AConditionThatReadsAnInnerColumnThroughAFunctionIsPushed()
    {
        var fixture = new Fixture();
        var isNull = new ScaIntrinsic("ISNULL", EquatableList.Of<ScalarOp>(new ScaColRef(fixture.QK), new ScaColRef(fixture.PK)), false);
        var residual = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.AK), isNull);
        var join = fixture.Join(JoinKind.LeftOuter, fixture.InnerJoinTree(), EquatableList<JoinColPredicate>.Empty) with { ResidualPredicate = residual };
        var (context, expression) = fixture.Context(join);

        Assert.True(new JoinToApplyRule().Matches(expression, context));
        var substitute = Assert.Single(new JoinToApplyRule().Apply(expression, context)).LogicalExpr!;

        var select = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[1]).Expressions[0].Op);
        Assert.Equal(residual, select.Predicate);
    }

    [Fact]
    public void AColumnstoreOnlyOnTheOuterSideStopsAsUnmodelled()
    {
        var fixture = new Fixture(columnstoreOuter: true);
        var (context, expression) = fixture.Context(fixture.Join(JoinKind.LeftOuter, fixture.InnerJoinTree(), fixture.OnAp()));

        Assert.Throws<UnmodeledEstimateException>(() => new JoinToApplyRule().Apply(expression, context).ToList());
    }

    [Fact]
    public void ColumnstoreOnBothSidesKeepsTheRewrite()
    {
        var fixture = new Fixture(columnstoreOuter: true, columnstoreInner: true);
        var (context, expression) = fixture.Context(fixture.Join(JoinKind.LeftOuter, fixture.InnerJoinTree(), fixture.OnAp()));

        Assert.Single(new JoinToApplyRule().Apply(expression, context));
    }

    [Fact]
    public void TheDefaultRegistryHoldsTheRule() =>
        Assert.Contains(EngineRuleRegistry.CreateDefault().Rules, rule => rule is JoinToApplyRule);

    [Theory]
    [InlineData(JoinKind.LeftOuter)]
    [InlineData(JoinKind.LeftSemi)]
    [InlineData(JoinKind.LeftAntiSemi)]
    public void AnOuterReferenceConditionMovesIntoThePreservedSide(JoinKind kind)
    {
        var fixture = new Fixture();
        var condition = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.AK), new ScaColRef(fixture.PK));
        var (context, expression) = fixture.Context(new RelSelect(fixture.PqJoin(kind), condition));

        var substitute = Assert.Single(new SelectPushThroughJoinRule().Apply(expression, context)).LogicalExpr!;

        Assert.IsType<RelJoin>(substitute.Op);
        var left = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[0]).Expressions[0].Op);
        Assert.Equal(condition, left.Predicate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOuterReferenceEqualityReachesBothSidesOfAnInnerJoin(bool onRightColumn)
    {
        var fixture = new Fixture();
        var condition = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.AK), new ScaColRef(onRightColumn ? fixture.QK : fixture.PK));
        var (context, expression) = fixture.Context(new RelSelect(fixture.PqJoin(JoinKind.Inner), condition));

        var substitute = Assert.Single(new SelectPushThroughJoinRule().Apply(expression, context)).LogicalExpr!;

        var join = Assert.IsType<RelJoin>(substitute.Op);
        Assert.Empty(join.Predicates);
        var left = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[0]).Expressions[0].Op);
        var right = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[1]).Expressions[0].Op);
        Assert.Equal(Fixture.Eq(fixture.PK, fixture.AK), left.Predicate);
        Assert.Equal(Fixture.Eq(fixture.QK, fixture.AK), right.Predicate);
    }

    [Fact]
    public void ASecondComparandOfAClassIsPushedAsItIsWritten()
    {
        var fixture = new Fixture();
        var first = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.PK), Fixture.One());
        var second = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.PK), new ScaColRef(fixture.AK));
        var (context, expression) = fixture.Context(new RelSelect(
            fixture.PqJoin(JoinKind.Inner),
            new ScaLogical(LogicalBoolOp.And, EquatableList.Of<ScalarOp>(first, second))));

        var substitute = Assert.Single(new SelectPushThroughJoinRule().Apply(expression, context)).LogicalExpr!;

        var left = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[0]).Expressions[0].Op);
        Assert.Equal(2, Assert.IsType<ScaLogical>(left.Predicate).Children.Count);
        var right = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[1]).Expressions[0].Op);
        Assert.Equal(new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.QK), Fixture.One()), right.Predicate);
    }

    [Fact]
    public void TwoClassesWithDifferentConstantsMergeIntoAContradiction()
    {
        var fixture = new Fixture();
        var join = fixture.PqJoin(JoinKind.Inner) with { Predicates = EquatableList<JoinColPredicate>.Empty };
        var one = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.PK), Fixture.One());
        var two = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.QK), Fixture.Two());
        var condition = new ScaLogical(LogicalBoolOp.And, EquatableList.Of<ScalarOp>(one, two, Fixture.Eq(fixture.PK, fixture.QK)));
        var (context, expression) = fixture.Context(new RelSelect(join, condition));

        var substitute = Assert.Single(new SelectPushThroughJoinRule().Apply(expression, context)).LogicalExpr!;

        var left = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[0]).Expressions[0].Op);
        var both = Assert.IsType<ScaLogical>(left.Predicate);
        Assert.Equal(
            [new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.PK), Fixture.Two()), one],
            both.Children);
        var right = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[1]).Expressions[0].Op);
        Assert.Equal(two, right.Predicate);
    }

    [Fact]
    public void EqualColumnsOfOneSideAreComparedWithTheHighestColumn()
    {
        var fixture = new Fixture();
        var (context, expression) = fixture.Context(new RelSelect(fixture.PqJoin(JoinKind.Inner), Fixture.Eq(fixture.PId, fixture.QK)));

        var substitute = Assert.Single(new SelectPushThroughJoinRule().Apply(expression, context)).LogicalExpr!;

        var left = Assert.IsType<RelSelect>(context.Memo.GetGroup(substitute.ChildGroupIds[0]).Expressions[0].Op);
        Assert.Equal(Fixture.Eq(fixture.PId, fixture.PK), left.Predicate);
        var join = Assert.IsType<RelJoin>(substitute.Op);
        Assert.Equal([new JoinColPredicate(fixture.PK, fixture.QK)], join.Predicates);
    }

    [Fact]
    public void ANullSafeEqualityFoldsIntoTheEqualityClassOfItsColumns()
    {
        var fixture = new Fixture();
        var condition = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.PK), new ScaColRef(fixture.QK), true);
        var (context, expression) = fixture.Context(new RelSelect(fixture.PqJoin(JoinKind.Inner), condition));

        var substitute = Assert.Single(new SelectPushThroughJoinRule().Apply(expression, context)).LogicalExpr!;

        var join = Assert.IsType<RelJoin>(substitute.Op);
        Assert.Equal([new JoinColPredicate(fixture.PK, fixture.QK)], join.Predicates);
        Assert.Null(join.ResidualPredicate);
    }

    [Fact]
    public void ATwoSidedInequalityBecomesPartOfTheJoinPredicate()
    {
        var fixture = new Fixture();
        var condition = new ScaComp(ComparisonOperator.LessThan, new ScaColRef(fixture.PId), new ScaColRef(fixture.QId));
        var (context, expression) = fixture.Context(new RelSelect(fixture.PqJoin(JoinKind.Inner), condition));

        var substitute = Assert.Single(new SelectPushThroughJoinRule().Apply(expression, context)).LogicalExpr!;

        var join = Assert.IsType<RelJoin>(substitute.Op);
        Assert.Equal(
            [new JoinColPredicate(fixture.PK, fixture.QK), new JoinColPredicate(fixture.PId, fixture.QId, ComparisonOperator.LessThan)],
            join.Predicates);
    }

    [Fact]
    public void AnOuterJoinDerivesNoConditionForItsNullExtendedSide()
    {
        var fixture = new Fixture();
        var condition = Fixture.Eq(fixture.PK, fixture.AK);
        var (context, expression) = fixture.Context(new RelSelect(fixture.PqJoin(JoinKind.LeftOuter), condition));

        var substitute = Assert.Single(new SelectPushThroughJoinRule().Apply(expression, context)).LogicalExpr!;

        var join = Assert.IsType<RelJoin>(substitute.Op);
        Assert.Single(join.Predicates);
        Assert.Same(fixture.GetQ, join.Right);
    }

    [Fact]
    public void AConditionOnTheNullExtendedSideStaysAboveTheOuterJoin()
    {
        var fixture = new Fixture();
        var condition = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.AK), new ScaColRef(fixture.QK));
        var (context, expression) = fixture.Context(new RelSelect(fixture.PqJoin(JoinKind.LeftOuter), condition));

        Assert.Empty(new SelectPushThroughJoinRule().Apply(expression, context));
    }

    private sealed class Fixture
    {
        private readonly EngineMemo _memo;

        public Fixture(bool columnstoreOuter = false, bool columnstoreInner = false)
        {
            var a = Table("A", columnstoreOuter);
            var p = Table("P", columnstoreInner);
            var q = Table("Q", false);
            var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
            catalog.AddOrReplace(a);
            catalog.AddOrReplace(p);
            catalog.AddOrReplace(q);
            var columns = new ColRefTable();
            AId = columns.AllocateBaseColumn(a, a.Columns[0], "a");
            AK = columns.AllocateBaseColumn(a, a.Columns[1], "a");
            PId = columns.AllocateBaseColumn(p, p.Columns[0], "p");
            PK = columns.AllocateBaseColumn(p, p.Columns[1], "p");
            QId = columns.AllocateBaseColumn(q, q.Columns[0], "q");
            QK = columns.AllocateBaseColumn(q, q.Columns[1], "q");
            GetA = Get(a, "a", AId, AK);
            GetP = Get(p, "p", PId, PK);
            GetQ = Get(q, "q", QId, QK);
            _memo = new EngineMemo(columns, catalog);
        }

        public ColRefId AId { get; }

        public ColRefId AK { get; }

        public ColRefId PId { get; }

        public ColRefId PK { get; }

        public ColRefId QId { get; }

        public ColRefId QK { get; }

        public RelGet GetA { get; }

        public RelGet GetP { get; }

        public RelGet GetQ { get; }

        public static ScaComp Eq(ColRefId left, ColRefId right) =>
            new(ComparisonOperator.Equal, new ScaColRef(left), new ScaColRef(right));

        public static ScaConst Two() => new(2, new SqlType(SqlTypeCategory.Int), false);

        public static ScaConst One() => new(1, new SqlType(SqlTypeCategory.Int), false);

        public RelJoin PqJoin(JoinKind kind) =>
            new(GetP, GetQ, kind, EquatableList.Of(new JoinColPredicate(PK, QK, ComparisonOperator.Equal)));

        public RelJoin InnerJoinTree() => PqJoin(JoinKind.LeftOuter);

        public EquatableList<JoinColPredicate> OnAp() =>
            EquatableList.Of(new JoinColPredicate(AK, PK, ComparisonOperator.Equal));

        public RelJoin Join(JoinKind kind, RelOp inner, EquatableList<JoinColPredicate> predicates) =>
            new(GetA, inner, kind, predicates);

        public (EngineRuleContext Context, EngineGroupExpr Expression) Context(RelOp op)
        {
            var options = CardinalityModelOptions.New(170);
            var groupId = _memo.InsertRelOp(op, options);
            var context = new EngineRuleContext(
                _memo,
                groupId,
                EngineStages.Search1,
                new SearchSettings(options, CostModelContext.Serial(170)),
                new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false),
                new SearchSwitches(true, true, false, true, true, true),
                (_, _) => null);
            return (context, _memo.GetGroup(groupId).Expressions[0]);
        }

        private static RelGet Get(CatalogTable table, string alias, ColRefId id, ColRefId key) =>
            new(
                table,
                alias,
                EquatableList.Of(id, key),
                EquatableList.Of(new ColumnBinding("Id", id), new ColumnBinding("K", key)));

        private static CatalogTable Table(string name, bool columnstore)
        {
            var type = new SqlType(SqlTypeCategory.Int);
            CatalogColumn[] columns =
            [
                new("Id", type, false, false, false, false),
                new("K", type, false, false, false, false),
            ];
            CatalogIndex[] indexes = columnstore
                ? [new CatalogIndex($"CCI_{name}", CatalogIndexKind.Index, false, [], [], IsClustered: true, IsColumnstore: true)]
                : [];
            return new CatalogTable("dbo", name, CatalogTableKind.Table, columns, indexes, $"dbo.{name}", 0, RowCount: 100);
        }
    }
}
