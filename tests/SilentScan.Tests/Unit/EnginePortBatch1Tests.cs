using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class EnginePortBatch1Tests
{
    [Theory]
    [InlineData(-1, "Unknown operator")]
    [InlineData(0, "add")]
    [InlineData(1, "subtract")]
    [InlineData(2, "multiply")]
    [InlineData(3, "divide")]
    [InlineData(4, "modulo")]
    [InlineData(5, "minus")]
    [InlineData(6, "Unknown operator")]
    [InlineData(7, "'&'")]
    [InlineData(8, "'|'")]
    [InlineData(9, "'^'")]
    [InlineData(10, "'~'")]
    [InlineData(11, "Unknown operator")]
    [InlineData(12, "Unknown operator")]
    [InlineData(13, "concat")]
    [InlineData(14, "concat")]
    [InlineData(15, "Unknown operator")]
    [InlineData(int.MinValue, "Unknown operator")]
    [InlineData(int.MaxValue, "Unknown operator")]
    public void ArithmeticOperatorNames_follow_the_engine_table(int kind, string expected) =>
        Assert.Equal(expected, ArithmeticOperatorNames.NameOf(kind));

    private static ScaConst Const(byte tag) => new(1, new SqlType(SqlTypeCategory.Int), false) { VariantTag = tag };

    private static EngineExpr Node(ScalarOp op) => new(op, EquatableList<EngineExpr>.Empty);

    private static EngineExpr Like(ScalarOp column, byte lowerTag, byte upperTag, int count = 6, ScalarOp? replaced = null, int replacedAt = -1)
    {
        var ops = new ScalarOp[] { column, Const(0), Const(0), Const(lowerTag), Const(upperTag), Const(0) };
        if (replaced is not null)
        {
            ops[replacedAt] = replaced;
        }

        var children = ops.Take(count).Select(Node).ToArray();
        return new EngineExpr(new ScaParam("like", null), new EquatableList<EngineExpr>(children));
    }

    private static readonly ScaColRef Identifier = new(new ColRefId(1));

    public static TheoryData<EngineExpr, bool> LikeCases() => new()
    {
        { Like(Identifier, 0, 0), true },
        { Like(Identifier, 1, 2), true },
        { Like(Identifier, 3, 0), false },
        { Like(Identifier, 0, 3), false },
        { Like(Identifier, 3, 3), false },
        { Like(Identifier, 0, 0, count: 5), false },
        { Like(Identifier, 0, 0, count: 4), false },
        { Like(new ScaParam("c", null), 0, 0), false },
        { Like(Identifier, 0, 0, replaced: new ScaParam("p", null), replacedAt: 1), false },
        { Like(Identifier, 0, 0, replaced: new ScaParam("p", null), replacedAt: 2), false },
        { Like(Identifier, 0, 0, replaced: new ScaParam("p", null), replacedAt: 3), false },
        { Like(Identifier, 0, 0, replaced: new ScaParam("p", null), replacedAt: 4), false },
        { Like(Identifier, 0, 0, replaced: new ScaParam("p", null), replacedAt: 5), false },
        { Like(Identifier, 0, 0, replaced: Identifier, replacedAt: 5), false },
    };

    [Theory]
    [MemberData(nameof(LikeCases))]
    public void LikeRangeShape_follows_the_engine_shape_test(EngineExpr expr, bool expected) =>
        Assert.Equal(expected, LikeRangeShape.HasRange(expr));

    private sealed class RecordingBinder : ScalarTreeBinder
    {
        public bool? FlagDuringCall { get; private set; }

        public bool? ArgumentSeen { get; private set; }

        public override EngineExpr? BindScalarTree(EngineExpr expr, BindEnvironment environment, uint flags, bool negated)
        {
            FlagDuringCall = environment.ScalarContextFlag;
            ArgumentSeen = negated;
            return expr;
        }
    }

    [Theory]
    [InlineData(0, false, true, false)]
    [InlineData(0, true, true, false)]
    [InlineData(2, false, true, false)]
    [InlineData(2, true, true, false)]
    [InlineData(7, false, false, false)]
    [InlineData(7, true, false, false)]
    [InlineData(1, false, false, true)]
    [InlineData(1, true, false, true)]
    [InlineData(3, false, false, true)]
    [InlineData(4, false, false, true)]
    [InlineData(5, false, false, true)]
    [InlineData(5, true, true, true)]
    [InlineData(6, true, false, true)]
    [InlineData(8, true, false, true)]
    [InlineData(-1, true, false, true)]
    public void LogicalChildBinding_sets_and_restores_the_flag(int kind, bool oldFlag, bool flagDuring, bool argumentFlipped)
    {
        var environment = new BindEnvironment { ScalarContextFlag = oldFlag };
        var binder = new RecordingBinder();
        var expr = Node(Identifier);
        foreach (var negated in new[] { false, true })
        {
            var result = LogicalChildBinding.BindChildScalarTree(kind, expr, environment, 0, negated, binder);
            Assert.Same(expr, result);
            Assert.Equal(flagDuring, binder.FlagDuringCall);
            Assert.Equal(argumentFlipped ? !negated : negated, binder.ArgumentSeen);
            Assert.Equal(oldFlag, environment.ScalarContextFlag);
        }
    }
}
