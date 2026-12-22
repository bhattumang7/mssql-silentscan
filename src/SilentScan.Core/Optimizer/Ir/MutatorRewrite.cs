namespace SilentScan.Core.Optimizer.Ir;

public interface IAssignmentBuildEnvironment : ICopyEnvironment
{
    LineNumberContext LineContext { get; }

    BoundExpression BuildArithmetic(object arena, BoundExpression target, BoundExpression source, int arithmeticOperator, int lineNumber);

    void ReportCompoundAssignmentError(int errorNumber, string? operatorText, int lineNumber);
}

public interface IMutatorRewriteEnvironment : IAssignmentBuildEnvironment, IAssignmentTypingEnvironment;

public static class MutatorRewrite
{
    public const int PlainAssignment = 0xf;

    public const int CompoundAssignmentOfDefaultError = 10708;

    private const int DefaultValueClassNo = 0x83;

    private const byte CompoundMark = 1;

    private const ushort AssignedVariableBit = 1;

    private const byte LargeObjectClearedState = 1;

    private static readonly string?[] CompoundOperatorTexts = ["+=", "-=", "*=", "/=", "%=", null, null, "&=", "|=", "^="];

    public static BoundExpression Rewrite(BoundExpression expression, IMutatorRewriteEnvironment environment)
    {
        var mutator = (UdtMultiUpdateOperator)expression.Operator;
        if (IsLargeObject(mutator.Type))
        {
            mutator.State = (byte)(mutator.State & ~LargeObjectClearedState);
            return expression;
        }

        var assignment = ToAssignment(mutator, expression, environment);
        ((AssignOperator)assignment.Operator).ResolveType(assignment, environment, true);
        return assignment;
    }

    public static BoundExpression ToAssignment(BoundOperator mutator, BoundExpression expression, IAssignmentBuildEnvironment environment)
    {
        var column = expression.Children[0]!;
        var target = ExpressionCopier.Copy(column, mutator.Arena, null, null, environment);
        if (((IdentifierOperator)column.Operator).Value is FixedColumnValueReference fixedColumn)
        {
            fixedColumn.ObjectName = null;
            fixedColumn.ObjectNameDropped = 1;
        }

        return Build(mutator.Arena, target, expression, false, 0, PlainAssignment, environment)!;
    }

    public static BoundExpression? Build(
        object arena,
        BoundExpression target,
        BoundExpression source,
        bool marker,
        int lineNumber,
        int arithmeticOperator,
        IAssignmentBuildEnvironment environment)
    {
        var assign = new AssignOperator(arena, BoundOperator.EmptyType, 1, environment.LineContext.Read());
        if (lineNumber > 0)
        {
            assign.LineNumber = (uint)lineNumber;
        }

        if (marker)
        {
            assign.Marker = 1;
        }

        if (((IdentifierOperator)target.Operator).Value is VariableValueReference variable)
        {
            variable.VariableBits |= AssignedVariableBit;
        }

        var value = source;
        if (arithmeticOperator != PlainAssignment)
        {
            if (source.Operator.ClassNo == DefaultValueClassNo)
            {
                var text = (uint)arithmeticOperator < (uint)CompoundOperatorTexts.Length ? CompoundOperatorTexts[arithmeticOperator] : null;
                environment.ReportCompoundAssignmentError(CompoundAssignmentOfDefaultError, text, lineNumber);
                return null;
            }

            var operand = ExpressionCopier.Copy(target, arena, null, null, environment);
            value = environment.BuildArithmetic(arena, operand, source, arithmeticOperator, lineNumber);
            value.Operator.CompoundAssignmentMark = CompoundMark;
        }

        return new BoundExpression(assign, target, value);
    }

    private static bool IsLargeObject(TypeInfo type)
    {
        if (type.Length != TypeInfo.UnlimitedLength && type.Ordinal is null)
        {
            throw new ArgumentOutOfRangeException(nameof(type));
        }

        return CastCheck.IsLargeObject(type);
    }
}
