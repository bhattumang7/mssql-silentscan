using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class BoundTableMetadataBinder
{
    private const byte EncryptedColumnSecurityBit = 8;

    private const byte ImageCode = 0x22;

    private const byte TextCode = 0x23;

    private const byte NTextCode = 0x63;

    private const byte XmlCode = 0xf1;

    private const byte JsonCode = 0xf4;

    private const uint RestrictedComputedKind = 4;

    private const byte RestrictedComputedAllowedBits = 6;

    protected override void LoadColumns(TableBinding table, QueryBindState query)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(query);
        if (query.ClassNo == TableExpressionQueryClass)
        {
            throw new NotSupportedException("LoadColumns for a table expression query");
        }

        var scanned = session.Catalog.Scanned?.Find(qualifiedName) ?? throw new NotSupportedException("LoadColumns without a scanned table");
        var clusteredColumnstore = scanned.Indexes.Any(index => index is { IsColumnstore: true, IsClustered: true });
        var hasColumnSet = scanned.Columns.Any(column => column.IsColumnSet);
        var relation = table.Found?.Relation ?? throw new NotSupportedException("LoadColumns without a relation");
        lookup.Declared[table] = scanned.Columns;
        for (var ordinal = 0; ordinal < scanned.Columns.Count; ordinal++)
        {
            var declared = scanned.Columns[ordinal];
            if (hasColumnSet && declared.IsSparse)
            {
                continue;
            }

            LoadColumn(table, query, declared, relation.ColumnAt(ordinal), clusteredColumnstore);
        }
    }

    private void LoadColumn(TableBinding table, QueryBindState query, CatalogColumn declared, ICatalogColumn column, bool clusteredColumnstore)
    {
        if (declared.EncryptionType != Catalog.ColumnEncryptionType.None)
        {
            query.SecurityFlags |= EncryptedColumnSecurityBit;
            throw new NotSupportedException("LoadColumnsHelper: encrypted column type");
        }

        if (clusteredColumnstore && column.Type() is var type && (type.Length == TypeInfo.UnlimitedLength || type.Xvt is ImageCode or TextCode or NTextCode or XmlCode or JsonCode))
        {
            throw new NotSupportedException("LoadColumnsHelper: large column under a clustered columnstore index");
        }

        if (declared.IsComputed)
        {
            if (table.Kind != RestrictedComputedKind || (table.AttributeByte28 & RestrictedComputedAllowedBits) != 0)
            {
                table.ComputedColumns.Add(column.Ordinal);
            }

            return;
        }

        lookup.BaseColumn(table, column.Ordinal);
    }

    protected override void LoadViewColumns(TableBinding table, QueryBindState query)
    {
        ArgumentNullException.ThrowIfNull(table);
        var catalog = session.Catalog.Scanned ?? throw new NotSupportedException("view columns without a scanned catalog");
        if (!catalog.TryGetViewStoredColumns(qualifiedName, out var stored))
        {
            throw new NotSupportedException("LoadViewColumns: stored view column descriptors");
        }

        lookup.Declared[table] = stored;
        for (var ordinal = 0; ordinal < stored.Count; ordinal++)
        {
            lookup.BaseColumn(table, ordinal);
        }
    }
}
