namespace SilentScan.Core.Optimizer.Ir;

public abstract partial class OperatorRuleDerivation
{
    private bool _raise;

    protected abstract bool UsesCorrectConversionSemantics { get; }

    protected abstract bool IsNativeCompiledModule { get; }

    protected abstract bool ExpressionIsFoldable { get; }

    protected abstract bool QueryKeepsDateDifferenceConversion { get; }

    protected abstract bool TaskContextFlagSet { get; }

    protected abstract bool FileStreamAgentMode { get; }

    protected abstract bool PhysicalPathTraceEnabled { get; }

    protected abstract bool FileStreamAvailable { get; }

    protected abstract (bool HasColumnMarker, uint ColumnCount)? TriggerTarget { get; }

    protected abstract int CatalogCollationSetting { get; }

    protected abstract bool CatalogCollationCompareForced { get; }

    protected abstract bool IsFabricDatabase { get; }

    protected abstract bool DatabaseCollationMatchesServer { get; }

    protected abstract int CatalogCollationFromContext { get; }

    protected abstract int CatalogCollationBuiltin { get; set; }

    protected abstract bool UnistrCodePageCheckEnabled { get; }

    protected abstract bool RegexpMaxReplacementEnabled { get; }

    protected abstract bool RegexpUtf8CollationRewriteEnabled { get; }

    protected abstract bool JsonContainsPatternToNationalEnabled { get; }

    protected abstract bool JsonValueReturningEnabled { get; }

    protected abstract int AggregateKindCode { get; }

    protected abstract int MaxBytesPerCharacter(int collationWord);

    protected abstract TypeInfo SystemType(int userTypeId);

    protected abstract bool DominantTypeExists(IReadOnlyList<AlgTypeInfo> candidates, bool raise);

    public bool RunCallback(int callback, AlgTypeInfo[] elements, bool raise)
    {
        ArgumentNullException.ThrowIfNull(elements);
        _elements = elements;
        return RunCallback(callback, raise);
    }

    private bool RunIntrinsicCallback(IntrinsicCallbackKind kind, bool raise)
    {
        _raise = raise;
        return FixedLength(kind)
            ?? Aggregate(kind)
            ?? Numeric(kind)
            ?? Temporal(kind)
            ?? Text(kind)
            ?? Json(kind)
            ?? RegularExpression(kind)
            ?? Catalog(kind)
            ?? throw new ArgumentOutOfRangeException(nameof(kind));
    }

    private bool? FixedLength(IntrinsicCallbackKind kind)
    {
        int? length = kind switch
        {
            IntrinsicCallbackKind.SystemName => 0x100,
            IntrinsicCallbackKind.ContextInformation => 0x80,
            IntrinsicCallbackKind.SixtyFourByteString => 0x40,
            IntrinsicCallbackKind.DatePartNameLength => 0x3c,
            IntrinsicCallbackKind.ApproximateDistinctCompress => 0xc00,
            IntrinsicCallbackKind.ReplicationColumnVector => 0x800,
            IntrinsicCallbackKind.ClientName => 0x204,
            IntrinsicCallbackKind.ReplicationLineageDowngrade => 0xf9,
            IntrinsicCallbackKind.ReplicationLineageUpgrade => 0x137,
            IntrinsicCallbackKind.ThirtyByteString => 0x1e,
            IntrinsicCallbackKind.ReplicationNicknameDowngrade => 0x3e8,
            IntrinsicCallbackKind.ReplicationNicknameUpgrade => 0x3e9,
            IntrinsicCallbackKind.SecurityIdentifierLookup => 0x56,
            IntrinsicCallbackKind.SingleCharacter => 1,
            IntrinsicCallbackKind.MostBytesString => 0x1f40,
            IntrinsicCallbackKind.Soundex => 5,
            IntrinsicCallbackKind.SecurityIdentifier => 0x55,
            IntrinsicCallbackKind.ReplicationColumnUpdate => 0xb89,
            IntrinsicCallbackKind.HostIdentifier => 0xa,
            IntrinsicCallbackKind.Compression => TypeInfo.UnlimitedLength,
            IntrinsicCallbackKind.OrderingPath => 0x6a4,
            _ => null,
        };
        if (length is { } held)
        {
            ResultType = IntrinsicTypeShapes.WithLength(ResultType, held);
            return true;
        }

        switch (kind)
        {
            case IntrinsicCallbackKind.ConstantTrue:
                return true;
            case IntrinsicCallbackKind.LogSequenceNumber:
                ResultType = TypeInfoConstruction.CreateWithPrecision(TdsTypeCode.Numeric, true, 25, 0) with { Length = 13 };
                return true;
            case IntrinsicCallbackKind.DatabaseTimestamp:
                ResultType = TypeInfoConstruction.Create(TdsTypeCode.VarBinary, false) with { Length = 8 };
                return true;
            case IntrinsicCallbackKind.TextPointer:
                ResultType = TypeInfoConstruction.Create(TdsTypeCode.VarBinary, true) with { Length = 16 };
                return true;
            default:
                return null;
        }
    }

    private bool Fail(int number, int errorState)
    {
        if (_raise)
        {
            errors.Report(new EngineError(number, null, errorState));
        }

        return false;
    }

    private bool Report(int number, int errorState)
    {
        if (!_raise)
        {
            return false;
        }

        errors.Report(new EngineError(number, null, errorState));
        return true;
    }

    private TypeInfo Operand(int index) => _elements[index].Type;

    private void Change(int index, TypeInfo type, byte flags = 0) =>
        _elements[index] = _elements[index] with
        {
            Type = type,
            ConversionFlags = (byte)(_elements[index].ConversionFlags | flags),
        };

    private void SetResultLength(int length) =>
        ResultType = IntrinsicTypeShapes.WithLength(ResultType, length);

    private void Convert(int index, byte target, bool raise)
    {
        var options = new ConversionTargetOptions(raise, 0, false, false, ConversionTargetType.NoCollationOverride);
        _elements[index] = ConversionTargetType.Convert(_elements[index], target, options, ConversionEnvironment(index)).Type;
    }
}
