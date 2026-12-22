namespace SilentScan.Core.Optimizer.Ir;

public interface IRemoteRowset
{
    string ProviderName { get; }

    int SourceKind { get; }

    TableBinding? Inner { get; }
}

public sealed partial class TableHintState
{
    public ulong ParsedFlags { get; set; }

    public ulong EffectiveFlags { get; set; }

    public ulong IndexHintWord { get; set; }

    public ulong IndexHintTail { get; set; }

    public uint IndexHintCount { get; set; }

    public int TargetIndexId { get; set; } = -1;

    public uint TargetPartitionOrdinal { get; set; }

    public float SampleSize { get; set; }

    public double? ForcedCardinality { get; set; }

    public int SpatialMaxCells { get; set; }

    public uint RedistributePrefix { get; set; }

    public int ArchiveOverride { get; set; }

    public IReadOnlyList<IndexHint> Indexes { get; private set; } = [];

    public IReadOnlyList<string> SeekColumns { get; private set; } = [];

    public TableHintState Copy() => (TableHintState)MemberwiseClone();
}

public sealed record BindName(string Text, int PartCount);

public sealed partial class TableBinding
{
    public const byte MemoryOptimizedBit = 4;

    private const int TemporaryContextKind = 0xfd;

    private const byte TemporaryContextBit = 0x10;

    private const ushort PersistedExpansionCode = 0xc1;

    private const byte KeptPersistedColumnBit = 0x10;

    private const byte SkipComputedColumnBit = 0x20;

    private const uint RestrictedComputedKind = 4;

    private const byte RestrictedComputedAllowedBits = 6;

    private const uint TriggerKind = 5;

    private const ulong WriteTargetClearedHints = 0x840;

    private const ulong OtherTargetClearedHints = 0x40;

    private const ulong TargetClearedParsedHint = 0x100000;

    private const byte DisabledTriggerBit = 2;

    private const byte NotForReplicationTriggerBit = 4;

    public ushort TypeCode { get; set; }

    public uint Kind { get; set; }

    public byte CatalogFlags { get; set; }

    public byte AttributeByte23 { get; set; }

    public byte AttributeByte219 { get; set; }

    public byte AttributeByte28 { get; set; }

    public byte AttributeByte21E { get; set; }

    public byte AttributeByte21F { get; set; }

    public bool IsReadOnlyParameter { get; set; }

    public bool IsModificationTarget { get; set; }

    public bool IsDroppedLedger { get; set; }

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

    public bool HasIndexHint { get; set; }

    public int UnionCursorState { get; set; }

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

    public IList<int> ComputedColumns { get; } = [];

    public IList<BoundExpression> ComputedExpressions { get; } = [];

    public bool SelectAll { get; set; }

    public bool RemappedIntoCaller { get; set; }

    public uint PredicateObjectId { get; set; }

    public bool HasPeriodBlock { get; set; }

    public ObjectNameParts? ExposedName { get; set; }

    public ObjectNameParts? ParsedName { get; set; }

    public uint ViewSubKind { get; set; }

    public uint ObjectNumber { get; set; }

    public uint QueryOrdinal { get; set; }

    public TableBinding? FirstRegisteredSameObject { get; set; }

    public bool IsTransient { get; set; }

    public bool LoadsContextComputedColumns { get; set; }

    public byte ElementStateFlags { get; set; }

    public byte ExtendedMetadataFlags { get; set; }

    public int ErrorLine { get; set; }

    public TableBinding? LoadSource { get; set; }

    public ValueReference? Special4Column { get; set; }

    public ValueReference? Special400Column { get; set; }

    public ValueReference? Special1000Column { get; set; }

    public ValueReference? Special1000FallbackColumn { get; set; }

    public ValueReference? Special10000Column { get; set; }

    public ValueReference? Special20000Column { get; set; }

    public ValueReference? ColumnstoreIndexColumn { get; set; }

    public ValueReference? Special200000Column { get; set; }

    public ValueReference? Special400000Column { get; set; }

    public ExtendedTableColumns? ExtendedColumns { get; set; }

    public uint OwningDatabaseId => Found?.DatabaseId ?? CatalogDatabaseId;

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

    public bool IsTriggerTable => Kind == TriggerKind || IsTriggerCopy;

    public int NameByteLength => DisplayName.Length * 2;

    public bool IsTable => TableObjectKinds.IsTable(Traits, ScopeDeclared);

    public uint LogicalIdentityObjectId => Underlying.ObjectId;

    public ushort IdentityDatabaseId => unchecked((ushort)Underlying.DatabaseId);

    public ulong EffectiveHintFlags => Hints?.EffectiveFlags ?? 0;

    public int TargetIndexId => Hints?.TargetIndexId ?? -1;

    public uint TargetPartitionOrdinal => Hints?.TargetPartitionOrdinal ?? 0;

    private TableBinding Underlying
    {
        get
        {
            var table = this;
            while (table.IsBoundViaSynonym)
            {
                table = table.Enclosing!;
            }

            return table;
        }
    }

    public void MarkModificationTarget()
    {
        for (var table = this; table is not null; table = table.Enclosing)
        {
            table.IsModificationTarget = true;
            table.UnionCursorState = 1;
        }
    }

    public void AdjustHintsForDmlTable()
    {
        if (Hints is null)
        {
            return;
        }

        var kept = ~(IsModificationTarget ? WriteTargetClearedHints : OtherTargetClearedHints);
        Hints.EffectiveFlags &= kept;
        Hints.ParsedFlags &= kept & ~TargetClearedParsedHint;
    }

    public bool HasInsteadOfInsertTrigger(bool replicationLogin)
    {
        if (Found?.Relation?.InsteadOfInsertTriggerFlags is not { } flags || (flags & DisabledTriggerBit) != 0)
        {
            return false;
        }

        return (flags & NotForReplicationTriggerBit) == 0 || !replicationLogin;
    }

    public ObjectNameParts? GetParsedName() => IsBoundViaSynonym ? Enclosing!.ParsedName : ParsedName;

    public ObjectNameParts? GetExposedName() => ExposedName ?? GetParsedName();

    public bool IsSameObject(ushort databaseId, uint objectId, ushort number)
    {
        var table = Underlying;
        if (table.IsTransient || table.IsTriggerTable)
        {
            return false;
        }

        if (objectId != table.ObjectId || databaseId != table.DatabaseId)
        {
            return false;
        }

        return number == table.ObjectNumber || number == 0 || table.ObjectNumber == 0;
    }

    public ValueReference? LoadColumn(ColumnLookupSession session, ICatalogColumn column)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(column);
        var cached = session.CachedColumn(this, column.Ordinal);
        if (cached is not null)
        {
            return cached;
        }

        var context = session.LoadContext;
        var persisted = context.SkipsPersistedComputedExpansion && column.ExpansionCode == PersistedExpansionCode;
        var temporaryContext = context.Kind == TemporaryContextKind;
        var skipped = temporaryContext && (context.Flags318 & TemporaryContextBit) != 0;
        var computedGate = column.IsComputed
            && !(persisted && (column.Flags53 & KeptPersistedColumnBit) != 0)
            && !skipped
            && (column.Flags55 & SkipComputedColumnBit) == 0;
        if (computedGate)
        {
            if (temporaryContext
                && (!LoadsContextComputedColumns || (column.Flags53 & KeptPersistedColumnBit) == 0))
            {
                return null;
            }

            if (Kind == RestrictedComputedKind && (AttributeByte28 & RestrictedComputedAllowedBits) == 0)
            {
                return null;
            }
        }

        return session.BuildColumn(this, column);
    }

    public ValueReference? LoadColumnById(ColumnLookupSession session, int columnId)
    {
        var column = Found?.Relation?.FindColumn(columnId);
        return column is null ? null : LoadColumn(session, column);
    }
}
