namespace SilentScan.Core.Optimizer.Ir;

public interface IArithmeticBuildEnvironment : ICopyEnvironment
{
    void NegateConstant(BoundOperator constant);
}

public sealed class ArithmeticOperator : BoundOperator
{
    public const int ArithmeticClassNo = 0x57;

    private const byte ConstructedState = 1;

    public ArithmeticOperator(object arena, int operation, TypeInfo type, uint lineNumber)
        : base(arena, type, ConstructedState, lineNumber) => Operation = operation;

    public override int ClassNo => ArithmeticClassNo;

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
