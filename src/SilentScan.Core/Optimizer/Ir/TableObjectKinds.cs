namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct TableObjectTraits(ushort TypeCode, bool ClrFunctionFlag, bool MemoryOptimizedBit, int TemporalHistoryId, int SystemTemporalStart, int SystemTemporalEnd, bool LedgerMarker)
{
    public int SystemHistoryTableId { get; init; }
}

public static class TableObjectKinds
{
    public const ushort UserTable = 0x2055;

    public const ushort View = 0x2056;

    public const ushort InlineFunction = 0x4649;

    public const ushort ServiceQueue = 0x5153;

    public const ushort MultiStatementFunction = 0x4654;

    public const ushort ClrFunction = 0x5446;

    public const ushort ExternalTable = 0x5445;

    public const ushort InternalTable = 0x5449;

    public const ushort SystemTable = 0x2053;

    public const ushort Synonym = 0x4e53;

    public const ushort TableType = 0x5454;

    public static ushort Encode(string catalogType)
    {
        ArgumentNullException.ThrowIfNull(catalogType);
        var first = catalogType.Length > 0 ? catalogType[0] : ' ';
        var second = catalogType.Length > 1 ? catalogType[1] : ' ';
        return (ushort)(first | (second << 8));
    }

    public static string Decode(ushort typeCode) => string.Concat((char)(typeCode & 0xff), (char)(typeCode >> 8));

    public static bool IsTable(TableObjectTraits traits, bool tableLikeFlag) =>
        traits.TypeCode is UserTable or ExternalTable or InternalTable or SystemTable || tableLikeFlag;

    public static bool IsSqlTableFunction(TableObjectTraits traits, bool tableLikeFlag) =>
        traits.TypeCode == MultiStatementFunction && !tableLikeFlag;

    public static bool IsTableFunction(TableObjectTraits traits, bool tableLikeFlag) =>
        IsSqlTableFunction(traits, tableLikeFlag) || traits.TypeCode == ClrFunction;

    public static bool TakesArguments(TableObjectTraits traits, bool tableLikeFlag) =>
        traits.TypeCode == InlineFunction || IsTableFunction(traits, tableLikeFlag);

    public static bool IsMemoryOptimized(TableObjectTraits traits) =>
        traits.TypeCode is UserTable or SystemTable or InternalTable && traits.MemoryOptimizedBit;

    public static bool IsTemporalHistory(TableObjectTraits traits) => traits.TypeCode == UserTable && !HasPeriod(traits) && traits.TemporalHistoryId != 0;

    private static bool HasPeriod(TableObjectTraits traits) => traits.SystemTemporalStart != 0 && traits.SystemTemporalEnd != 0;

    public static bool IsSystemTemporal(TableObjectTraits traits) =>
        traits.TypeCode == UserTable && HasPeriod(traits) && traits.SystemHistoryTableId != 0;

    public static bool IsView(TableObjectTraits traits) => traits.TypeCode == View;

    public static bool IsLedgerView(TableObjectTraits traits) => traits.TypeCode == View && traits.LedgerMarker;
}
