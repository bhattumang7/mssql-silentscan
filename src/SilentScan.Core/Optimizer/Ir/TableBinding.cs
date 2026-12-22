namespace SilentScan.Core.Optimizer.Ir;

public interface IRemoteRowset
{
    string ProviderName { get; }

    int SourceKind { get; }

    TableBinding? Inner { get; }
}

public sealed class TableHintState
{
    public ulong ParsedFlags { get; set; }

    public ulong EffectiveFlags { get; set; }

    public ulong IndexHintWord { get; set; }

    public uint IndexHintCount { get; set; }
}

public sealed record BindName(string Text, int PartCount);

public sealed class TableBinding
{
    public const byte MemoryOptimizedBit = 4;

    public ushort TypeCode { get; set; }

    public uint Kind { get; set; }

    public byte CatalogFlags { get; set; }

    public byte AttributeByte23 { get; set; }

    public byte AttributeByte28 { get; set; }

    public object? MemoryScope { get; set; }

    public ICatalogObject? Found { get; set; }

    public ICatalogAccess? Access { get; set; }

    public ICatalogDatabase? Database { get; set; }

    public object? AccessSnapshot { get; set; }

    public ObjectVersionReference Version { get; set; }

    public long OnlineVersion { get; set; }

    public uint DatabaseId { get; set; }

    public uint ObjectId { get; set; }

    public uint SchemaId { get; set; }

    public uint OwnerId { get; set; }

    public uint CatalogDatabaseId { get; set; }

    public BindName? ReferenceName { get; set; }

    public string? FullName { get; set; }

    public string DisplayName { get; set; } = "";

    public bool HasFullNameNode { get; set; }

    public uint DeprecationId { get; set; }

    public uint ModuleDatabaseId { get; set; }

    public TableHintState? Hints { get; set; }

    public IRemoteRowset? Remote { get; set; }

    public bool HasStreamingSource { get; set; }

    public uint ProviderKind { get; set; }

    public TableBinding? Enclosing { get; set; }

    public ulong ViewVersion { get; set; }

    public int NestLevel { get; set; }

    public bool TemporalInView { get; set; }

    public bool IsBulkTargetCandidate { get; set; }

    public bool IsTriggerDeleted { get; set; }

    public bool IsTriggerInserted { get; set; }

    public bool IsTriggerCopy { get; set; }

    public bool CopiedFromView { get; set; }

    public bool ObjectDerivedFlag { get; set; }

    public bool ReplicatedSystemObject { get; set; }

    public bool ScopeDeclared { get; set; }

    public bool InternalRowset { get; set; }

    public bool ExcludesViewExpansion { get; set; }

    public bool BlockPredicateTarget { get; set; }

    public bool BulkInsertTarget { get; set; }

    public bool InsertExecTarget { get; set; }

    public bool QueryMarked { get; set; }

    public bool ScanChained { get; set; }

    public bool LoadsVirtualColumns { get; set; }

    public bool NoViewExpansion { get; set; }

    public bool IndexedViewFlag { get; set; }

    public bool SecondViewFlag { get; set; }

    public bool XmlIndexInternal { get; set; }

    public bool SelectiveXmlIndexInternal { get; set; }

    public bool JsonIndexInternal { get; set; }

    public bool ExtendedIndexInternal { get; set; }

    public bool MassivelyParallel { get; set; }

    public uint HistoryTableId { get; set; }

    public uint CurrentTableHistoryLink { get; set; }

    public uint LedgerCurrentTableId { get; set; }

    public uint GeneratedStartColumnId { get; set; }

    public uint GeneratedEndColumnId { get; set; }

    public uint LedgerColumnId { get; set; }

    public uint ColumnCount { get; set; }

    public uint PredicateObjectId { get; set; }

    public bool HasPeriodBlock { get; set; }

    public TableObjectTraits Traits =>
        new(TypeCode, false, (AttributeByte23 & MemoryOptimizedBit) != 0, unchecked((int)CurrentTableHistoryLink), 0, 0, false);

    public bool IsTableFunction => TableObjectKinds.IsTableFunction(Traits, ScopeDeclared);

    public bool IsMemoryOptimized => TableObjectKinds.IsMemoryOptimized(Traits);

    public bool IsTemporalHistory => TypeCode == TableObjectKinds.UserTable && CurrentTableHistoryLink != 0;

    public bool IsLedgerView => TypeCode == TableObjectKinds.View && LedgerCurrentTableId != 0;

    public bool IsLedgerTable =>
        TypeCode is TableObjectKinds.UserTable or TableObjectKinds.InternalTable or 0 && (AttributeByte28 & 0x18) != 0;

    public bool IsLedgerHistoryTable =>
        TypeCode is TableObjectKinds.UserTable or TableObjectKinds.InternalTable && LedgerCurrentTableId != 0;

    public bool IsBoundViaSynonym => Enclosing is { TypeCode: TableObjectKinds.Synonym };

    public bool IsTriggerTable => Kind == 5 || IsTriggerCopy;

    public int NameByteLength => DisplayName.Length * 2;
}
