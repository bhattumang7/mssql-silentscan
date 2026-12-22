using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class NotificationRewriteTests
{
    private sealed record Node(int Class) : ScalarOp
    {
        public override int ClassNo => Class;
    }

    private sealed class Rewrite : NotificationRewrite
    {
        public EngineExpr? Plan { get; init; }

        public EngineExpr? Rewritten { get; init; }

        public bool Skip { get; init; }

        public uint Rows { get; init; }

        public bool Sparse { get; init; }

        public int Registered { get; private set; }

        public EngineExpr? Target { get; private set; }

        public List<byte> Levels { get; } = [];

        protected override EngineExpr? FireIntrinsic(EngineExpr input, EngineExpr target, uint sweepValue)
        {
            Target = target;
            return Plan;
        }

        protected override void RegisterDetails() => Registered++;

        protected override bool SkipsRewrite() => Skip;

        protected override uint Measure(EngineExpr input) => Rows;

        protected override EngineExpr? RewriteForSubscription(EngineExpr input) => Rewritten;

        protected override void Derive(EngineExpr expr, byte level) => Levels.Add(level);

        protected override ColRefSet OutputColumns(EngineExpr expr) => ColRefSet.Singleton(new ColRefId(1));

        protected override NotificationColumn Describe(ColRefId column) => new(true, 0x38, Sparse ? 0x20000u : 0u);
    }

    private static EngineExpr Expr(int classNo, params EngineExpr[] children) => new(new Node(classNo), EquatableList.Of(children));

    private static readonly EngineExpr Input = Expr(1, Expr(0xb));

    private static NotificationSettings Settings(uint sweep = 0, byte control = 0, uint options = 0x100000, byte statement = 1, bool entries = false, int kind = 0) =>
        new(sweep, control, options, statement, entries, kind);

    [Fact]
    public void SweeperPlanIsUsedWhenEnabled()
    {
        var plan = Expr(2);
        var target = new Rewrite { Plan = plan };
        var result = target.Rewrite(Input, Settings(sweep: 1));
        Assert.Same(plan, result.Expression);
        Assert.Same(Input.Children[0], target.Target);
        Assert.Equal([(byte)3], target.Levels);
        Assert.Same(Input, new Rewrite().Rewrite(Input, Settings(sweep: 1)).Expression);
    }

    [Fact]
    public void DisabledSweepFallsThroughToTheRewriteTest()
    {
        var target = new Rewrite();
        target.Rewrite(Input, Settings(sweep: 1, control: 2, options: 0));
        Assert.Null(target.Target);
        Assert.Equal(0, target.Registered);
    }

    [Fact]
    public void SkipLeavesReasonUntouched()
    {
        var target = new Rewrite { Skip = true };
        Assert.Null(target.Rewrite(Input, Settings()).Reason);
        Assert.Equal(1, target.Registered);
    }

    [Theory]
    [InlineData(true, 0, 0, 0u, 0x20601)]
    [InlineData(false, 2, 0, 0u, 0x20603)]
    [InlineData(false, 1, 1, 0u, 0x20604)]
    [InlineData(false, 1, 5, 0u, 0x20604)]
    [InlineData(false, 1, 0, 200u, 0x2060f)]
    [InlineData(false, 1, 0, 199u, 0x20601)]
    public void RefusalReasons(bool entries, byte statement, int kind, uint rows, int reason)
    {
        var result = new Rewrite { Rows = rows }.Rewrite(Input, Settings(entries: entries, statement: statement, kind: kind));
        Assert.Same(Input, result.Expression);
        Assert.Equal(reason, result.Reason);
    }

    [Fact]
    public void RewrittenTreeIsReturnedUnlessItHasASparseColumnSet()
    {
        var rewritten = Expr(3);
        var accepted = new Rewrite { Rewritten = rewritten };
        Assert.Equal(new NotificationResult(rewritten, 0), accepted.Rewrite(Input, Settings()));
        Assert.Equal([(byte)1, (byte)3], accepted.Levels);
        Assert.Equal(new NotificationResult(Input, 0x20601), new Rewrite { Rewritten = rewritten, Sparse = true }.Rewrite(Input, Settings()));
    }

    [Theory]
    [InlineData(true, 0x38, 0x20000u, true)]
    [InlineData(false, 0x38, 0x20000u, false)]
    [InlineData(true, 0x25, 0x20000u, false)]
    [InlineData(true, 0x26, 0x20000u, false)]
    [InlineData(true, 0x27, 0x20000u, true)]
    [InlineData(true, 0x38, 0x10000u, false)]
    public void SparseColumnSetTest(bool baseColumn, byte type, uint flags, bool expected) =>
        Assert.Equal(expected, NotificationRewrite.IsSparseColumnSet(new NotificationColumn(baseColumn, type, flags)));
}
