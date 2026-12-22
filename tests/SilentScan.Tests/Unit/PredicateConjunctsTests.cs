using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class PredicateConjunctsTests
{
    private sealed record Logical(int LogicalKind) : ScalarOp, ILogicalOperator
    {
        public override int ClassNo => PredicateConjuncts.LogicalClassNo;
    }

    private sealed record Constant(byte ConstantTypeCode, byte ConstantState, byte ConstantByte) : ScalarOp, IConstantOperator
    {
        public override int ClassNo => ScalarClassNo.Constant;
    }

    private sealed record Comparison(int ComparisonCode) : ScalarOp, IComparisonOperatorNode
    {
        public override int ClassNo => PredicateConjuncts.ComparisonClassNo;
    }

    private sealed record Column(ColRefId? Id) : ScalarOp, IColumnOperator
    {
        public override int ClassNo => ScalarClassNo.Identifier;

        ColRefId? IColumnOperator.Column => Id;
    }

    private sealed record Other : ScalarOp;

    private static EngineExpr Node(ScalarOp op, params EngineExpr[] children) => new(op, EquatableList.Of(children));

    private static EngineExpr Id(int? id) => Node(new Column(id is { } value ? new ColRefId(value) : null));

    private static List<EngineExpr> Collect(EngineExpr expr)
    {
        var output = new List<EngineExpr>();
        PredicateConjuncts.Collect(expr, output);
        return output;
    }

    [Fact]
    public void ConjunctionYieldsItsDirectChildrenOnly()
    {
        var inner = Node(new Logical(0), Node(new Other()), Node(new Other()));
        var result = Collect(Node(new Logical(0), inner, Node(new Other())));
        Assert.Equal(2, result.Count);
        Assert.Same(inner, result[0]);
    }

    [Fact]
    public void OtherLogicalKindsAndClassesAreOneConjunct()
    {
        var disjunction = Node(new Logical(2), Node(new Other()));
        Assert.Same(disjunction, Assert.Single(Collect(disjunction)));
        var other = Node(new Other());
        Assert.Same(other, Assert.Single(Collect(other)));
    }

    [Theory]
    [InlineData(0x68, 0, 1, 0)]
    [InlineData(0x38, 0, 1, 1)]
    [InlineData(0x68, 3, 1, 1)]
    [InlineData(0x68, 0, 0, 1)]
    public void OnlyTheTrueBitConstantIsDropped(byte type, byte state, byte value, int expected) =>
        Assert.Equal(expected, Collect(Node(new Constant(type, state, value))).Count);

    [Theory]
    [InlineData(2, true)]
    [InlineData(0x42, true)]
    [InlineData(1, false)]
    [InlineData(0x82, false)]
    public void EqualityCodes(int code, bool expected) =>
        Assert.Equal(expected, PredicateConjuncts.IsEquality(Node(new Comparison(code))));

    [Fact]
    public void NonComparisonIsNotEquality() => Assert.False(PredicateConjuncts.IsEquality(Node(new Other())));

    private static List<ColRefId> Extract(params EngineExpr[] predicates)
    {
        var output = new List<ColRefId>();
        PredicateConjuncts.ExtractKeyColumns(
            predicates,
            ColRefSet.From([new ColRefId(1), new ColRefId(2)]),
            expr => (expr.Operator as IColumnOperator)?.Column is { } id ? ColRefSet.Singleton(id) : ColRefSet.Empty,
            output);
        return output;
    }

    [Fact]
    public void KeyColumnAgainstNonKeySide()
    {
        var equal = new Comparison(2);
        Assert.Equal([new ColRefId(1)], Extract(Node(equal, Id(1), Id(7))));
        Assert.Equal([new ColRefId(2)], Extract(Node(equal, Id(7), Id(2))));
        Assert.Equal([new ColRefId(2)], Extract(Node(equal, Node(new Other()), Id(2))));
        Assert.Equal([new ColRefId(2)], Extract(Node(equal, Id(null), Id(2))));
        Assert.Empty(Extract(Node(equal, Id(1), Id(2))));
        Assert.Empty(Extract(Node(new Comparison(3), Id(1), Id(7))));
        Assert.Single(Extract(Node(equal, Id(1), Id(7)), Node(equal, Id(1), Id(8))));
    }
}
