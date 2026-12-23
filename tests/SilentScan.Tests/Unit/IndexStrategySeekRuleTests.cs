using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategySeekRuleTests
{
    private static readonly SqlType Int = new(SqlTypeCategory.Int);

    private static readonly SqlType Text = new(SqlTypeCategory.VarChar, Length: 20);

    private static readonly CatalogIndex Clustered =
        new("PK_T", CatalogIndexKind.PrimaryKey, true, ["A"], [], IsClustered: true, IndexId: 1);

    private static readonly CatalogIndex OnB = new("IX_B", CatalogIndexKind.Index, false, ["B"], []);

    private static readonly CatalogIndex OnC = new("IX_C", CatalogIndexKind.Index, false, ["C"], []);

    private sealed record Columns(ScaColRef A, ScaColRef B, ScaColRef C);

    private sealed record Setup(EngineRuleContext Context, EngineGroupExpr Expression, ScalarOp Predicate, RelGet Get);

    private static ScaConst Number(int value) => new(value, Int, false);

    private static ScaComp Compare(ComparisonOperator op, ScalarOp left, int right) => new(op, left, Number(right));

    private static ScaLogical And(params ScalarOp[] children) =>
        new ScaLogical(LogicalBoolOp.And, EquatableList.From(children));

    private static ScaInList In(ScalarOp column, bool not) =>
        new(column, EquatableList.Of<ScalarOp>(Number(5), Number(6)), not);

    private static Setup Build(Func<Columns, ScalarOp> predicate, LogGetTableHints? hints = null)
    {
        CatalogColumn[] columns =
        [
            new("A", Int, false, false, false, false),
            new("B", Int, true, false, false, false),
            new("C", Text, true, false, false, false),
        ];
        var table = new CatalogTable("dbo", "T", CatalogTableKind.Table, columns, [Clustered, OnB, OnC], "dbo.T", 0, RowCount: 1000);
        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        catalog.AddOrReplace(table);
        var colRefs = new ColRefTable();
        var a = colRefs.AllocateBaseColumn(table, columns[0]);
        var b = colRefs.AllocateBaseColumn(table, columns[1]);
        var c = colRefs.AllocateBaseColumn(table, columns[2]);
        var get = new RelGet(
            table,
            "T",
            EquatableList.Of(a, b, c),
            EquatableList.Of(new ColumnBinding("A", a), new ColumnBinding("B", b), new ColumnBinding("C", c)),
            TableHints: hints);
        var filter = predicate(new Columns(new ScaColRef(a), new ScaColRef(b), new ScaColRef(c)));
        var options = CardinalityModelOptions.New(160);
        var memo = new EngineMemo(colRefs, catalog);
        var groupId = memo.InsertRelOp(new RelSelect(get, filter), options);
        var context = new EngineRuleContext(
            memo,
            groupId,
            EngineStages.Search1,
            new SearchSettings(options, CostModelContext.Serial(160)),
            new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false),
            new SearchSwitches(true, true, false, true, true, true),
            (_, _) => null);
        return new Setup(context, memo.GetGroup(groupId).Expressions[0], filter, get);
    }

    private static List<int> StrategySeek(Setup setup, int position)
    {
        var state = SelectToIndexSeekRule.BuildStrategy(setup.Expression, setup.Context)!;
        return state.AccessPaths!.Candidates[position]?.SeekConjuncts?.Order().ToList() ?? [];
    }

    private static int RuleSeek(Setup setup, CatalogIndex index)
    {
        var (seek, _, _) = EngineAccessHelper.SplitSargablePredicate(
            index,
            setup.Predicate,
            setup.Get.ColumnBindings,
            setup.Context.Memo.ColRefs,
            160);
        if (seek is null)
        {
            return 0;
        }

        var conjuncts = new List<ScalarOp>();
        ScalarOp.CollectConjuncts(seek, conjuncts);
        return conjuncts.Count;
    }

    [Fact]
    public void AnEqualityIsSoughtByBoth()
    {
        var setup = Build(columns => Compare(ComparisonOperator.Equal, columns.B, 5));

        Assert.Equal([0], StrategySeek(setup, 1));
        Assert.Equal(1, RuleSeek(setup, OnB));
        Assert.Empty(StrategySeek(setup, 0));
        Assert.Equal(0, RuleSeek(setup, Clustered));
    }

    [Fact]
    public void ARangeAndABetweenAreSoughtByBoth()
    {
        var range = Build(columns => And(
            Compare(ComparisonOperator.GreaterThan, columns.B, 5),
            Compare(ComparisonOperator.LessThan, columns.B, 10)));
        var between = Build(columns => new ScaBetween(columns.B, Number(1), Number(2), false));

        Assert.Equal([0, 1], StrategySeek(range, 1));
        Assert.Equal(2, RuleSeek(range, OnB));
        Assert.Equal([0, 1], StrategySeek(between, 1));
        Assert.Equal(1, RuleSeek(between, OnB));
    }

    [Fact]
    public void AnInListAndANullTestAreSoughtByBoth()
    {
        var list = Build(columns => In(columns.B, false));
        var isNull = Build(columns => new ScaIsNull(columns.B, false));

        Assert.Equal([0], StrategySeek(list, 1));
        Assert.Equal(1, RuleSeek(list, OnB));
        Assert.Equal([0], StrategySeek(isNull, 1));
        Assert.Equal(1, RuleSeek(isNull, OnB));
    }

    [Fact]
    public void ALikeWithAConstantPrefixIsSoughtByBoth()
    {
        var setup = Build(columns => new ScaLike(columns.C, new ScaConst("a%", Text, false), false));

        Assert.Equal([0], StrategySeek(setup, 2));
        Assert.Equal(1, RuleSeek(setup, OnC));
    }

    [Fact]
    public void ANotEqualIsSoughtOnlyByTheStrategy()
    {
        var setup = Build(columns => Compare(ComparisonOperator.NotEqual, columns.B, 5));

        Assert.Equal([0], StrategySeek(setup, 1));
        Assert.Equal(0, RuleSeek(setup, OnB));
    }

    [Fact]
    public void ANotInIsSoughtOnceOnlyByTheStrategy()
    {
        var setup = Build(columns => In(columns.B, true));

        Assert.Equal([0], StrategySeek(setup, 1));
        Assert.Equal(0, RuleSeek(setup, OnB));
    }

    [Fact]
    public void ASecondLowerBoundIsSoughtOnlyByTheRule()
    {
        var setup = Build(columns => And(
            Compare(ComparisonOperator.GreaterThan, columns.B, 5),
            Compare(ComparisonOperator.GreaterThan, columns.B, 7)));

        Assert.Equal([0], StrategySeek(setup, 1));
        Assert.Equal(2, RuleSeek(setup, OnB));
    }

    [Fact]
    public void ASecondEqualityIsSoughtOnlyByTheRule()
    {
        var setup = Build(columns => And(
            Compare(ComparisonOperator.Equal, columns.B, 5),
            Compare(ComparisonOperator.Equal, columns.B, 6)));

        Assert.Equal([0], StrategySeek(setup, 1));
        Assert.Equal(2, RuleSeek(setup, OnB));
    }

    [Fact]
    public void ANotNullTestAfterALowerBoundIsSoughtOnlyByTheRule()
    {
        var setup = Build(columns => And(
            Compare(ComparisonOperator.GreaterThan, columns.B, 5),
            new ScaIsNull(columns.B, true)));

        Assert.Equal([0], StrategySeek(setup, 1));
        Assert.Equal(2, RuleSeek(setup, OnB));
    }

    [Fact]
    public void TheRuleHandsOverTheStrategyItBuilds()
    {
        var setup = Build(columns => Compare(ComparisonOperator.Equal, columns.B, 5));
        var built = new List<IndexStrategyState>();
        var rule = new SelectToIndexSeekRule { StrategyBuilt = built.Add };

        var substitutes = rule.Apply(setup.Expression, setup.Context).ToList();

        var plans = substitutes.Select(static substitute => substitute.PhysicalPlan!.Node).ToList();
        Assert.Equal(2, plans.Count);
        Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, plans[0].Kind);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, plans[0].Children[0].Kind);
        Assert.Contains(plans[1].Kind, new[] { PhysicalOperatorKind.HashJoin, PhysicalOperatorKind.MergeJoin });
        Assert.Single(built);
        Assert.Single(built[0].Conjuncts);
    }

    [Fact]
    public void TheRuleHandsOverTheDriverPlansForAForcedIndex()
    {
        var setup = Build(
            columns => Compare(ComparisonOperator.Equal, columns.B, 5),
            new LogGetTableHints(ForcedIndexes: ["IX_B"]));
        var built = new List<IndexStrategyDriverResult>();
        var rule = new SelectToIndexSeekRule { PlansBuilt = built.Add };

        _ = rule.Apply(setup.Expression, setup.Context).ToList();

        var result = Assert.Single(built);
        Assert.Null(result.Unsupported);
        var solution = Assert.Single(result.Solutions);
        Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, solution.Plan!.Kind);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, solution.Plan.Children[0].Kind);
    }

    [Fact]
    public void AForceScanHintStillBuildsAStrategyWithoutASeek()
    {
        var setup = Build(
            columns => Compare(ComparisonOperator.Equal, columns.B, 5),
            new LogGetTableHints(ForceScan: true));

        Assert.Empty(StrategySeek(setup, 1));
    }

    [Fact]
    public void ADisjunctionOverTwoColumnsStaysOnTheExistingPath()
    {
        var setup = Build(columns => new ScaLogical(
            LogicalBoolOp.Or,
            EquatableList.Of<ScalarOp>(
                Compare(ComparisonOperator.Equal, columns.A, 1),
                Compare(ComparisonOperator.Equal, columns.B, 2))));

        Assert.Null(SelectToIndexSeekRule.BuildStrategy(setup.Expression, setup.Context));
    }
}
