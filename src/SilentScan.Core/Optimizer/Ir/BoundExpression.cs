namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct LineNumberContext(bool HasContextObject, byte ContextByteA1, byte StatementByte20, int StatementMode, uint StatementLine)
{
    private const byte StatementFlag = 2;

    private const int TrackedMode = 2;

    private const uint LargestLine = 0x7fffffff;

    private const uint OverflowLine = 0xffffffff;

    public uint Read()
    {
        if (!HasContextObject || ContextByteA1 == 0 || (StatementByte20 & StatementFlag) == 0 || StatementMode != TrackedMode)
        {
            return 0;
        }

        return StatementLine <= LargestLine ? StatementLine : OverflowLine;
    }
}

public sealed class BoundExpression
{
    public BoundExpression(BoundOperator @operator, params BoundExpression?[] children)
    {
        Operator = @operator;
        Children = children;
    }

    public BoundOperator Operator { get; set; }

    public BoundExpression?[] Children { get; private set; }

    private BoundExpression?[]? _heldChildren;

    public void LimitChildren(int count)
    {
        _heldChildren ??= Children;
        Children = Held(count);
    }

    public void RestoreChildren(int count)
    {
        if (_heldChildren is not null)
        {
            Children = Held(count);
        }
    }

    private BoundExpression?[] Held(int count) => count >= _heldChildren!.Length ? _heldChildren : _heldChildren[..count];

    public BoundExpression Replacement
    {
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Operator = value.Operator;
            Children = value.Children;
            _heldChildren = null;
        }
    }
}

public abstract class BoundOperator
{
    private const byte IgnoredByAncestorsFlag = 0x10;

    private const byte CopiedFlag = 4;

    private const byte InitialCoercibility = 5;

    protected BoundOperator(object arena, TypeInfo type, byte state, uint lineNumber)
    {
        Arena = arena;
        Type = type;
        State = state;
        LineNumber = lineNumber;
        Coercibility = InitialCoercibility;
    }

    public static TypeInfo EmptyType => new(0, 0, 0, 0, 0, 0) { Qword8 = ulong.MaxValue };

    public abstract int ClassNo { get; }

    public virtual int IntrinsicId => 0;

    public bool TypeDerived { get; set; }

    public object Arena { get; }

    public TypeInfo Type { get; private set; }

    public byte ConstantTypeByte { get; private set; }

    public byte Coercibility { get; set; }

    public byte State { get; set; }

    public uint LineNumber { get; set; }

    public byte CompoundAssignmentMark { get; set; }

    public bool IgnoredByAncestors => (State & IgnoredByAncestorsFlag) != 0;

    public void SetType(TypeInfo type)
    {
        Type = type;
        if (ClassNo == ScalarClassNo.Constant)
        {
            ConstantTypeByte = type.Xvt;
        }
    }

    public void CopyHeaderFrom(BoundOperator source)
    {
        State = (byte)((State & ~IgnoredByAncestorsFlag) | (source.IgnoredByAncestors ? IgnoredByAncestorsFlag : 0));
        LineNumber = source.LineNumber;
        Coercibility = source.Coercibility;
        State = (byte)((State & ~CopiedFlag) | (source.State & CopiedFlag));
    }

    public abstract BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment);

    public abstract void AfterCopy(BoundExpression node);

    public virtual bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise) => true;
}
