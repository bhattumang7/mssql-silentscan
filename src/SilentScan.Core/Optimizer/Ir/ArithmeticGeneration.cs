namespace SilentScan.Core.Optimizer.Ir;

public interface IArithmeticBuildEnvironment : ICopyEnvironment
{
    void NegateConstant(BoundOperator constant);
}

public sealed class ArithmeticOperator : BoundOperator
{
    private const byte ConstructedState = 1;

    public ArithmeticOperator(object arena, int operation, TypeInfo type, uint lineNumber)
        : base(arena, type, ConstructedState, lineNumber) => Operation = operation;

    public override int ClassNo => ScalarClassNo.Arithmetic;

    public int Operation { get; }

    public byte SuppressByte { get; set; }

    public byte WarningByte { get; set; }

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new ArithmeticOperator(arena, Operation, Type, 0);
        copy.CopyHeaderFrom(this);
        copy.CompoundAssignmentMark = CompoundAssignmentMark;
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(derivation);
        var (first, count) = RulesFor(derivation.Settings.CompatibilityLevel);
        var derived = derivation.DeriveByRules(node, Operation, first, count, raise);
        derivation.CheckArithmeticDeterminism(this);
        return derived;
    }

    private (int First, int Count) RulesFor(int compatibilityLevel) => Operation switch
    {
        0 => (compatibilityLevel >= 110 ? 0x11a : 0x12b, 0x11),
        1 => (compatibilityLevel >= 110 ? 0xe4 : 0xf0, 0xc),
        2 => (0x13c, 0xa),
        3 => (0xd1, 0xa),
        4 => (0xb5, 8),
        5 => (0xdc, 8),
        7 => (0x3d, 5),
        8 => (0xa3, 5),
        9 => (0x158, 5),
        10 => (0x98, 6),
        13 => (0xa8, 6),
        14 => (0xae, 6),
        _ => throw new NotSupportedException($"rules of arithmetic operation {Operation}"),
    };
}

public static class ArithmeticGeneration
{
    private const int NegateOperation = 5;

    public static BoundExpression Build(
        object arena,
        int operation,
        int lineNumber,
        BoundExpression? left,
        BoundExpression? right,
        uint contextLine,
        IArithmeticBuildEnvironment environment)
    {
        if (operation == NegateOperation && left is not null && left.Operator.ClassNo == ScalarClassNo.Constant)
        {
            var negated = ExpressionCopier.Copy(left, arena, null, null, environment);
            environment.NegateConstant(negated.Operator);
            return negated;
        }

        var arithmetic = new ArithmeticOperator(arena, operation, BoundOperator.EmptyType, contextLine);
        if (lineNumber > 0)
        {
            arithmetic.LineNumber = (uint)lineNumber;
        }

        return right is null ? new BoundExpression(arithmetic, left) : new BoundExpression(arithmetic, left, right);
    }
}
