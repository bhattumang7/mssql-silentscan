namespace SilentScan.Core.Optimizer.Ir;

public sealed record TableBindSession
{
    public string? DmlTargetName { get; init; }

    public bool InTrigger { get; init; }

    public bool InExtendedTrigger { get; init; }

    public bool TriggerContextFlag { get; init; }

    public int? RepartitioningClass { get; init; }

    public bool IsStatisticsQuery { get; init; }
}

public abstract class TableMetadataBinder
{
    public const int TempNameIsDmlTarget = 2770;

    public const int TriggerTableIsInsertTarget = 286;

    public const int LockHintsRefused = 4138;

    public const int ColumnstoreUnsupported = 35370;

    public const int HintOnExternalTable = 46915;

    public const int ObjectNotFound = 208;

    public const int SynonymTargetInvalid = 5313;

    private const int ErrorSeverity = 16;

    private const int FatalSeverity = 25;

    private const int BadTableState = 0xdc;

    private const ulong RequiredLockHints = 0x40040;

    private const ulong NoLockBit = 0x40;

    private const ulong NoExpandBit = 0x4000;

    private const int BulkInsertSlotValue = 0xc3;

    private const int RepartitionedClass = 2;

    private const byte ColumnstoreQueryFlag = 0x10;

    private const byte LedgerQueryFlag = 0x20;

    private const int TableFunctionReason = 0x1d;

    protected abstract bool CollationEquals(string left, string right);

    protected abstract bool KeywordEquals(string name, string keyword);

    protected abstract void BindTriggerDeltaTable(TableBinding table, QueryBindState query);

    protected abstract int BulkInsertSlot(QueryBindState query);

    protected abstract bool IsOptimizedBulkInsert(QueryBindState query);

    protected abstract void SetBulkInsertTarget(QueryBindState query, TableBinding table);

    protected abstract bool PartialBind(TableBinding table, QueryBindState query);

    protected abstract uint CheckDeprecation(int phase, string name, bool report);

    protected abstract bool HasClusteredColumnstoreIndex(TableBinding table);

    protected abstract IHistoryObject? FindCurrentTable(ICatalogAccess access, uint databaseId, uint tableId);

    protected abstract bool MarksTableForQuery(QueryBindState query);

    protected abstract bool ForcesKindNine(QueryBindState query);

    protected abstract void LoadColumns(TableBinding table, QueryBindState query);

    protected abstract void LoadViewColumns(TableBinding table, QueryBindState query);

    protected abstract void LoadInsertExecColumns(TableBinding table, QueryBindState query);

    protected abstract void LoadBulkInsertColumns(TableBinding table, QueryBindState query);

    protected abstract void LoadRemoteColumns(TableBinding table, QueryBindState query);

    protected abstract void VerifyRemoteHints(TableBinding table);

    protected abstract void LoadVirtualColumns(TableBinding table);

    protected abstract void RegisterTable(QueryBindState query, TableBinding table);

    public IReadOnlyList<TableBindError> Bind(TableBinding table, QueryBindState query, TableBindSession session)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(session);
        var errors = new List<TableBindError>();
        CheckTempName(table, session, errors);
        if (session.InTrigger && !session.InExtendedTrigger)
        {
            BindTriggerReference(table, query, session, errors);
        }

        if (table.IsBulkTargetCandidate && BulkInsertSlot(query) == BulkInsertSlotValue && IsOptimizedBulkInsert(query))
        {
            SetBulkInsertTarget(query, table);
        }

        if (!PartialBind(table, query))
        {
            errors.Add(new TableBindError(
                table.IsBoundViaSynonym ? SynonymTargetInvalid : ObjectNotFound,
                FatalSeverity,
                BadTableState));
        }

        if ((table.CatalogFlags & 1) != 0 && table.HasFullNameNode)
        {
            var name = table.FullName ?? throw new InvalidOperationException("full name missing");
            CheckDeprecation(1, name, true);
            table.DeprecationId = CheckDeprecation(2, name, false);
        }

        if ((query.ReferenceFlags & ColumnstoreQueryFlag) != 0 && HasClusteredColumnstoreIndex(table))
        {
            errors.Add(new TableBindError(ColumnstoreUnsupported, ErrorSeverity, 1));
        }

        if (table.HasStreamingSource)
        {
            table.Kind = 0xa;
            if (table.IsBoundViaSynonym)
            {
                table.Enclosing!.Kind = 0xa;
            }

            RegisterTable(query, table);
            return errors;
        }

        CheckTableRestrictions(table, query, session, errors);
        table.QueryMarked = MarksTableForQuery(query);
        LoadByKind(table, query, session);
        if (table.TypeCode == TableObjectKinds.ExternalTable && table.Kind == 0 && table.LoadsVirtualColumns)
        {
            LoadVirtualColumns(table);
        }

        RegisterTable(query, table);
        return errors;
    }

    public static bool IsLocalTempName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 || name[0] != '#')
        {
            return false;
        }

        return name.Length == 1 || name[1] != '#';
    }

    public static void MarkTriggerDelta(TableBinding table, bool contextFlag, bool inserted)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (contextFlag)
        {
            table.Kind = 5;
        }
        else
        {
            table.IsTriggerCopy = true;
        }

        if (inserted)
        {
            table.IsTriggerInserted = true;
        }
        else
        {
            table.IsTriggerDeleted = true;
        }
    }

    private void CheckTempName(TableBinding table, TableBindSession session, List<TableBindError> errors)
    {
        if (session.DmlTargetName is null || table.ReferenceName is not { } name || !IsLocalTempName(name.Text))
        {
            return;
        }

        if (CollationEquals(session.DmlTargetName, name.Text))
        {
            errors.Add(new TableBindError(TempNameIsDmlTarget, ErrorSeverity, 1));
            errors.Add(new TableBindError(TempNameIsDmlTarget, FatalSeverity, 1));
        }
    }

    private void BindTriggerReference(TableBinding table, QueryBindState query, TableBindSession session, List<TableBindError> errors)
    {
        if (table.ReferenceName is not { PartCount: 1 } name)
        {
            return;
        }

        if ((table.IsTriggerDeleted || table.IsTriggerInserted) && !table.IsTriggerTable)
        {
            return;
        }

        if (KeywordEquals(name.Text, "deleted"))
        {
            MarkTriggerDelta(table, session.TriggerContextFlag, false);
        }
        else if (KeywordEquals(name.Text, "inserted"))
        {
            MarkTriggerDelta(table, session.TriggerContextFlag, true);
        }

        if (!table.IsTriggerTable)
        {
            return;
        }

        if (table.InsertExecTarget)
        {
            errors.Add(new TableBindError(TriggerTableIsInsertTarget, ErrorSeverity, 1));
            errors.Add(new TableBindError(TriggerTableIsInsertTarget, FatalSeverity, 1));
        }

        BindTriggerDeltaTable(table, query);
    }

    private void CheckTableRestrictions(TableBinding table, QueryBindState query, TableBindSession session, List<TableBindError> errors)
    {
        if ((table.ScopeDeclared || table.InternalRowset || table.IsTableFunction)
            && (table.Hints is null || (table.Hints.EffectiveFlags & NoLockBit) == 0)
            && !LockHintChecks.TryAdd(table, RequiredLockHints, 0))
        {
            errors.Add(new TableBindError(LockHintsRefused, ErrorSeverity, 1));
            errors.Add(new TableBindError(LockHintsRefused, FatalSeverity, 1));
        }

        if (table.IsTemporalHistory)
        {
            errors.AddRange(LockHintChecks.CheckHistoryTable(table, null, FindCurrentTable, out _));
        }

        if (table.TypeCode == TableObjectKinds.ExternalTable
            && table.Hints is { } hints
            && (hints.EffectiveFlags != 0 || hints.IndexHintWord != 0)
            && !session.IsStatisticsQuery)
        {
            errors.Add(new TableBindError(HintOnExternalTable, ErrorSeverity, 1));
        }

        if (table.IsLedgerTable || table.IsLedgerHistoryTable)
        {
            query.SecurityFlags |= LedgerQueryFlag;
        }

        if (table.IsBoundViaSynonym)
        {
            table.Enclosing!.Kind = 0;
        }

        if (table.TypeCode == TableObjectKinds.InlineFunction || table.IsTableFunction)
        {
            if (query.ViewBlockReason == -1)
            {
                query.ViewBlockReason = TableFunctionReason;
            }

            if (query.ReasonNameBytes == 0)
            {
                query.ReasonNameBytes = table.NameByteLength;
                query.ReasonName = table.DisplayName;
            }
        }
    }

    private void LoadByKind(TableBinding table, QueryBindState query, TableBindSession session)
    {
        if (table.InsertExecTarget)
        {
            table.Kind = 4;
            LoadInsertExecColumns(table, query);
            return;
        }

        if (table.BulkInsertTarget)
        {
            table.Kind = 3;
            LoadBulkInsertColumns(table, query);
            return;
        }

        if (table.Kind == 2)
        {
            LoadColumns(table, query);
            return;
        }

        if (table.TypeCode == TableObjectKinds.View
            && (table.Hints is null || (table.Hints.EffectiveFlags & NoExpandBit) == 0)
            && !table.NoViewExpansion
            && !table.ExcludesViewExpansion
            && session.RepartitioningClass != RepartitionedClass)
        {
            table.Kind = 7;
            LoadViewColumns(table, query);
            return;
        }

        if (table.TypeCode == TableObjectKinds.InlineFunction)
        {
            table.Kind = 7;
            LoadViewColumns(table, query);
            return;
        }

        if (table.Remote is not null)
        {
            table.Kind = 3;
            LoadRemoteColumns(table, query);
            VerifyRemoteHints(table);
            return;
        }

        if (table.TypeCode == TableObjectKinds.ServiceQueue)
        {
            table.Kind = 7;
            return;
        }

        if (table.Kind == 9 && ForcesKindNine(query))
        {
            table.Kind = 9;
        }
        else if (table.Kind == 6)
        {
            table.Kind = 0;
        }

        LoadColumns(table, query);
    }
}
