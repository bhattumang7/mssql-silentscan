using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyRewritePredicatesTests
{
    private static ColRefSet Columns(params int[] ids) => ColRefSet.From(ids.Select(static id => new ColRefId(id)));

    private static IndexStrategyColumnRef Column(int id) => new(new ColRefId(id), 0x23);

    private static IndexStrategyOperand Member(int kind, SqlTypeCategory category = SqlTypeCategory.Int) =>
        new(0x63) { Column = Column(1), Type = new SqlType(category), MemberKind = kind };

    private static IndexStrategyOperand Value(int kind = 4) => new(0x62) { MemberKind = kind };

    private static IndexStrategyConjunct Compare(int type, IndexStrategyOperand left, IndexStrategyOperand right) =>
        new() { OperatorId = 0x64, ComparisonType = type, Values = [left, right] };

    private static IndexStrategyConjunct Uses(int column) => new() { UsedColumns = [Column(column)] };

    private static (IndexStrategyRewriteSink Sink, List<IndexStrategyRewriteRequest> Requests) Run(
        IndexStrategyConjunct conjunct,
        IndexStrategyRewrite? rewrite = null,
        Func<IndexStrategyConjunct, IndexStrategyConjunct, bool>? match = null)
    {
        var requests = new List<IndexStrategyRewriteRequest>();
        var input = new IndexStrategyConstructorInput(
            new IndexStrategyContext(),
            new IndexStrategyGetExpression(),
            new IndexStrategyTableFacts
            {
                Columns = Columns(1, 3),
                IndexedColumns = Columns(3),
                SecondIndexedColumns = Columns(1),
                ComputedColumnMap = [new IndexStrategyComputedMapEntry(Columns(1), new ColRefId(3))],
            },
            new IndexStrategyRequirements())
        {
            ImplicationRules = request =>
            {
                requests.Add(request);
                return rewrite is null ? [] : [rewrite];
            },
            ConjunctsMatch = match ?? (static (left, right) => ReferenceEquals(left, right)),
        };
        var sink = new IndexStrategyRewriteSink([conjunct], [-1]);
        IndexStrategyRewritePredicates.Generate(input, sink, 0);
        return (sink, requests);
    }

    [Fact]
    public void AReplacingRewriteIsAppendedAndGrouped()
    {
        var added = Uses(3);
        var (sink, requests) = Run(Compare(1, Member(1), Value()), new IndexStrategyRewrite(true, [added]));

        Assert.Equal([new ColRefId(3)], Assert.Single(requests).CandidateColumns);
        Assert.Equal(1, requests[0].ComparisonType);
        Assert.Equal(2, sink.Conjuncts.Count);
        Assert.Same(added, sink.Conjuncts[1]);
        Assert.Equal([-1, 0], sink.Sources);
        Assert.Equal([1], Assert.Single(Assert.Single(sink.Groups)!)!.ToList());
    }

    [Fact]
    public void ARewriteThatDoesNotReplaceIsAppendedWithoutAGroup()
    {
        var (sink, _) = Run(Compare(1, Member(1), Value()), new IndexStrategyRewrite(false, [Uses(3)]));

        Assert.Equal(2, sink.Conjuncts.Count);
        Assert.Empty(sink.Groups);
    }

    [Fact]
    public void AMatchingConjunctIsReused()
    {
        var (sink, _) = Run(
            Compare(1, Member(1), Value()),
            new IndexStrategyRewrite(true, [Uses(3)]),
            static (_, _) => true);

        Assert.Single(sink.Conjuncts);
        Assert.Equal([0], Assert.Single(Assert.Single(sink.Groups)!)!.ToList());
    }

    [Fact]
    public void ConjunctionsAreSplitAndUnindexedRewritesDropped()
    {
        var both = new IndexStrategyConjunct
        {
            OperatorId = 0x59,
            LogicalKind = 0,
            Operands = [Uses(3), Uses(1)],
            UsedColumns = [Column(3), Column(1)],
        };
        var (split, _) = Run(Compare(1, Member(1), Value()), new IndexStrategyRewrite(true, [both]));
        var (dropped, _) = Run(Compare(1, Member(1), Value()), new IndexStrategyRewrite(true, [Uses(7)]));
        var (empty, _) = Run(Compare(1, Member(1), Value()), new IndexStrategyRewrite(true, [new IndexStrategyConjunct()]));

        Assert.Equal(3, split.Conjuncts.Count);
        Assert.Single(dropped.Conjuncts);
        Assert.Single(empty.Conjuncts);
    }

    [Fact]
    public void AColumnOnTheRightReversesTheComparisonAndExpressionsOfferTheirColumn()
    {
        var (_, reversed) = Run(Compare(1, Value(), Member(1)));
        var (_, expression) = Run(Compare(1, Member(3), Value(5)));

        Assert.Equal(4, Assert.Single(reversed).ComparisonType);
        Assert.Equal([new ColRefId(1), new ColRefId(3)], Assert.Single(expression).CandidateColumns);
    }

    [Theory]
    [InlineData(1, SqlTypeCategory.Int, 6, 2, false)]
    [InlineData(1, SqlTypeCategory.Int, 0, 2, false)]
    [InlineData(6, SqlTypeCategory.Int, 4, 2, false)]
    [InlineData(2, SqlTypeCategory.Bit, 4, 2, true)]
    [InlineData(2, SqlTypeCategory.Bit, 4, 1, false)]
    [InlineData(2, SqlTypeCategory.Bit, 5, 2, false)]
    [InlineData(2, SqlTypeCategory.Int, 5, 1, true)]
    public void TheMemberKindsDecideWhetherTheRulesRun(
        int columnKind,
        SqlTypeCategory category,
        int otherKind,
        int type,
        bool runs)
    {
        var (_, requests) = Run(Compare(type, Member(columnKind, category), Value(otherKind)));

        Assert.Equal(runs, requests.Count == 1);
    }

    [Fact]
    public void OnlyRangeAndEqualityComparisonsAreRewritten()
    {
        Assert.Empty(Run(Compare(5, Member(1), Value())).Requests);
        Assert.Empty(Run(new IndexStrategyConjunct { OperatorId = 0x59 }).Requests);
    }
}
