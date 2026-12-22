namespace SilentScan.Core.Optimizer.Ir;

public sealed class QueryOperatorState
{
    private const uint NonDeterministicBit = 0x10;

    private const uint ImpreciseBit = 0x40;

    private const int PersistColumnRequestClass = 1;

    private const int RepartitionRequestClass = 2;

    private const int LocatorClassNo = 0xcc;

    private const int ViewAnchorClassNo = 0xef;

    public required object Arena { get; init; }

    public required int DeterminismCode { get; set; }

    public required int SecondaryCode { get; set; }

    public required int ColumnOrdinal { get; set; }

    public int? RequestClass { get; init; }

    public byte OptionByte { get; init; }

    public uint? HintWord { get; init; }

    public bool HasLinkedObject { get; init; }

    public bool HasContextLinkedObject { get; init; }

    public byte ContextByte { get; init; }

    public uint PropertyFlags { get; set; }

    public int NonDeterministicReason { get; set; }

    public int ImpreciseReason { get; set; }

    public int RecordedBuiltin { get; set; } = ScalarDerivation.NoRecordedBuiltin;

    public int FirstOwnerWord { get; set; }

    public ulong FirstOwnerHandle { get; set; }

    public int SecondOwnerWord { get; set; }

    public ulong SecondOwnerHandle { get; set; }

    public int ThirdOwnerWord { get; set; }

    public ulong ThirdOwnerHandle { get; set; }

    public byte ReferenceByte { get; set; }

    public TableMetadata? TargetTable { get; set; }

    public BoundExpression? SecondTarget { get; set; }

    public bool Repartitioning => RequestClass == RepartitionRequestClass;

    public bool PersistColumn => RequestClass == PersistColumnRequestClass;

    public void SetNonDeterministic(int reason)
    {
        PropertyFlags |= NonDeterministicBit;
        if (NonDeterministicReason == 0)
        {
            NonDeterministicReason = reason;
        }
    }

    public void SetImprecise(int reason)
    {
        PropertyFlags |= ImpreciseBit;
        if (ImpreciseReason == 0)
        {
            ImpreciseReason = reason;
        }
    }

    public void SetTargetObject(BoundExpression expression)
    {
        var source = expression.Operator;
        TargetTable = source.ClassNo is LocatorClassNo or ViewAnchorClassNo ? ((ITableOperator)source).Table : null;
        SecondTarget = source.ClassNo == ViewAnchorClassNo && expression.Children.Length > 1 ? expression.Children[1] : null;
    }
}
