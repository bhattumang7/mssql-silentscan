namespace SilentScan.Core.Optimizer.Ir;

public sealed record ColumnLoadContext(int Kind, byte Flags318, bool SkipsPersistedComputedExpansion);

public sealed record IndexHint(string? Name, int IndexId);

public sealed record ExtendedTableColumns(ValueReference? First, ValueReference? Third, ValueReference? Fourth);

public abstract class ColumnLookupSession
{
    public const string LocalServerLabel = "Local Server";

    public const int InvalidServerQualifierError = 7313;

    private static readonly HashSet<uint> QualifierTypeCodes =
    [
        TableObjectKinds.Synonym,
        TableObjectKinds.InlineFunction,
        TableObjectKinds.UserTable,
        TableObjectKinds.View,
        TableObjectKinds.SystemTable,
        TableObjectKinds.InternalTable,
    ];

    public required IEngineErrorSink Errors { get; init; }

    public required IEqualityComparer<string> CurrentDatabaseNames { get; init; }

    public required IEqualityComparer<string> Keywords { get; init; }

    public required IEqualityComparer<string> SystemColumnNames { get; init; }

    public required string ServerName { get; init; }

    public required ushort CurrentDatabaseId { get; init; }

    public required int CompatibilityLevel { get; init; }

    public required ColumnLoadContext LoadContext { get; init; }

    public bool IsInternalExecution { get; init; }

    public bool ReadNoticeDisabledBySetting { get; init; }

    public bool ReadNoticeDisabledByTrace { get; init; }

    public bool TracksCollationDependencies { get; init; }

    public bool HasPendingCollationChange { get; init; }

    public abstract ICatalogObject? FindQualifierObject(ObjectNameParts name, out uint number);

    public abstract IndexHint? FindIndexHint(TableBinding table);

    public abstract int ResolveIndexHintId(TableBinding table, string name);

    public abstract int ColumnstoreIndexId(TableBinding table);

    public abstract ValueReference ReferenceColumn(TableBinding table, int columnId);

    public abstract ValueReference? BaseColumn(TableBinding table, int ordinal);

    public abstract ValueReference? CachedColumn(TableBinding table, int ordinal);

    public abstract ValueReference BuildColumn(TableBinding table, ICatalogColumn column);

    public abstract void CheckColumnNameCollation(ColumnQualifier qualifier, int attribute, string name, ValueReference column);

    public bool NeedsCollationCheck => TracksCollationDependencies && HasPendingCollationChange;

    public bool SuppressesReadNotice => IsInternalExecution || ReadNoticeDisabledBySetting || ReadNoticeDisabledByTrace;

    public bool TryFindTableId(ObjectNameParts name, out uint databaseId, out uint objectId, out bool unresolvedHere, out uint number)
    {
        ArgumentNullException.ThrowIfNull(name);
        databaseId = 0;
        objectId = 0;
        unresolvedHere = false;
        number = 0;
        var lookedUp = name;
        if (name.Length(3) != 0)
        {
            if (!CurrentDatabaseNames.Equals(name.Server, ServerName))
            {
                unresolvedHere = true;
                return true;
            }

            if (name.Length(2) == 0 || name.Length(1) == 0)
            {
                Errors.Report(new EngineError(InvalidServerQualifierError, 16, 1, LocalServerLabel) { Line = 0 });
            }

            lookedUp = name with { Server = null };
        }

        if (name.IsTableVariable)
        {
            unresolvedHere = true;
            return true;
        }

        var found = FindQualifierObject(lookedUp, out number);
        if (found is null || !QualifierTypeCodes.Contains(found.Header.TypeCode))
        {
            return false;
        }

        databaseId = found.DatabaseId;
        objectId = found.ObjectId;
        return true;
    }
}
