namespace SilentScan.Core.Optimizer.Ir;

public sealed class CalculatedColumnProperties
{
    private const int UnsetCode = 0x29c;

    public int Word00 { get; set; }

    public int Code04 { get; set; } = UnsetCode;

    public ulong Code08 { get; set; } = UnsetCode;

    public int Word10 { get; set; }

    public int Ordinal { get; set; } = -1;

    public int FirstOwnerWord { get; set; }

    public ulong FirstOwnerHandle { get; set; }

    public int SecondOwnerWord { get; set; }

    public ulong SecondOwnerHandle { get; set; }

    public int ThirdOwnerWord { get; set; }

    public ulong ThirdOwnerHandle { get; set; }

    public byte Flags { get; set; }
}

public abstract class PropagatingReference
{
    public abstract byte Kind { get; }

    public CalculatedColumnProperties? Properties { get; private set; }

    public abstract uint PropertyFlags { get; }

    public abstract int SecondaryCode { get; }

    public abstract int DeterminismCode { get; }

    public abstract int ImpreciseReason { get; }

    public abstract int NonDeterministicReason { get; }

    public CalculatedColumnProperties RequireProperties() => Properties ??= new CalculatedColumnProperties();
}

public static class ColumnPropertyPropagation
{
    private const int UnsetCode = 0x29c;

    private const uint NonDeterministicBit = 0x10;

    private const uint ImpreciseBit = 0x40;

    private const byte CalculatedKind = 1;

    private const int UnsetOrdinal = -1;

    private const byte HasOwnerBit = 1;

    private const byte SuppressOwnerBit = 2;

    private const int ExcludedEnvironmentKind = 2;

    private const byte ReferencedByte = 2;

    public static void Propagate(PropagatingReference reference, QueryOperatorState query, int? environmentKind)
    {
        var secondary = reference.SecondaryCode;
        var determinism = reference.DeterminismCode;
        var imprecise = reference.ImpreciseReason;
        var nonDeterministic = reference.NonDeterministicReason;
        var flags = reference.PropertyFlags;
        query.PropertyFlags |= flags;
        if ((flags & NonDeterministicBit) != 0)
        {
            query.SetNonDeterministic(nonDeterministic);
            SetDeterminismCode(query, determinism);
        }

        if ((flags & ImpreciseBit) != 0)
        {
            query.SetImprecise(imprecise);
            SetDeterminismCode(query, determinism);
        }

        if (secondary != UnsetCode && query.SecondaryCode == UnsetCode)
        {
            query.SecondaryCode = secondary;
        }

        if (reference.Kind == CalculatedKind)
        {
            PropagateCalculated(reference, query, environmentKind);
        }
    }

    private static void SetDeterminismCode(QueryOperatorState query, int code)
    {
        if (query.DeterminismCode == UnsetCode)
        {
            query.DeterminismCode = code;
        }
    }

    private static void PropagateCalculated(PropagatingReference reference, QueryOperatorState query, int? environmentKind)
    {
        var properties = reference.Properties;
        if (query.ColumnOrdinal == UnsetOrdinal)
        {
            query.ColumnOrdinal = properties?.Ordinal ?? UnsetOrdinal;
        }

        if (query.FirstOwnerWord == 0)
        {
            query.FirstOwnerWord = properties?.FirstOwnerWord ?? 0;
            query.FirstOwnerHandle = properties?.FirstOwnerHandle ?? 0;
        }

        if (query.SecondOwnerWord == 0)
        {
            query.SecondOwnerWord = properties?.SecondOwnerWord ?? 0;
            query.SecondOwnerHandle = properties?.SecondOwnerHandle ?? 0;
        }

        if (properties is null
            || (properties.Flags & HasOwnerBit) == 0
            || (properties.Flags & SuppressOwnerBit) != 0
            || environmentKind is null or ExcludedEnvironmentKind)
        {
            return;
        }

        query.ReferenceByte |= ReferencedByte;
        var word = reference.RequireProperties().ThirdOwnerWord;
        var handle = reference.RequireProperties().ThirdOwnerHandle;
        if (query.ThirdOwnerWord == 0)
        {
            query.ThirdOwnerWord = word;
            query.ThirdOwnerHandle = handle;
        }
    }
}
