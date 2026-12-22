using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyConjunctAnalysisTests
{
    private static ColRefId Id(int id) => new(id);

    private static ColRefSet Columns(params int[] ids) => ColRefSet.From(ids.Select(Id));

    private static IndexStrategyColumnRef Column(int id) => new(Id(id), 0x23);

    private static IndexStrategyConjunct Uses(params IndexStrategyColumnRef[] columns) => new() { UsedColumns = columns };

    private static IndexStrategyConjunct NotNull(int column, params IndexStrategyColumnRef[] rejecting) =>
        new()
        {
            UsedColumns = [Column(column)],
            OperatorId = 0x64,
            ComparisonType = 0x25,
            SecondOperandIsNullConstant = true,
            NullRejectingColumns = rejecting,
        };

    private static IndexStrategyPredicateInfo Info(int kind, int column, byte marks = 0) =>
        new(kind, column) { Marks = marks, Columns = Columns(column) };

    private static IndexStrategyConjunctSets Sets(
        IReadOnlyList<IndexStrategyConjunct> conjuncts,
        IReadOnlyList<IndexStrategyPredicateInfo> infos,
        bool track = false,
        IReadOnlySet<int>? residual = null,
        int? bookmark = null) =>
        IndexStrategyConjunctAnalysis.BuildColumnSets(new IndexStrategyConjunctSetInput(
            conjuncts,
            infos,
            ColRefSet.Empty,
            residual,
            bookmark is { } id ? Id(id) : null,
            track));

    [Fact]
    public void IsNotNullNeedsTwoOperandsTheIsNotComparisonAndANullConstant()
    {
        var test = NotNull(1);

        Assert.True(IndexStrategyConjunctAnalysis.IsNotNullTest(test));
        Assert.True(IndexStrategyConjunctAnalysis.IsNotNullTest(
            test with { SecondOperandIsNullConstant = false, FirstOperandIsNullConstant = true }));
        Assert.False(IndexStrategyConjunctAnalysis.IsNotNullTest(test with { SecondOperandIsNullConstant = false }));
        Assert.False(IndexStrategyConjunctAnalysis.IsNotNullTest(test with { Arity = 3 }));
        Assert.False(IndexStrategyConjunctAnalysis.IsNotNullTest(test with { ComparisonType = 5 }));
        Assert.False(IndexStrategyConjunctAnalysis.IsNotNullTest(test with { OperatorId = 0x63 }));
    }

    [Theory]
    [InlineData(0x62, 3, true)]
    [InlineData(0x62, 2, false)]
    [InlineData(0x63, 3, false)]
    public void ANullConstantIsAConstantInStateThree(int operatorId, int state, bool expected) =>
        Assert.Equal(expected, IndexStrategyConjunctAnalysis.IsNullConstant(operatorId, (byte)state));

    [Fact]
    public void NotEqualBecomesADisjunctionUnlessASeekSpecificationExists()
    {
        var conjunct = new IndexStrategyConjunct { OperatorId = 0x64, ComparisonType = 5 };

        var rewritten = IndexStrategyConjunctAnalysis.RewriteNotEqual(conjunct, false);

        Assert.Equal(0x59, rewritten.OperatorId);
        Assert.Equal(2, rewritten.LogicalKind);
        Assert.Equal([1, 4], rewritten.Operands.Select(operand => operand.ComparisonType!.Value).ToList());
        Assert.All(rewritten.Operands, operand => Assert.Equal(0x64, operand.OperatorId));
        Assert.Null(rewritten.ComparisonType);
        Assert.Same(conjunct, IndexStrategyConjunctAnalysis.RewriteNotEqual(conjunct, true));
        var equal = conjunct with { ComparisonType = 0 };
        Assert.Same(equal, IndexStrategyConjunctAnalysis.RewriteNotEqual(equal, false));
    }

    [Fact]
    public void AnOriginalConjunctOnOneColumnGetsIntervalAnalysis()
    {
        var info = IndexStrategyConjunctAnalysis.Analyze(Uses(Column(4), Column(4)), 0, 1, ColRefSet.Empty, true, Kind(2));

        Assert.Equal(2, info.Kind);
        Assert.Equal(4, info.Column);
        Assert.Equal(Columns(4), info.Columns);
        Assert.Equal(0, info.Marks);
    }

    [Fact]
    public void AnImpliedConjunctIsMarked()
    {
        var info = IndexStrategyConjunctAnalysis.Analyze(Uses(Column(4)), 1, 1, ColRefSet.Empty, true, Kind(2));

        Assert.Equal(IndexStrategyPredicateInfo.Implied, info.Marks);
    }

    [Fact]
    public void TwoColumnsAnalyseMultipleIntervalsOnlyWhenEnabled()
    {
        var conjunct = Either(Compare(), Compare()) with { UsedColumns = [Column(1), Column(2)] };

        var enabled = IndexStrategyConjunctAnalysis.Analyze(conjunct, 0, 1, ColRefSet.Empty, true, Kind(2));
        var disabled = IndexStrategyConjunctAnalysis.Analyze(conjunct, 0, 1, ColRefSet.Empty, false, Kind(2));

        Assert.Equal(8, enabled.Kind);
        Assert.Equal(1, disabled.Kind);
        Assert.Equal(0, disabled.Column);
        Assert.Equal(Columns(1, 2), disabled.Columns);
    }

    [Fact]
    public void AColumnOfAnotherTableOnlyTestsTheSeekSpecification()
    {
        var conjunct = Uses(Column(1) with { IsComparableType = false }, Column(9) with { OwnedByTable = false });

        var hit = IndexStrategyConjunctAnalysis.Analyze(conjunct, 0, 1, Columns(9), true, Kind(2));
        var miss = IndexStrategyConjunctAnalysis.Analyze(conjunct, 0, 1, Columns(7), true, Kind(2));

        Assert.Equal(1, hit.Kind);
        Assert.Equal(Columns(1), hit.Columns);
        Assert.Equal(IndexStrategyPredicateInfo.ReferencesSeekSpecification, hit.Marks);
        Assert.Equal(0, miss.Marks);
    }

    [Fact]
    public void OnlyKindsTwoToNineExceptEightAddSargableColumns()
    {
        var infos = new[] { Info(1, 1), Info(2, 2), Info(3, 3), Info(8, 4), Info(9, 5), Info(10, 6), Info(5, 7) };

        var sets = Sets(infos.Select(info => Uses(Column(info.Column))).ToList(), infos);

        Assert.Equal(Columns(2, 3, 5, 7), sets.SargableColumns);
        Assert.Equal(Columns(2), sets.EqualityColumns);
        Assert.Equal(Columns(7), sets.KindFiveColumns);
        Assert.Equal(Columns(2, 3, 5, 7), sets.OtherColumns);
        Assert.Equal(Columns(1, 2, 3, 4, 5, 6, 7), sets.ReferencedColumns);
    }

    [Fact]
    public void ResidualConjunctsLimitTheReferencedColumns()
    {
        var sets = Sets(
            [Uses(Column(1)), Uses(Column(2))],
            [Info(2, 1), Info(2, 2)],
            residual: new HashSet<int> { 1 });

        Assert.Equal(Columns(2), sets.ReferencedColumns);
        Assert.Equal(Columns(1, 2), sets.SargableColumns);
    }

    [Fact]
    public void MarksControlTheExtraSetsAndImpliedConjunctsAreNotOriginal()
    {
        var sets = Sets(
            [Uses(Column(1)), Uses(Column(2)), Uses(Column(3))],
            [Info(2, 1, 0x10), Info(2, 2, 0x02), Info(2, 3, 0x04)],
            bookmark: 3);

        Assert.Equal(Columns(2, 3), sets.OtherColumns);
        Assert.Equal(Columns(2), sets.SecondEqualityColumns);
        Assert.Equal([0, 1], sets.OriginalConjuncts.ToList());
        Assert.True(sets.ReferencesBookmark);
    }

    [Fact]
    public void DisjunctCountsTakeTheLargestArityOfColumnsWithoutEquality()
    {
        var sets = Sets(
            [Uses() with { Arity = 3 }, Uses() with { Arity = 7 }, Uses() with { Arity = 4 }, Uses(), Uses() with { Arity = 9 }],
            [Info(5, 1), Info(5, 1), Info(5, 1), Info(2, 2), Info(5, 2)]);

        var pair = Assert.Single(sets.DisjunctCounts);
        Assert.Equal(1, pair.Key);
        Assert.Equal(7u, pair.Value);
    }

    [Fact]
    public void ANotNullTestOnANullRejectedColumnIsRedundant()
    {
        var rejecting = Column(1) with { IsBaseTableColumn = true };
        IndexStrategyConjunct[] conjuncts =
        [
            Uses(Column(1)) with { NullRejectingColumns = [rejecting] },
            NotNull(1),
            NotNull(2),
        ];
        IndexStrategyPredicateInfo[] infos = [Info(2, 1), Info(3, 1), Info(3, 2)];

        var tracked = Sets(conjuncts, infos, track: true);
        var untracked = Sets(conjuncts, infos);

        Assert.Equal([1], tracked.RedundantNotNullConjuncts.ToList());
        Assert.Equal(Columns(1, 2), tracked.OtherColumns);
        Assert.Empty(untracked.RedundantNotNullConjuncts);
    }

    [Fact]
    public void ConjunctsSortByAscendingRowsKeepingTies()
    {
        double[] rows = [30, 10, 20, 10];

        var order = IndexStrategyConjunctAnalysis.SortBySelectivity(
            rows.Select(value => new IndexStrategyConjunct { EstimatedRows = value }).ToList());

        Assert.Equal([1, 3, 2, 0], order);
    }

    [Fact]
    public void SeekWarningsAreAddedOnceAndUpdated()
    {
        var warnings = new List<IndexStrategySeekWarning>();
        var conjunct = new IndexStrategyConjunct
        {
            EstimatedRows = 5,
            Arguments =
            [
                new IndexStrategyConvertingArgument(true, 3, "a"),
                new IndexStrategyConvertingArgument(false, 4, "b"),
            ],
        };

        IndexStrategyConjunctAnalysis.CollectSeekWarnings([conjunct, conjunct with { EstimatedRows = 8 }], 100, warnings);

        var warning = Assert.Single(warnings);
        Assert.Equal(3, warning.ColumnKey);
        Assert.Equal(8, warning.EstimatedRows);
        Assert.Equal(100, warning.TableRows);
    }

    private static Func<IndexStrategyConjunct, IndexStrategyColumnRef, IndexStrategyPredicateInfo, IndexStrategyPredicateInfo> Kind(
        int kind) =>
        (_, column, info) => info with { Kind = kind, Column = column.Column.Value };

    private static IndexStrategyConjunct Compare() => new() { OperatorId = 0x64, ComparisonType = 2 };

    private static IndexStrategyConjunct Both(params IndexStrategyConjunct[] operands) =>
        new() { OperatorId = 0x59, LogicalKind = 0, Operands = operands };

    private static IndexStrategyConjunct Either(params IndexStrategyConjunct[] operands) =>
        new() { OperatorId = 0x59, LogicalKind = 2, Operands = operands };

    [Fact]
    public void MultipleIntervalsNeedADisjunctionOfComparisonsOrShortConjunctions()
    {
        var seed = new IndexStrategyPredicateInfo(1, 0);
        var intrinsic = new IndexStrategyConjunct { OperatorId = 0x58 };
        int Analysed(IndexStrategyConjunct conjunct) =>
            IndexStrategyConjunctAnalysis.AnalyzeMultipleIntervals(conjunct, 2, seed).Kind;

        Assert.Equal(8, Analysed(Either(Compare(), Both(Compare(), Compare()))));
        Assert.Equal(8, Analysed(Either(Both(intrinsic), Compare())));
        Assert.Equal(1, Analysed(Both(Compare(), Compare())));
        Assert.Equal(1, Analysed(Compare()));
        Assert.Equal(1, Analysed(Either(Compare(), intrinsic)));
        Assert.Equal(1, Analysed(Either(Either(Compare()), Compare())));
        Assert.Equal(1, Analysed(Either(Both(Compare(), Compare(), Compare()))));
        Assert.Equal(1, Analysed(Either(Both(Compare(), intrinsic))));
    }
}
