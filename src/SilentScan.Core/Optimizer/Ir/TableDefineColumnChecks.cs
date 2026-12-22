namespace SilentScan.Core.Optimizer.Ir;

public sealed record DefinedColumnEncryption(
    int SystemType,
    bool Encrypted,
    bool KeyCheckExempt,
    ushort ColumnKeyId,
    long ColumnKeyMetadataVersion);

public interface IColumnKeyVersionHost
{
    bool MetadataVersioningEnabled(ushort databaseId);

    long? ColumnKeyCreateVersion(ushort databaseId, ushort columnKeyId);
}

public interface ITableImedHost
{
    object? TableDescriptor(ushort databaseId, uint objectId);

    object InitializeRelation(object? descriptor, ushort databaseId, ushort secondaryDatabaseId, int columnSetId);
}

public readonly record struct SuserGeneratedColumns(bool SidStart, bool SidEnd, bool NameStart, bool NameEnd);

public static class TableDefineColumnChecks
{
    private const int MaximumRegularColumns = 1024;

    private const int MaximumColumnsWithColumnSet = 30000;

    private const uint MaximumTotalColumns = 500000;

    private const int TooManyColumns = 1702;

    private const int TooManyColumnsEver = 1714;

    private const int ClrTypeCode = 0xf0;

    private const int PeriodRequired = 13509;

    private const int RepeatedGeneratedColumn = 13733;

    private const int NoColumnSet = -1;

    public static bool ValidateColumnIdAndCount(
        TableDefineState state,
        TableDefineErrors errors,
        int regularColumns,
        int sparseColumns,
        int droppedColumns,
        string columnName)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(errors);
        if (regularColumns > MaximumRegularColumns)
        {
            var fits = (uint)(state.ColumnCount - droppedColumns) < MaximumRegularColumns;
            errors.Raise(fits, TooManyColumns, 1, columnName, state.TableName, MaximumRegularColumns);
            return false;
        }

        if ((uint)state.ColumnCount >= MaximumTotalColumns)
        {
            errors.Raise(true, TooManyColumnsEver, 1, state.TableName);
            return false;
        }

        if (sparseColumns <= 0)
        {
            return true;
        }

        var limit = state.ColumnSetId != NoColumnSet ? MaximumColumnsWithColumnSet : MaximumRegularColumns;
        if ((uint)(regularColumns + sparseColumns) <= (uint)limit)
        {
            return true;
        }

        var delay = (uint)(state.ColumnCount - droppedColumns) < (uint)limit;
        errors.Raise(delay, TooManyColumns, 2, columnName, state.TableName, limit);
        return false;
    }

    public static bool CheckColumnEncryptionKeys(
        TableDefineState state,
        IColumnKeyVersionHost host,
        IReadOnlyList<DefinedColumnEncryption> columns)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(columns);
        var databaseId = (state.Operation & TableOperations.UsesSecondaryDatabase) != 0
            ? state.SecondaryDatabaseId
            : state.DatabaseId;
        foreach (var column in columns)
        {
            if (column.KeyCheckExempt
                || !host.MetadataVersioningEnabled(databaseId)
                || (state.Operation & TableOperations.ChecksColumnKeyVersions) == 0
                || !column.Encrypted
                || column.SystemType == ClrTypeCode)
            {
                continue;
            }

            if (host.ColumnKeyCreateVersion(databaseId, column.ColumnKeyId) != column.ColumnKeyMetadataVersion)
            {
                return false;
            }
        }

        return true;
    }

    public static void ProcessTemporalGeneratedColumns<T>(T sidStart, T sidEnd, T nameStart, T nameEnd, Action<int, T> processColumn)
    {
        ArgumentNullException.ThrowIfNull(processColumn);
        processColumn(3, sidStart);
        processColumn(4, sidEnd);
        processColumn(5, nameStart);
        processColumn(6, nameEnd);
    }

    public static void ValidateTemporalGeneratedColumns(
        TableDefineState state,
        DdlStatementBinder binder,
        SuserGeneratedColumns added,
        Func<IDefinedRelation> existingRelation)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(existingRelation);
        if (!state.IsAlter)
        {
            if ((added.SidStart || added.SidEnd) && !state.HasSystemTimePeriod)
            {
                throw binder.Raise(PeriodRequired, 1);
            }

            return;
        }

        var relation = existingRelation();
        if (!added.SidStart && !added.SidEnd && !added.NameStart && !added.NameEnd)
        {
            return;
        }

        if (!state.HasSystemTimePeriod && !relation.HasTemporalSystemTimePeriod)
        {
            throw binder.Raise(PeriodRequired, 1);
        }

        CheckNotRepeated(binder, relation, added.SidStart, 3, "SUSER_SID START");
        CheckNotRepeated(binder, relation, added.SidEnd, 4, "SUSER_SID END");
        CheckNotRepeated(binder, relation, added.NameStart, 5, "SUSER_SNAME START");
        CheckNotRepeated(binder, relation, added.NameEnd, 6, "SUSER_SNAME END");
    }

    public static object? GetTableImedObject(TableDefineState state, ITableImedHost host)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(host);
        if (state.IsAlter && state.ObjectId == 0)
        {
            return null;
        }

        var descriptor = host.TableDescriptor(state.DatabaseId, state.ObjectId);
        var secondary = (state.Operation & TableOperations.UsesSecondaryDatabase) != 0
            ? state.SecondaryDatabaseId
            : (ushort)0;
        return host.InitializeRelation(descriptor, state.DatabaseId, secondary, state.ColumnSetId);
    }

    private static void CheckNotRepeated(DdlStatementBinder binder, IDefinedRelation relation, bool added, int kind, string keyword)
    {
        if (added && relation.GeneratedAlwaysColumnId(kind) != -1)
        {
            throw binder.Raise(RepeatedGeneratedColumn, 1, keyword);
        }
    }
}
