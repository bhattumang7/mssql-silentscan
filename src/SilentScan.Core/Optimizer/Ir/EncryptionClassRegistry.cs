namespace SilentScan.Core.Optimizer.Ir;

public abstract class EncryptionClassRegistry<TExpr, TReference>
    where TExpr : class
    where TReference : class
{
    public const int StaleEncryptionMetadata = 33276;

    public const int AssignmentFailed = 33277;

    public const int AssignmentFailedWithoutRichQueries = 33299;

    public const int UnificationFailed = 33278;

    public const int StackExhausted = 440;

    private const long RequiredStackBytes = 0x34e20;

    private const byte ComputedColumnReference = 0x01;

    private const byte ComputedValueReference = 0x22;

    private static readonly EncryptionMetadata FailedMeet = new(-1, 0, 0, 0, 0, 0, 0, 0);

    private readonly Dictionary<TExpr, EncryptionMetadata> _descriptors = new(ReferenceEqualityComparer.Instance);

    public abstract bool SecureEnclaveRulesEnabled { get; }

    public abstract bool RichQueriesEnabled { get; }

    public EncryptionMetadata DescriptorOf(TExpr representative) => _descriptors[representative];

    protected abstract bool IsInClass(TExpr expression);

    protected abstract void CreateClass(TExpr expression);

    protected abstract TExpr Representative(TExpr expression);

    protected abstract TExpr Union(TExpr first, TExpr second);

    protected abstract IReadOnlyList<TExpr?> Children(TExpr expression);

    protected abstract void DeduceOperator(TExpr expression);

    protected abstract byte ReferenceKind(TReference reference);

    protected abstract TExpr DefinitionOf(TReference reference);

    protected abstract TExpr NewReferenceExpression(TReference reference);

    protected abstract long AvailableStackBytes { get; }

    protected abstract void Raise(int errorNumber);

    public void DeduceChildren(TExpr expression)
    {
        var children = Children(expression);
        for (var index = 0; index < children.Count; index++)
        {
            if (children[index] is { } child)
            {
                DeduceExpression(child);
            }
        }
    }

    public void DeduceExpression(TExpr expression)
    {
        if (AvailableStackBytes < RequiredStackBytes)
        {
            Raise(StackExhausted);
        }

        DeduceOperator(expression);
    }

    public void DeduceIdentifier(TExpr expression, TypeInfo type, TReference reference)
    {
        DeduceChildren(expression);
        Register(expression, EncryptionSupport.IsSupported(type) ? EncryptionMetadata.FromType(type) : EncryptionMetadata.Plaintext);
        if (ReferenceKind(reference) is ComputedColumnReference or ComputedValueReference)
        {
            var referenced = RegisterReference(reference, EncryptionMetadata.Randomized);
            Unify(expression, referenced);
        }
    }

    public TExpr RegisterReference(TReference reference, EncryptionMetadata descriptor)
    {
        var kind = ReferenceKind(reference);
        TExpr target;
        if (kind is ComputedColumnReference or ComputedValueReference)
        {
            target = DefinitionOf(reference);
            if (kind == ComputedColumnReference)
            {
                target = Children(target)[0]!;
            }

            if (!IsInClass(target))
            {
                DeduceExpression(target);
            }
        }
        else
        {
            target = NewReferenceExpression(reference);
        }

        return Register(target, descriptor);
    }

    public TExpr Register(TExpr expression, EncryptionMetadata descriptor)
    {
        if (!IsInClass(expression))
        {
            CreateClass(expression);
            _descriptors[expression] = descriptor;
            return expression;
        }

        var representative = Representative(expression);
        var meet = EncryptionMeet.Of(_descriptors[representative], descriptor, SecureEnclaveRulesEnabled && RichQueriesEnabled);
        if (!meet.Succeeded)
        {
            RaiseAssignFailed(meet.Code);
        }

        _descriptors[representative] = meet.Succeeded ? meet.Result : FailedMeet;
        return representative;
    }

    public TExpr Unify(TExpr first, TExpr second)
    {
        var firstRepresentative = Representative(first);
        var secondRepresentative = Representative(second);
        if (ReferenceEquals(firstRepresentative, secondRepresentative))
        {
            return firstRepresentative;
        }

        var meet = EncryptionMeet.Of(_descriptors[firstRepresentative], _descriptors[secondRepresentative], SecureEnclaveRulesEnabled && RichQueriesEnabled);
        if (!meet.Succeeded)
        {
            Raise(StaleEncryptionMetadata);
            Raise(UnificationFailed);
        }

        var united = Union(firstRepresentative, secondRepresentative);
        if (!_descriptors.ContainsKey(united))
        {
            throw new InvalidOperationException("The united class has no descriptor.");
        }

        _descriptors[united] = meet.Succeeded ? meet.Result : FailedMeet;
        return united;
    }

    private void RaiseAssignFailed(int meetCode)
    {
        Raise(StaleEncryptionMetadata);
        var weakOrder = (meetCode & EncryptionMeet.WeakOrderViolated) != 0;
        var rich = SecureEnclaveRulesEnabled && RichQueriesEnabled;
        Raise(!rich && weakOrder ? AssignmentFailedWithoutRichQueries : AssignmentFailed);
    }
}
