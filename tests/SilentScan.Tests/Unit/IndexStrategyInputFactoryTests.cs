using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyInputFactoryTests
{
    private static readonly SqlType Int = new(SqlTypeCategory.Int);

    private static readonly CatalogIndex Clustered =
        new("PK_T", CatalogIndexKind.PrimaryKey, true, ["A"], [], IsClustered: true, IndexId: 1);

    private static readonly CatalogIndex OnB = new("IX_B", CatalogIndexKind.Index, false, ["B"], []);

    private static ScaConst Number(int value) => new(value, Int, false);

    private static (IndexStrategyFactoryRequest Request, ColRefId A, ColRefId B) Request(
        Func<ScaColRef, ScaColRef, ScalarOp[]> predicates,
        CatalogIndex[]? indexes = null,
        LogGetTableHints? hints = null)
    {
        CatalogColumn[] columns =
        [
            new("A", Int, false, false, false, false),
            new("B", Int, true, false, false, false),
        ];
        var table = new CatalogTable("dbo", "T", CatalogTableKind.Table, columns, indexes ?? [Clustered, OnB], "dbo.T", 0, RowCount: 1000);
        var colRefs = new ColRefTable();
        var a = colRefs.AllocateBaseColumn(table, columns[0]);
        var b = colRefs.AllocateBaseColumn(table, columns[1]);
        var get = new RelGet(
            table,
            "T",
            EquatableList.Of(a, b),
            EquatableList.Of(new ColumnBinding("A", a), new ColumnBinding("B", b)),
            TableHints: hints);
        var group = new EngineGroup(
            1,
            new LogicalProperties(
                ColRefSet.From([a, b]),
                ColRefSet.Empty,
                ColRefSet.Empty,
                [],
                ColRefEquivalenceClasses.Empty,
                null,
                [table]),
            new EngineStatsState(1000.0, 1000.0, new Dictionary<ColRefId, ColRefStatInfo>(), [], [], ConstraintProperty.Empty),
            new GroupSize(1, 1000, 1000, 8),
            table);
        group.Expressions.Add(new EngineGroupExpr(get, EquatableList.Of<int>()));
        var request = new IndexStrategyFactoryRequest(
            group,
            colRefs,
            predicates(new ScaColRef(a), new ScaColRef(b)),
            [a],
            new IndexStrategyContext())
        {
            CeOptions = CardinalityModelOptions.New(160),
        };
        return (request, a, b);
    }

    private static ScalarOp[] EqualB(ScaColRef b) => [new ScaComp(ComparisonOperator.Equal, b, Number(5))];

    [Fact]
    public void TheTableAndIndexFactsComeFromTheCatalog()
    {
        var (request, a, b) = Request((_, right) => EqualB(right));

        var input = IndexStrategyInputFactory.TryCreate(request)!;

        Assert.Equal(10, input.Table.Pages);
        Assert.Equal(1000, input.Table.CardinalityObjectRows);
        Assert.Equal([1, 2], input.Table.Indexes.Select(index => index.IndexId).ToList());
        Assert.Equal(1, input.Table.BaseIndex!.IndexId);
        Assert.Equal(ColRefSet.From([a, b]), input.Table.Indexes[1].CoveredColumns);
        Assert.Equal([b], input.Table.Indexes[1].KeyColumns);
        Assert.Null(input.Get.Hints);
    }

    [Fact]
    public void AHeapGetsItsOwnBaseIndex()
    {
        var (request, _, _) = Request((_, b) => EqualB(b), [OnB]);

        var input = IndexStrategyInputFactory.TryCreate(request)!;

        Assert.Equal(0, input.Table.BaseIndex!.IndexId);
        Assert.Equal([0, 2], input.Table.Indexes.Select(index => index.IndexId).ToList());
    }

    [Fact]
    public void TheConstructorAnalysesTheBuiltConjuncts()
    {
        var (request, a, b) = Request((left, right) =>
            [new ScaBetween(left, Number(1), Number(2), false), .. EqualB(right)]);
        var input = IndexStrategyInputFactory.TryCreate(request)! with
        {
            BuildIndex = _ => new IndexStrategyIndexBuildResult(new IndexStrategyCoveringCandidate(5, 10, ColRefSet.Empty)),
        };

        var state = IndexStrategyConstructor.Construct(input);

        Assert.Equal(3, state.Conjuncts.Count);
        Assert.Equal(ColRefSet.From([a, b]), state.Sets.SargableColumns);
        Assert.Equal(ColRefSet.Singleton(b), state.Sets.EqualityColumns);
    }

    [Fact]
    public void PredicatesTakeTheEngineShapes()
    {
        var (request, _, _) = Request((a, b) =>
        [
            new ScaIsNull(b, false),
            new ScaBetween(a, Number(1), Number(2), true),
            new ScaInList(a, EquatableList.Of<ScalarOp>(Number(1), Number(2)), false),
            new ScaInList(a, EquatableList.Of<ScalarOp>(Number(1), Number(2)), true),
            new ScaLike(a, new ScaParam("@p", Int), false),
            new ScaLike(a, new ScaParam("@p", Int), true),
        ]);

        var conjuncts = IndexStrategyInputFactory.TryCreate(request)!.PredicateConjuncts!;

        Assert.Equal(7, conjuncts.Count);
        Assert.Equal(0x42, conjuncts[0].ComparisonType);
        Assert.True(conjuncts[0].SecondOperandIsNullConstant);
        Assert.Equal([1, 4], conjuncts[1].Operands.Select(operand => operand.ComparisonType!.Value).ToList());
        Assert.Equal(2, conjuncts[2].LogicalKind);
        Assert.All(conjuncts.Skip(3).Take(2), conjunct => Assert.Equal(5, conjunct.ComparisonType));
        Assert.Equal(0x1ad, conjuncts[5].IntrinsicId);
        Assert.Equal(1, conjuncts[6].LogicalKind);
    }

    [Fact]
    public void HintsAndForcedIndexesAreTranslated()
    {
        var (request, _, _) = Request((_, b) => EqualB(b), hints: new LogGetTableHints(["ix_b"], ForceSeek: true));

        var input = IndexStrategyInputFactory.TryCreate(request)!;

        Assert.Equal(0x4000000UL, input.Get.Hints!.Flags);
        Assert.Equal([2], input.Get.ForcedIndexIds);
        Assert.True(input.Table.HasForceSeekHint);
    }

    [Fact]
    public void ANegationKeepsItsOperand()
    {
        var (request, _, _) = Request((_, b) => [new ScaLogical(LogicalBoolOp.Not, EquatableList.Of(EqualB(b)))]);

        var negation = Assert.Single(IndexStrategyInputFactory.TryCreate(request)!.PredicateConjuncts!);

        Assert.Equal(1, negation.LogicalKind);
        Assert.Equal(1U, negation.Arity);
        Assert.Equal(2, Assert.Single(negation.Operands).ComparisonType);
    }

    [Fact]
    public void LockWordsAndSeekColumnsReachTheHints()
    {
        var (request, _, _) = Request(
            (_, b) => EqualB(b),
            hints: new LogGetTableHints(ForceSeek: true, LockWords: 0x8, SeekIndex: "IX_B", SeekColumnCount: 1));

        var input = IndexStrategyInputFactory.TryCreate(request)!;

        Assert.Equal(0x4000001UL, input.Get.Hints!.Flags);
        Assert.Equal(1U, input.Get.Hints.Value30);
        Assert.Equal([2], input.Get.ForcedIndexIds);
        Assert.True(input.Table.HasSeekColumnsHint);
    }

    [Fact]
    public void TheKeyColumnsAreTheIndexedColumns()
    {
        var (request, a, b) = Request((_, right) => EqualB(right));

        var input = IndexStrategyInputFactory.TryCreate(request)!;

        Assert.Equal(ColRefSet.From([a, b]), input.Table.IndexedColumns);
        Assert.NotNull(input.Callees);
        Assert.True(input.Callees!.SetOptions!.AllowsFilteredIndex);
    }

    [Fact]
    public void ARedundantNotNullTestNeedsTheNullRejectionSwitchFromLevel170()
    {
        var (request, _, _) = Request((_, b) => [new ScaIsNull(b, true), .. EqualB(b)]);
        var modern = request with { Context = new IndexStrategyContext { CompatibilityLevel = 170 } };

        Assert.Null(IndexStrategyInputFactory.TryCreate(modern));
        Assert.True(IndexStrategyInputFactory.TryCreate(modern with { FeatureSwitches = _ => true })!.Context.OptionBit(271));
        Assert.NotNull(IndexStrategyInputFactory.TryCreate(request));
    }

    [Fact]
    public void AConvertedTableColumnIsFoundByTheImplicitAndSafeTests()
    {
        var column = new IndexStrategyColumnRef(new ColRefId(3), 0x23);
        var operand = new IndexStrategyOperand(0x60)
        {
            Type = new SqlType(SqlTypeCategory.BigInt),
            Implicit = true,
            Source = new IndexStrategyOperand(0x63) { Column = column, Type = Int },
        };

        Assert.Equal(new ColRefId(3), IndexStrategyIndexBuildCallees.ImplicitConvertOfTableColumn(operand));
        Assert.Null(IndexStrategyIndexBuildCallees.ImplicitConvertOfTableColumn(operand with { Implicit = false }));
        Assert.Equal(new ColRefId(3), IndexStrategyIndexBuildCallees.SafeConvertOfTableColumn(operand, 160));
        Assert.Null(IndexStrategyIndexBuildCallees.SafeConvertOfTableColumn(operand with { Type = new SqlType(SqlTypeCategory.TinyInt) }, 160));
        Assert.Null(IndexStrategyIndexBuildCallees.SafeConvertOfTableColumn(operand.Source!, 160));
    }

    [Fact]
    public void ADisjunctionOverTwoColumnsGivesAnInput()
    {
        var (request, _, _) = Request((a, b) => [new ScaLogical(LogicalBoolOp.Or, EquatableList.Of<ScalarOp>(EqualB(a)[0], EqualB(b)[0]))]);

        Assert.NotNull(IndexStrategyInputFactory.TryCreate(request));
    }

    [Fact]
    public void WhatCannotBeSuppliedGivesNoInput()
    {
        IndexStrategyFactoryRequest[] requests =
        [
            Request((_, b) => EqualB(b), [Clustered, OnB with { IsFiltered = true }]).Request,
            Request((_, b) => EqualB(b), hints: new LogGetTableHints(TableSample: true)).Request,
            Request((_, b) => EqualB(b), hints: new LogGetTableHints(["missing"])).Request,
            Request((a, _) => [new ScaLike(a, Number(1), false)]).Request,
            Request((_, b) => EqualB(b), [Clustered, OnB with { IsColumnstore = true }]).Request,
            Request((_, b) => EqualB(b), hints: new LogGetTableHints(["7"])).Request,
            Request((a, b) => [new ScaComp(ComparisonOperator.NotEqual, a, b)]).Request,
        ];

        Assert.All(requests, request => Assert.Null(IndexStrategyInputFactory.TryCreate(request)));
    }
}
