namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct CatalogObjectRow(uint TypeCode, ulong Reference, uint Status, uint ExtendedStatus);

public readonly record struct ObjectAttributeBlock(ulong Reference, uint TypeCode, byte Flags, byte SecondFlags, byte ThirdFlags);

public static class CatalogObjectAttributes
{
    public const ushort ResourceDatabaseId = 0x7fff;

    private const ushort LastVersionKeepingTheSystemBit = 0x28f;

    public static ObjectAttributeBlock FromCatalogRow(CatalogObjectRow row, ushort databaseId, ushort databaseVersion, byte priorThirdFlags = 0)
    {
        var resource = databaseId == ResourceDatabaseId;
        var status = row.Status;
        var extended = row.ExtendedStatus;

        var first = resource || (status & 1) != 0;
        var second = !(resource && (status & 1) != 0);
        var third = !resource
            || (extended & 4) != 0
            || ((status & 0x80) != 0 && databaseVersion <= LastVersionKeepingTheSystemBit);

        var flags = Bit(first, 0)
            | Bit(second, 1)
            | Bit(third, 2)
            | Bit((extended & 0x10) != 0, 3)
            | Bit((extended & 0x80) != 0, 4)
            | Bit((extended & 0x400) != 0, 5)
            | Bit((extended & 0x800) != 0, 6)
            | Bit((extended & 0x10000) != 0, 7);

        var secondFlags = Bit(resource && second && (status & 0x20) == 0, 0)
            | Bit((extended & 0x8000) != 0, 1)
            | Bit((extended & 0x2000000) != 0, 2)
            | Bit((status & 4) != 0, 3)
            | Bit((status & 2) != 0, 4)
            | Bit((status & 0x10) != 0, 5)
            | Bit((status & 0x40) != 0, 6)
            | Bit((extended & 1) != 0, 7);

        var thirdFlags = (priorThirdFlags & 0xf8)
            | Bit((status & 0x80) != 0, 0)
            | Bit((status & 0x80000000) != 0, 1)
            | Bit((extended & 0x20) != 0, 2);

        return new ObjectAttributeBlock(row.Reference, row.TypeCode, (byte)flags, (byte)secondFlags, (byte)thirdFlags);
    }

    public static ObjectAttributeBlock ForBatchTableDefinition() => new(0, TableObjectKinds.UserTable, 2, 0, 0);

    private static int Bit(bool set, int position) => set ? 1 << position : 0;
}
