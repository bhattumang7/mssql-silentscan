namespace SilentScan.Core.Optimizer.Ir;

public sealed class BoundConstant : ConstantOperator
{
    public BoundConstant(object arena, TypeInfo type, RuleConstant value, byte coercibility)
        : base(arena, type, 0)
    {
        Value = value;
        Coercibility = coercibility;
    }

    public RuleConstant Value { get; }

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
        if (!Inserted)
        {
            derivation.DeriveExplicitConversion(node);
        }

        return true;
    }
}

public sealed class BoundComparison(object arena, int kind) : BoundOperator(arena, EmptyType, 1, 0)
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

    public int Kind { get; } = kind;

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

    public const int OrKind = 1;

    public const int NotKind = 2;

    public override int ClassNo => ScalarClassNo.Logical;

    public int Kind { get; } = kind;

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

    public override int IntrinsicId => Entry.Id;

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new BoundIntrinsic(arena, Entry);
        copy.CopyHeaderFrom(this);
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
    {
        ArgumentNullException.ThrowIfNull(derivation);
        return derivation.DeriveIntrinsic(node, Entry, raise);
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
    private const byte ExplicitCoercibility = 4;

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
        ArgumentNullException.ThrowIfNull(node);
        var child = node.Children[0]!.Operator.Type;
        if (!CollationWords.TryGet(CollationName, out var word))
        {
            throw new NotSupportedException($"collation word of {CollationName}");
        }

        if (!TypeInfoConstruction.IsCharacterOrEncryptedCharacter(child))
        {
            throw new NotSupportedException("COLLATE on a non-character operand");
        }

        SetType(child with { CollationWord = word });
        Coercibility = ExplicitCoercibility;
        TypeDerived = true;
        return true;
    }
}
