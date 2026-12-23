using System.Globalization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class BoundConstant : ConstantOperator
{
    private const byte NotNullBit = 1;

    private const byte NullTag = 0xff;

    private const byte ExplicitLabel = 4;

    private const byte CharacterLabel = 1;

    public BoundConstant(object arena, TypeInfo type, RuleConstant value, byte coercibility)
        : base(arena, value.IsNull ? type with { Flags = (byte)(type.Flags & ~NotNullBit) } : type, 0)
    {
        Value = value;
        Coercibility = coercibility;
    }

    public static BoundConstant NullOf(object arena, TypeInfo type) =>
        new(arena, type, new RuleConstant(true, true, 0, NullTag), 0);

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(derivation);
        derivation.CheckConstantDeterminism(this);
        if (Coercibility != ExplicitLabel)
        {
            if (TypeInfoConstruction.IsCharacterOrEncryptedCharacter(Type))
            {
                SetType(Type with { CollationWord = derivation.DefaultCollationWord });
                Coercibility = CharacterLabel;
            }
            else
            {
                Coercibility = 0;
            }
        }

        TypeDerived = true;
        return true;
    }

    public RuleConstant Value { get; private set; }

    private const uint SmallestIntMagnitude = 0x80000000;

    private const long LargestMoneyNegation = long.MinValue;

    public void Negate()
    {
        switch (Type.Xvt)
        {
            case TdsTypeCode.SqlInt when Value.Value == int.MinValue:
                SetType(TypeInfoConstruction.CreateWithPrecision(TdsTypeCode.Numeric, false, 10, 0));
                Value = Value with { Value = 0, Text = SmallestIntMagnitude.ToString(CultureInfo.InvariantCulture) };
                break;
            case TdsTypeCode.SqlInt:
                Value = Value with { Value = -Value.Value, Text = Negated(Value.Text) };
                break;
            case TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric when Negated(Value.Text) == int.MinValue.ToString(CultureInfo.InvariantCulture):
                SetType(TypeInfoConstruction.Create(TdsTypeCode.SqlInt, false));
                Value = Value with { Value = int.MinValue, Text = Negated(Value.Text) };
                break;
            case TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric or TdsTypeCode.SqlFloat:
                Value = Value with { Text = Negated(Value.Text) };
                break;
            case TdsTypeCode.Money:
                if (Value.Text == LargestMoneyNegation.ToString(CultureInfo.InvariantCulture))
                {
                    throw new NotSupportedException("negation of the smallest money value");
                }

                Value = Value with { Text = Negated(Value.Text) };
                break;
            default:
                throw new NotSupportedException($"negation of a constant of type code {Type.Xvt}");
        }
    }

    private static string? Negated(string? text) =>
        text is null ? null : text.StartsWith('-') ? text[1..] : "-" + text;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundConstant(arena, Type, Value, Coercibility);
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }
}

public sealed class BoundConvert : ConvertOperator
{
    public BoundConvert(object arena, TypeInfo target, uint flags, int style, uint lineNumber)
        : base(arena, target, flags, style, lineNumber)
    {
    }

    public bool Inserted { get; init; }

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundConvert(arena, Type, 0, Style, LineNumber) { Inserted = Inserted };
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(derivation);
        if (Inserted)
        {
            return true;
        }

        var source = node.Children[0]!.Operator.Type.Xvt;
        var writtenStyle = Style;
        var derived = derivation.DeriveExplicitConversion(node, raise);
        derivation.CheckConversionDeterminism(source, Type.Xvt, writtenStyle);
        return derived;
    }
}

public sealed class BoundComparison(object arena, int kind) : BoundOperator(arena, ComparisonTraits.ResultType(kind), 1, 0)
{
    public const int LessKind = 1;

    public const int LessOrEqualKind = 3;

    public const int GreaterKind = 4;

    public const int GreaterOrEqualKind = 6;

    private const int OrderingFirstRule = 0x44;

    private const int OrderingRuleCount = 0x1c;

    private const int EqualityFirstRule = 0x253;

    private const int EqualityRuleCount = 0x1f;

    public override int ClassNo => ScalarClassNo.Comparison;

    public int Kind { get; private set; } = kind;

    public void Negate() => Kind = Kind switch
    {
        LessKind => GreaterOrEqualKind,
        OperatorTypeCallbacks.EqualKind => OperatorTypeCallbacks.NotEqualKind,
        LessOrEqualKind => GreaterKind,
        GreaterKind => LessOrEqualKind,
        OperatorTypeCallbacks.NotEqualKind => OperatorTypeCallbacks.EqualKind,
        GreaterOrEqualKind => LessKind,
        OperatorTypeCallbacks.IsKind => OperatorTypeCallbacks.IsNotKind,
        OperatorTypeCallbacks.IsNotKind => OperatorTypeCallbacks.IsKind,
        _ => throw new NotSupportedException($"negation of comparison {Kind}"),
    };

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundComparison(arena, Kind);
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(derivation);
        var ordering = Kind is LessKind or LessOrEqualKind or GreaterKind or GreaterOrEqualKind;
        var rules = ordering ? (First: OrderingFirstRule, Count: OrderingRuleCount) : (First: EqualityFirstRule, Count: EqualityRuleCount);
        return derivation.DeriveByRules(node, Kind, rules.First, rules.Count, raise);
    }
}

public sealed class BoundLogical(object arena, int kind) : BoundOperator(arena, EmptyType, 1, 0)
{
    public const int AndKind = 0;

    public const int OrKind = 2;

    public const int NotKind = 5;

    public override int ClassNo => ScalarClassNo.Logical;

    public int Kind { get; private set; } = kind;

    public void Negate() => Kind = Kind switch
    {
        AndKind => OrKind,
        OrKind => AndKind,
        _ => Kind,
    };

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundLogical(arena, Kind);
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        var nullable = node.Children.Any(child => child is not null && (child.Operator.Type.Flags & 1) == 0);
        SetType(TypeInfoConstruction.Create(TdsTypeCode.Bit, nullable));
        TypeDerived = true;
        return true;
    }
}

public sealed class BoundIntrinsic(object arena, BuiltinRuleEntry entry) : BoundOperator(arena, EmptyType, 1, 0)
{
    public override int ClassNo => ScalarClassNo.Intrinsic;

    public BuiltinRuleEntry Entry { get; } = entry;

    public bool Deterministic { get; set; } = !BuiltinProperties.IsNondeterministic(entry.Id);

    public override int IntrinsicId => Entry.Id;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundIntrinsic(arena, Entry) { Deterministic = Deterministic };
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(derivation);
        derivation.CheckIntrinsicDeterminism(node, this);
        return derivation.DeriveIntrinsic(node, Entry, raise);
    }
}

public sealed class BoundCase(object arena, DominantOperator current, int conditionCount) : BoundOperator(arena, EmptyType, 1, 0)
{
    public override int ClassNo => ScalarClassNo.Case;

    public DominantOperator Operator { get; } = current;

    public int ConditionCount { get; } = conditionCount;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundCase(arena, Operator, ConditionCount);
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(derivation);
        return derivation.DeriveCase(node, raise);
    }
}

public sealed class BoundUnderivedOperator(object arena, int classNo, string missing) : BoundOperator(arena, EmptyType, 1, 0)
{
    public override int ClassNo { get; } = classNo;

    public string Missing { get; } = missing;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundUnderivedOperator(arena, ClassNo, Missing);
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise) =>
        throw new NotSupportedException(Missing);
}

public sealed class BoundCollate(object arena, string collationName) : BoundOperator(arena, EmptyType, 1, 0)
{
    public override int ClassNo => ScalarOp.UnknownClassNo;

    public string CollationName { get; } = collationName;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundCollate(arena, CollationName);
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(derivation);
        return derivation.DeriveCollate(node, this, raise);
    }
}
