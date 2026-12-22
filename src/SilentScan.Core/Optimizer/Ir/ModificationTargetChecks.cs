namespace SilentScan.Core.Optimizer.Ir;

public static partial class ModificationTargetChecks
{
    public const int SystemCatalogUpdate = 259;

    public const int TableFunctionTarget = 270;

    public const int TimestampAssignment = 272;

    public const int TriggerDeltaTarget = 286;

    public const int RemoteSourceRejected = 405;

    public const int ServiceQueueUpdate = 416;

    public const int RejectedOnCopiedTarget = 489;

    public const int RemoteTargetRejected = 4107;

    public const int TargetByteRejected = 4143;

    public const int NotUpdatableBase = 4400;

    public const int SeveralBaseTablesInView = 4405;

    public const int SeveralBaseTables = 4420;

    public const int DerivedColumnNotUpdatable = 4406;

    public const int ReadOnlyParameterModification = 10700;

    public const int OpenXmlRowsetUpdate = 6634;

    public const int IdentityAssignment = 8102;

    public const int TemporalHistoryModification = 13560;

    public const int HistoryRetentionModification = 13576;

    public const int FileTableTriggerUpdate = 33426;

    public const int AppendOnlyModification = 37359;

    public const int LedgerHistoryModification = 37361;

    public const int LedgerViewModification = 37395;

    public const int DroppedLedgerModification = 37840;

    public const int FlaggedTableUpdate = 41215;

    private const int Severity = 16;

    private const int FatalSeverity = 25;

    private const byte AppendOnlyBit = 0x10;

    private const byte FlaggedTableBit = 1;

    private const byte FileTableTriggerBit = 1;

    private const byte TargetByteFlag = 0x80;

    private const uint RemoteKind = 3;

    private const int SpecialQueryClass = 0xfc;

    public static void CheckModified(TableBinding table, bool isHistory, bool reportsLedgerView, BindSettings settings, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(errors);
        if (!settings.InternalExecution)
        {
            if (isHistory)
            {
                Raise(errors, TemporalHistoryModification, 1, table);
            }
            else if (table.IsLedgerHistoryTable)
            {
                Raise(errors, LedgerHistoryModification, 3, table);
            }
            else if (table.IsDroppedLedger)
            {
                Raise(errors, DroppedLedgerModification, 3, table);
            }
        }

        if (reportsLedgerView && table.IsLedgerView)
        {
            Raise(errors, LedgerViewModification, 1, table);
        }

        if (settings.RaisesHistoryRetentionModification && table.HistoryTableId != 0)
        {
            Raise(errors, HistoryRetentionModification, 5, table);
        }

        if (table.TypeCode is TableObjectKinds.UserTable or TableObjectKinds.InternalTable && (table.AttributeByte28 & AppendOnlyBit) != 0 && !settings.AllowsAppendOnlyModification)
        {
            Raise(errors, AppendOnlyModification, 3, table);
        }
    }

    public static void CheckSpecial(TableBinding table, BindSettings settings, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(errors);
        if (RowsetClassification.IsSystemTable(table, settings.TargetFacts))
        {
            RaisePair(errors, SystemCatalogUpdate);
        }

        if (table.TypeCode == TableObjectKinds.ServiceQueue)
        {
            RaisePair(errors, ServiceQueueUpdate);
        }

        if (RowsetClassification.IsOpenXml(table))
        {
            RaisePair(errors, OpenXmlRowsetUpdate);
        }

        if ((table.AttributeByte21E & FlaggedTableBit) != 0)
        {
            RaisePair(errors, FlaggedTableUpdate);
        }

        if (!settings.SkipsTriggerTargetCheck && (!settings.InDmlTrigger || !settings.TriggerTargetIsFileTable))
        {
            return;
        }

        if ((table.AttributeByte28 & FileTableTriggerBit) != 0)
        {
            Raise(errors, FileTableTriggerUpdate, 2, table);
        }
    }

    public static void CheckSetup(
        TableBinding table,
        int queryClass,
        bool capturesOutput,
        BindSettings settings,
        IEngineErrorSink errors,
        TargetSetupFacts facts = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(errors);
        CheckPartitionedViewOutput(table, capturesOutput, errors);
        CheckInsertNoExpand(table, facts, errors);
        if ((table.AttributeByte219 & TargetByteFlag) != 0)
        {
            RaisePair(errors, TargetByteRejected);
        }

        if (table.Kind == RemoteKind && (queryClass == SpecialQueryClass || settings.SpecialModificationSource))
        {
            RaisePair(errors, RemoteTargetRejected);
        }

        if (capturesOutput && table.Remote is not null)
        {
            RaisePair(errors, RemoteSourceRejected);
        }

        CheckTargetHints(table, queryClass, facts, errors);
        if (table.IsTableFunction)
        {
            RaisePair(errors, TableFunctionTarget);
        }

        if (table.IsTriggerDeleted || table.IsTriggerInserted)
        {
            errors.Report(new EngineError(TriggerDeltaTarget, Severity, 1, table.DisplayName) { Line = (uint)table.ErrorLine });
        }
    }

    public static void ReportNotUpdatable(bool viewAnchorTarget, int reason, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var shown = viewAnchorTarget
            ? reason
            : reason switch
            {
                3 => 0x12,
                5 => 0x14,
                6 => 0x15,
                0x1a => 0x11,
                _ => reason,
            };
        errors.Report(new EngineError(NotUpdatableBase + shown, Severity, 1));
        errors.Report(new EngineError(DerivedColumnNotUpdatable, FatalSeverity, 1));
        throw new EngineErrorException(NotUpdatableBase + shown);
    }

    public static TableBinding SingleAssignedTable(IReadOnlyList<TableColumnValueReference> columns, bool viewAnchorTarget, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(errors);
        TableBinding? common = null;
        foreach (var table in columns.Select(column => column.Table))
        {
            if (common is not null && !ReferenceEquals(common, table))
            {
                var number = viewAnchorTarget ? SeveralBaseTablesInView : SeveralBaseTables;
                errors.Report(new EngineError(number, Severity, 1, table.DisplayName));
                errors.Report(new EngineError(number, FatalSeverity, 1));
                throw new EngineErrorException(number);
            }

            common = table;
        }

        if (common is null)
        {
            ReportNotUpdatable(viewAnchorTarget, 6, errors);
        }

        return common!;
    }

    public static void CheckReadOnlyParameter(TableBinding table, int state, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(errors);
        if (table.IsReadOnlyParameter)
        {
            Raise(errors, ReadOnlyParameterModification, state, table);
        }
    }

    public static void CheckResolved(TableBinding table, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(errors);
        CheckReadOnlyParameter(table, 2, errors);
        if (table.IsLedgerView)
        {
            Raise(errors, LedgerViewModification, 2, table);
        }
    }

    public static void CheckAssignable(
        TableColumnValueReference column, bool isIdentity, uint line, BindSettings settings, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(errors);
        if (settings.InternalColumnAssignment)
        {
            return;
        }

        if (column.Type.Xvt == TdsTypeCode.Timestamp)
        {
            errors.Report(new EngineError(TimestampAssignment, Severity, 1) { Line = line });
        }

        if (isIdentity)
        {
            errors.Report(new EngineError(IdentityAssignment, Severity, 1, column.Name) { Line = line });
        }
    }

    private static void Raise(IEngineErrorSink errors, int number, int state, TableBinding table) =>
        errors.Report(new EngineError(number, Severity, state, table.DisplayName) { Line = (uint)table.ErrorLine });

    private static void RaisePair(IEngineErrorSink errors, int number)
    {
        errors.Report(new EngineError(number, Severity, 1));
        errors.Report(new EngineError(number, FatalSeverity, 1));
        throw new EngineErrorException(number);
    }
}
