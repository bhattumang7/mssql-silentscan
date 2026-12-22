using System.Globalization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private readonly HashSet<BoundExpression> _failedFolds = [];

    public BoundExpression Reduce(BoundExpression node)
    {
        ArgumentNullException.ThrowIfNull(node);
        for (var index = 0; index < node.Children.Length; index++)
        {
            if (node.Children[index] is { Operator: BoundConvert { Inserted: true } } converted)
            {
                node.Children[index] = Fold(converted);
            }
        }

        return node.Operator switch
        {
            BoundCase { Operator: DominantOperator.Choose } => node,
            BoundCase choice => Choose(node, choice),
            _ => Fold(node),
        };
    }

    private BoundExpression Choose(BoundExpression node, BoundCase choice)
    {
        for (var index = 0; index < choice.ConditionCount; index++)
        {
            var condition = node.Children[index]!;
            if (condition.Operator is not BoundConstant constant)
            {
                return IsConstantTree(condition) && !EveryBranchHasTheCaseType(node, choice, index)
                    ? throw new NotSupportedException("value of a constant CASE condition")
                    : node;
            }

            if (!constant.Value.IsNull && constant.Value.Value != 0)
            {
                return node.Children[choice.ConditionCount + index]!;
            }
        }

        return node.Children.Length > 2 * choice.ConditionCount ? node.Children[2 * choice.ConditionCount]! : node;
    }

    private static bool EveryBranchHasTheCaseType(BoundExpression node, BoundCase choice, int first) =>
        node.Children.Skip(choice.ConditionCount + first)
            .All(child => TypeInfoEquality.IsEqual(child!.Operator.Type, node.Operator.Type, false, false, true));

    private BoundExpression Fold(BoundExpression node)
    {
        var op = node.Operator;
        if (op.Type.Xvt == 0 || op.Type.Length == TypeInfo.UnlimitedLength
            || (op.Type.Ordinal is { } ordinal && ConversionTables.IsLargeObject(ordinal)))
        {
            return node;
        }

        if (op is BoundComparison comparison && ComparesToNull(node, comparison))
        {
            return Folded(op, FoldedValue.Null);
        }

        if (op is BoundLogical logical && logical.Kind != BoundLogical.NotKind)
        {
            return FoldLogical(node, logical);
        }

        if (node.Children.Length == 0 || !node.Children.All(child => child!.Operator is BoundConstant) || !FoldsWithConstantArguments(node))
        {
            return node;
        }

        BoundConstant[] arguments = [.. node.Children.Select(child => (BoundConstant)child!.Operator)];
        var value = ConstantEvaluation.Evaluate(node, arguments);
        if (value == FoldedValue.Failed)
        {
            _failedFolds.Add(node);
            return node;
        }

        return value is { } folded ? Folded(op, folded) : node;
    }

    private static bool ComparesToNull(BoundExpression node, BoundComparison comparison) =>
        comparison.Kind is OperatorTypeCallbacks.EqualKind or OperatorTypeCallbacks.NotEqualKind or BoundComparison.LessKind
            or BoundComparison.LessOrEqualKind or BoundComparison.GreaterKind or BoundComparison.GreaterOrEqualKind
        && node.Children.Any(child => child!.Operator is BoundConstant { Value.IsNull: true });

    private BoundExpression FoldLogical(BoundExpression node, BoundLogical logical)
    {
        var absorbing = logical.Kind == BoundLogical.OrKind;
        var unknown = false;
        var open = false;
        foreach (var child in node.Children)
        {
            if (child!.Operator is not BoundConstant constant)
            {
                open = true;
            }
            else if (constant.Value.IsNull)
            {
                unknown = true;
            }
            else if (constant.Value.Value != 0 == absorbing)
            {
                return child;
            }
        }

        if (open)
        {
            return node;
        }

        return Folded(node.Operator, unknown ? FoldedValue.Null : FoldedValue.Truth(!absorbing));
    }

    private bool IsConstantTree(BoundExpression node) =>
        node.Operator is BoundConstant
        || (!_failedFolds.Contains(node) && node.Children.Length > 0 && FoldsWithConstantArguments(node) && node.Children.All(child => IsConstantTree(child!)));

    private bool FoldsWithConstantArguments(BoundExpression node) => node.Operator switch
    {
        BoundIntrinsic intrinsic => BuiltinFoldGate.Folds(intrinsic.IntrinsicId, node.Children.Length, Settings.CompatibilityLevel),
        BoundAggregate or BoundUnderivedOperator or IdentifierOperator or BoundCase => false,
        _ => true,
    };

    private BoundExpression Folded(BoundOperator source, FoldedValue value)
    {
        var constant = new BoundConstant(Arena, source.Type, value.ToRuleConstant(source.Type), source.Coercibility)
        {
            TypeDerived = true,
            ProducedByFold = true,
        };
        return new BoundExpression(constant);
    }
}

public static class BuiltinFoldGate
{
    private const int FormatId = 74;

    private const int LeftTrimId = 138;

    private const int RightTrimId = 145;

    private const int TrimId = 573;

    private const int TrimFormatLevel = 160;

    private static readonly HashSet<int> Foldable =
    [
        26, 33, 36, 45, 117, 127, 133, 136, 138, 142, 145, 150, 153, 154, 163, 166, 175, 189, 190, 195, 203, 208, 219, 225, 230,
        241, 244, 249, 253, 258, 261, 262, 265, 268, 283, 286, 307, 317, 319, 320, 336, 340, 343, 349, 355, 376, 378, 380, 389, 390,
        396, 398, 401, 405, 415, 420, 423, 428, 429, 440, 483, 484, 487, 488, 489, 490, 491, 492,
    ];

    public static bool Folds(int id, int arguments, int compatibilityLevel) => id switch
    {
        FormatId => compatibilityLevel >= TrimFormatLevel,
        TrimId => compatibilityLevel >= TrimFormatLevel && arguments <= 2,
        LeftTrimId or RightTrimId => arguments == 1,
        _ => Foldable.Contains(id),
    };
}

public sealed record FoldFailure;

public readonly record struct FoldedValue(object? Content)
{
    public static FoldedValue Null => new(null);

    public static FoldedValue Failed { get; } = new(new FoldFailure());

    public static FoldedValue Truth(bool value) => new(value);

    public RuleConstant ToRuleConstant(TypeInfo type)
    {
        if (Content is null)
        {
            return new RuleConstant(true, true, 0, 0xff);
        }

        var number = Content switch
        {
            bool truth => truth ? 1 : 0,
            decimal value when value is >= int.MinValue and <= int.MaxValue && value == decimal.Truncate(value) => (int)value,
            _ => 0,
        };
        var text = Content is bool ? number.ToString(CultureInfo.InvariantCulture) : Convert.ToString(Content, CultureInfo.InvariantCulture);
        var bytes = Content is string held && type.IsCharacter ? held.Length * (type.Xvt is TdsTypeCode.NChar or TdsTypeCode.NVarChar ? 2 : 1) : 0;
        return new RuleConstant(true, false, number, 0, text, bytes);
    }
}
