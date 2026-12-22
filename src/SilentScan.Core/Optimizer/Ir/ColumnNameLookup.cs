namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ColumnDescription(bool Found, string Name, int NameByteLength, TypeInfo Type);

public static class ColumnNameLookup
{
    public const int NameBufferBytes = 0x100;

    public static ColumnDescription Find(
        int objectId,
        int columnId,
        int databaseId,
        ICatalogAccess? source,
        Func<ICatalogAccess> openReadOnlySource,
        bool wantType,
        TypeInfo untouchedType = default)
    {
        ArgumentNullException.ThrowIfNull(openReadOnlySource);
        var metadata = source ?? openReadOnlySource();
        var found = metadata.Find(databaseId)?.FindChild(objectId) as ICatalogObject;
        var column = found?.Relation?.FindColumn(columnId);
        if (column is null)
        {
            return new ColumnDescription(false, string.Empty, 0, untouchedType);
        }

        var name = column.Name;
        var bytes = name.Length * sizeof(char);
        if (bytes > NameBufferBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(columnId));
        }

        return new ColumnDescription(true, name, bytes, wantType ? column.Type() : untouchedType);
    }
}
