using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Catalog;

public sealed class ScannedColumn(DatabaseCatalog catalog, CatalogColumn column, int ordinal) : ICatalogColumn
{
    public string Name => column.Name;

    public int Ordinal => ordinal;

    public bool IsComputed => column.IsComputed;

    public byte Flags53 => throw new NotSupportedException($"The scanned catalog has no stored column flags for {column.Name}.");

    public byte Flags55 => throw new NotSupportedException($"The scanned catalog has no stored column flags for {column.Name}.");

    public ushort ExpansionCode => throw new NotSupportedException($"The scanned catalog has no computed column expansion code for {column.Name}.");

    public TypeInfo Type()
    {
        var type = column.Type ?? throw new NotSupportedException($"The scanned catalog has no type for column {column.Name}.");
        var collation = type.Collation?.Name ?? catalog.DefaultCollation?.Name;
        if (type.IsStringFamily && (collation is null || !CollationWords.TryGet(collation, out _)))
        {
            throw new NotSupportedException($"The scanned catalog has no known collation for column {column.Name}.");
        }

        var mapped = SqlTypeInfo.From(type, collation)
            ?? SqlTypeInfo.ToOperandType(type, collation, true)
            ?? throw new NotSupportedException($"The scanned catalog type {type.Category} of column {column.Name} has no type code mapping.");
        var stored = Padded(mapped);
        return column.IsNullable ? stored : stored with { Flags = (byte)(stored.Flags | 1) };
    }

    private TypeInfo Padded(TypeInfo mapped)
    {
        if (column.IsAnsiPadded)
        {
            return TrimFlagRules.SetNoTrimOn(mapped);
        }

        return mapped.Xvt is TdsTypeCode.Binary or TdsTypeCode.VarBinary or TdsTypeCode.SqlChar or TdsTypeCode.VarChar
            ? throw new NotSupportedException($"The stored type of column {column.Name}, created with ANSI_PADDING off, is not ported.")
            : mapped;
    }
}
