using System.Globalization;

namespace SilentScan.Core.Optimizer.Ir;

public sealed record FoldInput(ColRefSet OutputColumns, ColRefSet NotNullColumns);

public sealed record FoldInputs(IReadOnlyList<FoldInput>? Relational, FoldInput? OnlyInput)
{
    public static FoldInputs None { get; } = new(null, null);

    public bool IsNotNull(ColRefId column)
    {
        var input = Relational is not null
            ? Relational.FirstOrDefault(candidate => candidate.OutputColumns.Contains(column)) ?? (Relational.Count > 0 ? Relational[^1] : null)
            : OnlyInput is not null && OnlyInput.OutputColumns.Contains(column) ? OnlyInput : null;
        return input is not null && input.NotNullColumns.Contains(column);
    }
}

public sealed record ComparisonFoldContext
{
    public bool RecompileBit { get; init; }

    public int CompatibilityLevel { get; init; }

    public byte Byte60 { get; init; }

    public byte Byte61 { get; init; }

    public byte Byte64 { get; init; }

    public byte ByteAd { get; init; }

    public bool Word400Set { get; init; }

    public bool HasColumnList { get; init; }

    public int DatabaseLevel { get; init; }

    public byte DatabaseByteC { get; init; }

    public uint DatabaseWord10 { get; init; }
}

public interface IComparisonFoldEnvironment
{
    ComparisonFoldContext Context { get; }

    ColRefId ColumnOf(IdentifierOperator identifier);

    bool NeedsConversion(TypeInfo source, TypeInfo target, bool ansiPadding);

    bool IsSafeConversion(TypeInfo source, TypeInfo target);

    bool ConvertsWithoutPrecisionLoss(BoundConstant constant, TypeInfo target);

    BoundConstant ConvertConstant(BoundConstant constant, TypeInfo target);

    bool IsNullable(BoundExpression expression, ColRefSet notNullColumns);

    bool IsListedColumn(ValueReference reference);

    BoundExpression FoldScalar(BoundExpression expression);
}

public static class ComparisonFold
{
    private const int IsNullIntrinsic = 0x24;

    private const int ImmediateIfClassNo = 0x65;

    private const byte ListedColumnKind = 0x30;

    private const byte ConversionByte64Bit = 8;

    private const byte FirstGateByte60Bit = 0x40;

    private const byte FirstGateByte61Bit = 8;

    private const byte ColumnListByteBit = 8;

    private const byte DatabaseByteBit = 1;

    private const uint DatabaseWordBit = 0x4000000;

    private const int ConversionCompatibilityLevel = 160;

    private const int FirstGateLevel = 0x60;

    private const int SecondGateLevel = 0x9a;

    private const byte ConstantCoercibility = 5;

    private readonly record struct Operand(ColRefId? Column, BoundConstant? Constant, bool MayBeNull);

    public static BoundExpression Fold(BoundExpression expression, FoldInputs inputs, IComparisonFoldEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(environment);
        var comparison = expression.Operator as BoundComparison
            ?? throw new ArgumentException("The expression is not a comparison.", nameof(expression));
        var context = environment.Context;
        var nullSafe = ComparisonTraits.IsNullSafe(comparison.Kind);
        if (context.RecompileBit && expression.Children.Length == 2 && Classify(expression, inputs, environment) is { } operands)
        {
            if (FoldKnownNullability(comparison, operands, nullSafe) is { } truth)
            {
                return Truth(comparison, truth);
            }

            if ((context.CompatibilityLevel >= ConversionCompatibilityLevel || (context.Byte64 & ConversionByte64Bit) != 0)
                && ConvertConstantSide(expression, comparison, operands, environment) is { } converted)
            {
                return converted;
            }
        }

        if (expression.Children.Length == 2 && nullSafe && NullFoldAllowed(context) && FoldNullTest(expression, comparison, inputs, environment) is { } tested)
        {
            return tested;
        }

        if (FoldListedColumn(expression, comparison, context, environment) is { } listed)
        {
            return listed;
        }

        return environment.FoldScalar(expression);
    }

    private static Operand[]? Classify(BoundExpression expression, FoldInputs inputs, IComparisonFoldEnvironment environment)
    {
        var operands = new Operand[2];
        for (var index = 0; index < operands.Length; index++)
        {
            switch (expression.Children[index]!.Operator)
            {
                case BoundConstant constant:
                    operands[index] = new Operand(null, constant, constant.Value.IsNull);
                    break;
                case IdentifierOperator identifier:
                    var column = environment.ColumnOf(identifier);
                    operands[index] = new Operand(column, null, !inputs.IsNotNull(column));
                    break;
                default:
                    return null;
            }
        }

        return operands;
    }

    private static bool? FoldKnownNullability(BoundComparison comparison, Operand[] operands, bool nullSafe)
    {
        if (nullSafe)
        {
            for (var index = 0; index < operands.Length; index++)
            {
                if (operands[index] is { Constant: not null, MayBeNull: true } && !operands[1 - index].MayBeNull)
                {
                    return comparison.Kind == OperatorTypeCallbacks.IsNotKind;
                }
            }
        }

        if (operands[0].Column is not { } column || operands[1].Column != column || (!nullSafe && operands[0].MayBeNull))
        {
            return null;
        }

        return comparison.Kind switch
        {
            BoundComparison.LessKind or BoundComparison.GreaterKind or OperatorTypeCallbacks.NotEqualKind or OperatorTypeCallbacks.IsNotKind => false,
            OperatorTypeCallbacks.EqualKind or BoundComparison.LessOrEqualKind or BoundComparison.GreaterOrEqualKind
                or OperatorTypeCallbacks.IsKind or ComparisonTraits.BinaryIsKind => true,
            _ => null,
        };
    }

    private static BoundExpression? ConvertConstantSide(
        BoundExpression expression,
        BoundComparison comparison,
        Operand[] operands,
        IComparisonFoldEnvironment environment)
    {
        int constantIndex;
        if (operands[0].Column is not null && operands[1].Constant is not null)
        {
            constantIndex = 1;
        }
        else if (operands[1].Column is not null && operands[0].Constant is not null)
        {
            constantIndex = 0;
        }
        else
        {
            return null;
        }

        var constant = operands[constantIndex].Constant!;
        var target = expression.Children[1 - constantIndex]!.Operator.Type;
        if (!environment.NeedsConversion(constant.Type, target, true)
            || environment.IsSafeConversion(constant.Type, target)
            || !environment.ConvertsWithoutPrecisionLoss(constant, target))
        {
            return null;
        }

        var children = new BoundExpression?[] { expression.Children[0], expression.Children[1] };
        children[constantIndex] = new BoundExpression(environment.ConvertConstant(constant, target));
        return new BoundExpression(comparison, children);
    }

    private static bool NullFoldAllowed(ComparisonFoldContext context)
    {
        var databaseBit = (context.DatabaseByteC & DatabaseByteBit) != 0;
        if ((context.Byte60 & FirstGateByte60Bit) != 0 || (context.Byte61 & FirstGateByte61Bit) != 0)
        {
            return context.DatabaseLevel > FirstGateLevel && databaseBit;
        }

        return context.Word400Set
            && context.DatabaseLevel > SecondGateLevel
            && (context.DatabaseWord10 & DatabaseWordBit) != 0
            && databaseBit;
    }

    private static BoundExpression? FoldNullTest(
        BoundExpression expression,
        BoundComparison comparison,
        FoldInputs inputs,
        IComparisonFoldEnvironment environment)
    {
        for (var index = 0; index < 2; index++)
        {
            if (expression.Children[index]!.Operator is not BoundConstant { Value.IsNull: true })
            {
                continue;
            }

            var other = expression.Children[1 - index]!;
            var qualifies = other.Operator.ClassNo is ImmediateIfClassNo or ScalarClassNo.Identifier
                || (other.Operator.ClassNo == ScalarClassNo.Intrinsic && other.Operator.IntrinsicId == IsNullIntrinsic);
            if (!qualifies)
            {
                return null;
            }

            var referenced = new List<ColRefId>();
            CollectColumns(expression, environment, referenced);
            var notNull = ColRefSet.From(referenced.Where(inputs.IsNotNull));
            return environment.IsNullable(other, notNull) ? null : Truth(comparison, comparison.Kind == OperatorTypeCallbacks.IsNotKind);
        }

        return null;
    }

    private static void CollectColumns(BoundExpression node, IComparisonFoldEnvironment environment, List<ColRefId> columns)
    {
        if (node.Operator is IdentifierOperator identifier)
        {
            columns.Add(environment.ColumnOf(identifier));
        }

        foreach (var child in node.Children)
        {
            if (child is not null)
            {
                CollectColumns(child, environment, columns);
            }
        }
    }

    private static BoundExpression? FoldListedColumn(
        BoundExpression expression,
        BoundComparison comparison,
        ComparisonFoldContext context,
        IComparisonFoldEnvironment environment)
    {
        if ((context.ByteAd & ColumnListByteBit) == 0
            || !context.HasColumnList
            || expression.Children.Length != 2
            || comparison.Kind is not (OperatorTypeCallbacks.IsKind or OperatorTypeCallbacks.IsNotKind))
        {
            return null;
        }

        var sawNull = false;
        var sawListed = false;
        foreach (var child in expression.Children)
        {
            if (child!.Operator is IdentifierOperator { Value: { Kind: ListedColumnKind } reference })
            {
                sawListed |= environment.IsListedColumn(reference);
            }
            else if (child.Operator is BoundConstant { Value.IsNull: true })
            {
                sawNull = true;
            }
        }

        return sawNull && sawListed ? Truth(comparison, comparison.Kind == OperatorTypeCallbacks.IsNotKind) : null;
    }

    private static BoundExpression Truth(BoundComparison source, bool truth)
    {
        var number = truth ? 1 : 0;
        var value = new RuleConstant(true, false, number, 0, number.ToString(CultureInfo.InvariantCulture), 0);
        var type = TypeInfoConstruction.Create(TdsTypeCode.Bit, false);
        return new BoundExpression(new BoundConstant(source.Arena, type, value, ConstantCoercibility) { TypeDerived = true });
    }
}
