using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyColumnAnalysisTests
{
    private static ColRefId Id(int id) => new(id);

    private static ColRefSet Columns(params int[] ids) => ColRefSet.From(ids.Select(Id));

    private static IndexStrategyComputedExpression Reference(bool defined, byte type = 231, ushort length = 10) =>
        new(0x63)
        {
            TypeId = type,
            Length = length,
            HasColumnReference = true,
            ColumnReferenceHasDefinition = defined,
        };

    private static IndexStrategyComputedExpression Convert(
        IndexStrategyComputedExpression source,
        byte type,
        ushort length,
        IndexStrategyComputedExpression? style = null) =>
        new(0x60)
        {
            TypeId = type,
            Length = length,
            Arguments = style is null ? [source] : [source, style],
        };

    private static IReadOnlySet<int> Collect(
        IndexStrategyComputedExpression expression,
        byte valueClass = 0,
        byte flags63 = 0,
        byte flagsD9 = 0) =>
        IndexStrategyColumnAnalysis.CollectNonWideningComputedColumns(
            new IndexStrategyTableFacts
            {
                FlagsD9 = flagsD9,
                ComputedColumns = [new IndexStrategyComputedColumn(3, valueClass, expression)],
            },
            flags63);

    [Theory]
    [InlineData(0x23, false, true)]
    [InlineData(0x23, true, true)]
    [InlineData(0x2e, false, false)]
    [InlineData(0x2e, true, true)]
    [InlineData(0x24, false, true)]
    [InlineData(0x25, false, true)]
    [InlineData(0x26, false, true)]
    [InlineData(0x2f, false, true)]
    [InlineData(0x33, false, false)]
    [InlineData(0x34, false, true)]
    [InlineData(0x3b, false, true)]
    [InlineData(0x3c, false, false)]
    [InlineData(0x90, false, false)]
    public void ReferencedColumnsAreChosenByValueClass(int valueClass, bool flag, bool expected)
    {
        var column = new IndexStrategyColumnRef(Id(1), (byte)valueClass) { HasClassFlag40000 = flag };

        Assert.Equal(expected, IndexStrategyColumnAnalysis.IsReferenced(column));
    }

    [Theory]
    [InlineData(0x23, false, false, true)]
    [InlineData(0x23, true, false, false)]
    [InlineData(0x23, true, true, true)]
    [InlineData(0x24, false, false, false)]
    [InlineData(0x26, false, false, true)]
    [InlineData(0x2f, false, false, true)]
    public void PredicateColumnsUseTheirOwnClassTest(int valueClass, bool flag, bool isVirtual, bool expected)
    {
        var column = new IndexStrategyColumnRef(Id(1), (byte)valueClass)
        {
            HasClassFlag40000 = flag,
            IsVirtualColumn = isVirtual,
        };

        Assert.Equal(expected, IndexStrategyColumnAnalysis.IsPredicateColumn(column));
    }

    [Fact]
    public void NullRejectedCandidatesNeedABaseTableExpressionVirtualOrClass2fColumn()
    {
        var plain = new IndexStrategyColumnRef(Id(1), 0x23);

        Assert.False(IndexStrategyColumnAnalysis.IsNullRejectedCandidate(plain));
        Assert.True(IndexStrategyColumnAnalysis.IsNullRejectedCandidate(plain with { IsBaseTableColumn = true }));
        Assert.True(IndexStrategyColumnAnalysis.IsNullRejectedCandidate(plain with { ReportsExpression = true }));
        Assert.True(IndexStrategyColumnAnalysis.IsNullRejectedCandidate(plain with { IsVirtualColumn = true }));
        Assert.True(IndexStrategyColumnAnalysis.IsNullRejectedCandidate(plain with { ValueClass = 0x2f }));
    }

    [Fact]
    public void CollectingReferencedColumnsSkipsOtherTablesButKeepsTheExpressionMark()
    {
        var result = IndexStrategyColumnAnalysis.CollectReferencedColumns(
        [
            new IndexStrategyColumnRef(Id(1), 0x23),
            new IndexStrategyColumnRef(Id(2), 0x23) { OwnedByTable = false, ReportsExpression = true },
            new IndexStrategyColumnRef(Id(3), 0x90),
        ]);

        Assert.Equal(Columns(1), result.Columns);
        Assert.True(result.HasExpressionColumn);
    }

    [Fact]
    public void EveryMandatoryColumnMustBeInTheOutput()
    {
        var output = Columns(1, 2);

        Assert.True(IndexStrategyColumnAnalysis.HasEveryMandatoryColumn([], output));
        Assert.True(IndexStrategyColumnAnalysis.HasEveryMandatoryColumn([Id(1), Id(2)], output));
        Assert.False(IndexStrategyColumnAnalysis.HasEveryMandatoryColumn([Id(3)], output));
        Assert.False(IndexStrategyColumnAnalysis.HasEveryMandatoryColumn([null], output));
        Assert.False(IndexStrategyColumnAnalysis.HasEveryMandatoryColumn(null, output));
    }

    [Fact]
    public void ColumnReferencesAndConstantsAreNotCollected()
    {
        Assert.Empty(Collect(Reference(false)));
        Assert.Empty(Collect(new IndexStrategyComputedExpression(0x62)));
        Assert.Empty(Collect(new IndexStrategyComputedExpression(0x63)));
        Assert.Equal(3, Assert.Single(Collect(Reference(true))));
        Assert.Equal(3, Assert.Single(Collect(new IndexStrategyComputedExpression(0x61))));
    }

    [Fact]
    public void OnlyUnicodeWideningConversionsAreSeenThrough()
    {
        Assert.Empty(Collect(Convert(Reference(false, 239, 10), 231, 10)));
        Assert.Empty(Collect(Convert(Reference(false, 231, 10), 231, 0xffff)));
        Assert.Empty(Collect(Convert(Reference(false), 231, 20, new IndexStrategyComputedExpression(0x62))));
        Assert.Single(Collect(Convert(Reference(false, 231, 20), 231, 10)));
        Assert.Single(Collect(Convert(Reference(false, 167, 10), 231, 20)));
        Assert.Single(Collect(Convert(Reference(false), 167, 20)));
        Assert.Single(Collect(Convert(Reference(false), 231, 20, Reference(false))));
    }

    [Fact]
    public void ComputedColumnCollectionHasItsOwnExits()
    {
        var expression = new IndexStrategyComputedExpression(0x61);

        Assert.Empty(Collect(expression, valueClass: 0x2f));
        Assert.Empty(Collect(expression, flags63: 1));
        Assert.Empty(Collect(expression, flagsD9: 8));
    }
}
