namespace SilentScan.Core.Optimizer.Ir;

public sealed class IdentifierOperator : BoundOperator
{
    private const byte ConstructedState = 1;

    private const byte SetIdentifierBit = 2;

    private const byte ClearedIdentifierBit = 4;

    private const byte CarriedMapFlag = 8;

    public IdentifierOperator(object arena, TypeInfo type, uint lineNumber, ValueReference value)
        : base(arena, type, ConstructedState, lineNumber) => Value = value;

    public override int ClassNo => ScalarClassNo.Identifier;

    public ValueReference Value { get; set; }

    public object? DatabaseName { get; set; }

    public byte IdentifierFlags { get; set; } = SetIdentifierBit;

    public void RemapValue(Func<ValueReference, ValueReference> remap)
    {
        ArgumentNullException.ThrowIfNull(remap);
        Value = remap(Value);
    }

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var value = CopyValue(arena, map, environment);
        var copy = new IdentifierOperator(arena, Type, 0, value)
        {
            IdentifierFlags = SetIdentifierBit,
        };
        copy.CopyHeaderFrom(this);
        copy.DatabaseName = DatabaseName;
        if (map is not null && (map.Flags & CarriedMapFlag) != 0)
        {
            const byte carried = SetIdentifierBit | ClearedIdentifierBit;
            copy.IdentifierFlags = (byte)((copy.IdentifierFlags & ~carried) | (IdentifierFlags & carried));
        }

        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    private ValueReference CopyValue(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        if (Value.Kind == ValueReferenceKind.FixedColumn)
        {
            return ((FixedColumnValueReference)Value).Copy();
        }

        if (Value.Kind == ValueReferenceKind.MultiPartColumn)
        {
            return ((MultiPartValueReference)Value).Copy(environment);
        }

        if (map is null)
        {
            if (ReferenceEquals(arena, Arena))
            {
                return Value;
            }

            return Value.Kind == ValueReferenceKind.RemoteTableColumn
                ? ((RemoteTableValueReference)Value).Copy(environment)
                : ((VariableValueReference)Value).Copy();
        }

        if (Value.Kind == ValueReferenceKind.Variable)
        {
            if (ReferenceEquals(arena, Arena))
            {
                return Value;
            }

            var renumbered = ((VariableValueReference)Value).Copy();
            renumbered.Number = map.NextReferenceNumber();
            return renumbered;
        }

        map.RequireUnrestrictedContext(environment);
        return map.MapReference(Value)!;
    }
}

public interface IAssignmentTypingEnvironment : IImplicitCastEnvironment, IEngineErrorSink
{
    int QueryClassNo { get; }

    BoundExpression BuildConversion(BoundExpression source, CastInsertion plan);
}

public sealed class AssignOperator : BoundOperator
{
    private const int InsertQueryClassNo = 0xfb;

    private const int UpdateQueryClassNo = 0xf8;

    private const byte TypedFlag = 4;

    private const byte NotNullFlag = 1;

    private const byte UnknownTypeCode = 0;

    public AssignOperator(object arena, TypeInfo type, byte state, uint lineNumber)
        : base(arena, type, state, lineNumber)
    {
    }

    public override int ClassNo => ScalarClassNo.Assign;

    public byte Marker { get; set; }

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new AssignOperator(arena, Type, (byte)(State & 1), 0);
        copy.CopyHeaderFrom(this);
        copy.Marker = Marker;
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }

    public bool ResolveType(BoundExpression expression, IAssignmentTypingEnvironment environment, bool raise)
    {
        var target = expression.Children[0]!.Operator;
        var source = expression.Children[1]!;
        var sourceOperator = source.Operator;
        SetType(target.Type);
        Coercibility = target.Coercibility;
        if (ChildTypeScan.HasUnknownTypeCode(expression.Children.Length, index => expression.Children[index]!.Operator.Type.Xvt, 0))
        {
            SetType(TypeInfoConstruction.Init(UnknownTypeCode));
            return true;
        }

        State |= TypedFlag;
        var exact = environment.QueryClassNo is InsertQueryClassNo or UpdateQueryClassNo;
        var flags = (byte)((target.Type.Flags & ~NotNullFlag) | (sourceOperator.Type.Flags & NotNullFlag));
        var castTarget = new CastTarget(target.Type with { Flags = flags }, 0, target.Coercibility, 0);
        var plan = ImplicitCastInsertion.Plan(sourceOperator.Type, sourceOperator.Coercibility, castTarget, raise, exact, false, environment);
        if (plan.ErrorNumber != 0)
        {
            environment.Report(new EngineError(plan.ErrorNumber));
        }

        if (plan.Outcome == CastOutcome.Refused)
        {
            return false;
        }

        if (plan.Outcome == CastOutcome.Unchanged)
        {
            if (plan.ErrorNumber == 0)
            {
                sourceOperator.Coercibility = plan.Coercibility;
            }

            expression.Children[1] = source;
            return true;
        }

        expression.Children[1] = environment.BuildConversion(source, plan);
        return true;
    }
}

public sealed class UdtMultiUpdateOperator : BoundOperator
{
    private const byte CopiedStateBit = 1;

    public UdtMultiUpdateOperator(object arena, TypeInfo type, uint lineNumber, bool option)
        : base(arena, type, 1, lineNumber) => Option = option;

    public override int ClassNo => ScalarClassNo.MultiAssign;

    public bool Option { get; }

    public object? Reference40 { get; set; }

    public object? Reference48 { get; set; }

    public byte[] Payload { get; set; } = [];

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment)
    {
        var copy = new UdtMultiUpdateOperator(arena, EmptyType, 0, Option);
        copy.CopyHeaderFrom(this);
        copy.SetType(Type);
        copy.Reference40 = Reference40;
        copy.Reference48 = Reference48;
        copy.State = (byte)((copy.State & ~CopiedStateBit) | (State & CopiedStateBit));
        copy.Payload = [.. Payload];
        return copy;
    }

    public override void AfterCopy(BoundExpression node)
    {
    }
}
