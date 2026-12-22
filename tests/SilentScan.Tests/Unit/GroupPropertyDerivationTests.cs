using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class GroupPropertyDerivationTests
{
    private sealed record Node : ScalarOp;

    private sealed class Properties(int kind) : DerivedGroupProperties
    {
        public override int Kind => kind;

        public int Prepared { get; private set; }

        public double? Recomputed { get; private set; }

        public override void PrepareForDerivation() => Prepared++;

        public override void RecomputeStatistics(double rows) => Recomputed = rows;
    }

    private sealed class Deriver : GroupPropertyDerivation
    {
        public Dictionary<EngineExpr, Properties> Stored { get; } = new(ReferenceEqualityComparer.Instance);

        public List<EngineExpr> Derived { get; } = [];

        public int Kind { get; init; } = 1;

        public double? Rows { get; init; }

        protected override DerivedGroupProperties? Properties(EngineExpr expr) => Stored.GetValueOrDefault(expr);

        protected override DerivedGroupProperties CreateProperties(EngineExpr expr) => Stored[expr] = new Properties(Kind);

        protected override void DeriveOperator(EngineExpr expr, DerivedGroupProperties properties, byte level) => Derived.Add(expr);

        protected override double? ActualRows(EngineExpr expr) => Rows;
    }

    private static EngineExpr Expr(params EngineExpr[] children) => new(new Node(), EquatableList.Of(children));

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void ChildrenFirstAndOptionalPreparation(bool prepare, int count)
    {
        var child = Expr();
        var root = Expr(child);
        var deriver = new Deriver();
        deriver.Derive(root, 1, prepare);
        Assert.Same(child, deriver.Derived[0]);
        Assert.Same(root, deriver.Derived[1]);
        Assert.Equal(count, deriver.Stored[root].Prepared);
    }

    [Theory]
    [InlineData(3, 3, 0)]
    [InlineData(1, 3, 1)]
    [InlineData(3, 1, 0)]
    public void SkipsWhenLevelsAlreadyDerived(byte done, byte wanted, int calls)
    {
        var root = Expr();
        var deriver = new Deriver();
        deriver.Stored[root] = new Properties(0) { DerivedLevels = done };
        deriver.Derive(root, wanted, true);
        Assert.Equal(calls, deriver.Derived.Count);
        Assert.Equal(0, deriver.Stored[root].Prepared);
    }

    [Theory]
    [InlineData(1, 2, 5.0, true)]
    [InlineData(2, 2, 5.0, false)]
    [InlineData(1, 1, 5.0, false)]
    [InlineData(1, 2, -1.0, false)]
    [InlineData(1, 2, null, false)]
    [InlineData(1, 2, double.NaN, true)]
    public void ForcesRowsOnlyForTableGroupsAtCardinalityLevel(int kind, byte level, double? rows, bool forced)
    {
        var root = Expr();
        var deriver = new Deriver { Kind = kind, Rows = rows };
        deriver.Derive(root, level, false);
        Assert.Equal(forced, deriver.Stored[root].Recomputed is not null);
    }

    [Theory]
    [InlineData(0.0, 10000.0)]
    [InlineData(9090.0, 10000.0)]
    [InlineData(10000.0, 11000.0)]
    [InlineData(9092.0, 10001.2)]
    [InlineData(double.PositiveInfinity, double.MaxValue)]
    [InlineData(double.NaN, 0.0)]
    public void MaximumFromActual(double actual, double expected) =>
        Assert.Equal(expected, GroupPropertyDerivation.MaximumFromActual(actual), 9);

    [Fact]
    public void RowCap()
    {
        Assert.Equal(GroupPropertyDerivation.LargestRows, GroupPropertyDerivation.CappedRows(double.MaxValue));
        Assert.Equal(5.0, GroupPropertyDerivation.CappedRows(5.0));
    }

    [Theory]
    [InlineData(50000.0, 3.0, 50000.0, 3.0)]
    [InlineData(1.0, 30.0, 10000.0, 0.0)]
    [InlineData(1.0, 20.0, 10000.0, 20.0)]
    public void ForceRowsRaisesUpperAndResetsLower(double upper, double lower, double expectedUpper, double expectedLower)
    {
        var properties = new Properties(1) { MaximumRows = upper, MinimumRows = lower };
        GroupPropertyDerivation.ForceRows(properties, 20.0);
        Assert.Equal(expectedUpper, properties.MaximumRows);
        Assert.Equal(expectedLower, properties.MinimumRows);
        Assert.Equal(20.0, properties.Recomputed);
    }
}
