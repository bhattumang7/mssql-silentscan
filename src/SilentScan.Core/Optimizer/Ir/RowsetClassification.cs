namespace SilentScan.Core.Optimizer.Ir;

public sealed record TableUpdateFacts
{
    public uint CompileFlags { get; init; }

    public uint CompileFlags50 { get; init; }

    public uint SessionCompileFlags { get; init; }

    public bool MinMemoryCheckEnabled { get; init; }

    public bool IsMinMemoryConfiguration { get; init; }

    public bool ResourceDatabaseChangeAllowed { get; init; }

    public bool SessionCatalogOption { get; init; }

    public bool ServerCatalogOption { get; init; }

    public bool CrossInstanceConnection { get; init; }

    public bool CloudPrimaryCounter { get; init; }

    public bool CloudSecondaryCounter { get; init; }

    public bool IsWarehouseInstance { get; init; }

    public bool SessionWarehouseOptOut { get; init; }

    public bool SessionWarehouseSecondOption { get; init; }

    public bool ServerWarehouseAllowUpdate { get; init; }

    public bool SessionTraceFlag3862 { get; init; }

    public bool ServerAllowUpdateCounter { get; init; }
}

public static class TableUpdateCheck
{
    private const uint ResourceDatabase = 0x7fff;

    private const uint SystemSchema = 4;

    public static bool Allows(uint databaseId, ushort typeCode, uint schemaId, TableUpdateFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if ((facts.CompileFlags & 0x40) != 0 || (facts.CompileFlags & 0x80000) != 0)
        {
            return true;
        }

        if (facts.MinMemoryCheckEnabled && !facts.IsMinMemoryConfiguration)
        {
            return true;
        }

        if ((facts.CompileFlags & 0x40000) != 0 || (facts.CompileFlags50 & 0x200) != 0)
        {
            return true;
        }

        if (databaseId == ResourceDatabase && !facts.ResourceDatabaseChangeAllowed)
        {
            return false;
        }

        if (typeCode != TableObjectKinds.SystemTable)
        {
            if (typeCode != TableObjectKinds.View || schemaId != SystemSchema)
            {
                return true;
            }
        }

        return AllowsSystemObject(facts);
    }

    private static bool AllowsSystemObject(TableUpdateFacts facts)
    {
        if (facts.SessionCatalogOption && facts.ServerCatalogOption)
        {
            return true;
        }

        if (facts.CrossInstanceConnection)
        {
            return true;
        }

        if ((facts.SessionCompileFlags & 0x2000) != 0 && (facts.CloudPrimaryCounter || facts.CloudSecondaryCounter))
        {
            return true;
        }

        if ((facts.CloudPrimaryCounter || facts.IsWarehouseInstance)
            && !facts.SessionWarehouseOptOut
            && (facts.ServerWarehouseAllowUpdate || facts.SessionTraceFlag3862))
        {
            return true;
        }

        if (facts.CloudSecondaryCounter
            && facts.SessionWarehouseSecondOption
            && (facts.ServerWarehouseAllowUpdate || facts.SessionTraceFlag3862))
        {
            return true;
        }

        return facts.ServerAllowUpdateCounter;
    }
}

public static class RowsetClassification
{
    public const uint LocalRowset = 0x100;

    public const uint ModuleRowset = 0x200;

    public const uint RemoteRowset = 0x400;

    public const int HintReason = 0x28;

    public const int MemoryOptimizedReason = 0x31;

    private const int BulkSourceKind = 5;

    public static bool IsSystemTable(TableBinding table, TableUpdateFacts facts)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table.Remote is not null || table.Found is null || table.ScopeDeclared)
        {
            return false;
        }

        return !TableUpdateCheck.Allows(table.Found.DatabaseId, unchecked((ushort)table.Found.Header.TypeCode), table.Found.SchemaId, facts);
    }

    public static void MarkRoutineRowset(TableBinding table, QueryBindState query, Func<bool> isSystemTable)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(isSystemTable);
        if (table.InternalRowset)
        {
            return;
        }

        if (table.Kind == 1 || table.Kind == 4 || table.BulkInsertTarget)
        {
            query.RoutineFlags |= LocalRowset;
            return;
        }

        uint schema = 0;
        if (table.Remote is null)
        {
            schema = (table.Found ?? throw new InvalidOperationException("table has no catalog object")).SchemaId;
        }

        var systemSchema = unchecked(schema - 3) <= 1;
        if (table.TypeCode == TableObjectKinds.InlineFunction
            || table.TypeCode == TableObjectKinds.View
            || table.IsTableFunction
            || table.TypeCode == TableObjectKinds.Synonym)
        {
            if (systemSchema || isSystemTable())
            {
                query.RoutineFlags |= ModuleRowset;
            }

            return;
        }

        if (table.Remote is not null)
        {
            query.RoutineFlags |= RemoteRowset;
            return;
        }

        query.RoutineFlags |= systemSchema ? ModuleRowset : LocalRowset;
    }

    public static bool IsBulkProvider(TableBinding table, Func<string, string, bool> keywordEquals)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(keywordEquals);
        return table.ProviderKind == 1 && table.Remote is { } remote && keywordEquals(remote.ProviderName, "BULK");
    }

    public static bool IsOpenXml(TableBinding table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.ProviderKind == 1 && table.Remote is { SourceKind: BulkSourceKind };
    }

    public static void RecordViewBlockReason(TableBinding table, QueryBindState query, Func<string, string, bool> keywordEquals)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(query);
        int reason;
        if (table.ProviderKind == 2)
        {
            reason = 3;
        }
        else if (table.ProviderKind == 3)
        {
            reason = 6;
        }
        else if (table.InternalRowset)
        {
            reason = 7;
        }
        else if (table.Hints is { EffectiveFlags: not 0 })
        {
            reason = HintReason;
        }
        else if (table.TypeCode == TableObjectKinds.InternalTable)
        {
            reason = 8;
        }
        else if (IsBulkProvider(table, keywordEquals))
        {
            reason = 3;
        }
        else if (IsOpenXml(table))
        {
            reason = 5;
        }
        else
        {
            if (table.IsMemoryOptimized && query.SchemaBlockReason == -1)
            {
                query.SchemaBlockReason = MemoryOptimizedReason;
            }

            return;
        }

        if (query.ViewBlockReason == -1)
        {
            query.ViewBlockReason = reason;
        }

        if (reason == HintReason)
        {
            return;
        }

        if (query.SchemaBlockReason == -1)
        {
            query.SchemaBlockReason = reason;
        }

        if (reason == 7 && query.ReasonNameBytes == 0)
        {
            query.ReasonNameBytes = table.NameByteLength;
            query.ReasonName = table.DisplayName;
        }
    }
}
