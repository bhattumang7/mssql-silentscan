using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public static class IndexHintResolution
{
    public const int IndexIdMissing = 307;

    public const int IndexNameMissing = 308;

    public const int XmlIndexInHint = 309;

    public const int ForceSeekColumnMismatch = 362;

    public const int ForceSeekOnSpecialIndex = 363;

    public const int ForceSeekTooManyColumns = 365;

    public const int ForceSeekOnColumnstore = 366;

    public const int DisabledIndexName = 315;

    public const int DisabledIndexId = 316;

    public const int RemoteIndexHint = 7377;

    public const int HintsBlockPlan = 8622;

    public const int SpatialIndexHintPosition = 12010;

    private const int ErrorSeverity = 16;

    private const int FatalSeverity = 25;

    private const ulong ForceSeekHint = 0x4000000;

    private const int HeapId = 0;

    private const int ClusteredId = 1;

    public static void Resolve(TableBinding table, IEqualityComparer<string> names, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(errors);
        if (table.Hints is not { Indexes.Count: > 0 } hints)
        {
            return;
        }

        if (table.Remote is not null)
        {
            errors.Report(new EngineError(RemoteIndexHint, ErrorSeverity, 1) { Line = (uint)table.ErrorLine });
            errors.Report(new EngineError(RemoteIndexHint, FatalSeverity, 1) { Line = (uint)table.ErrorLine });
            return;
        }

        var definition = Definition(table) ?? throw new NotSupportedException("index hints on a table source without a stored definition");
        var walk = new Walk(table, hints, definition, names, errors);
        foreach (var hint in hints.Indexes)
        {
            walk.Add(hint);
        }

        walk.Finish();
    }

    public static IndexHint? FirstHint(TableBinding table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.Hints is { Indexes.Count: > 0 } hints ? hints.Indexes[0] : null;
    }

    public static int IdOfName(TableBinding table, string name, IEqualityComparer<string> names)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(names);
        var definition = Definition(table) ?? throw new NotSupportedException("index ids of a table source without a stored definition");
        var index = definition.Indexes.FirstOrDefault(entry => entry.Name is { } own && names.Equals(own, name));
        return index is null ? -1 : StoredId(index);
    }

    public static int ColumnstoreId(TableBinding table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var definition = Definition(table) ?? throw new NotSupportedException("index ids of a table source without a stored definition");
        var index = definition.Indexes.FirstOrDefault(entry => entry.IsColumnstore);
        return index is null ? HeapId : StoredId(index);
    }

    public static void CheckSeekColumns(
        CatalogIndex index,
        IReadOnlyList<string> seekColumns,
        CatalogTable definition,
        IEqualityComparer<string> names,
        TableBinding table,
        IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(seekColumns);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(errors);
        var tableName = table.DisplayName;
        var line = (uint)table.ErrorLine;
        var indexName = index.Name ?? string.Empty;
        if (seekColumns.Count > index.KeyColumns.Count)
        {
            errors.Report(new EngineError(ForceSeekTooManyColumns, ErrorSeverity, 1, tableName, indexName) { Line = line });
        }

        string[] columns = [.. index.KeyColumns, .. index.IncludedColumns];
        for (var position = 0; position < seekColumns.Count; position++)
        {
            var seek = seekColumns[position];
            var known = definition.Columns.Any(column => names.Equals(column.Name, seek));
            if (known && position < columns.Length)
            {
                if (position >= index.KeyColumns.Count)
                {
                    errors.Report(new EngineError(ForceSeekTooManyColumns, ErrorSeverity, 1, tableName, indexName) { Line = line });
                }

                if (names.Equals(columns[position], seek))
                {
                    continue;
                }
            }

            errors.Report(new EngineError(ForceSeekColumnMismatch, ErrorSeverity, 1, seek, tableName, indexName) { Line = line });
            return;
        }
    }

    private static CatalogTable? Definition(TableBinding table) => (table.Found?.Relation as ScannedRelation)?.Table;

    private static int StoredId(CatalogIndex index) =>
        index.IndexId
        ?? (index.IsClustered ? ClusteredId : throw new NotSupportedException($"The scanned catalog has no index id for {index.Name}."));

    private sealed class Walk(
        TableBinding table,
        TableHintState hints,
        CatalogTable definition,
        IEqualityComparer<string> names,
        IEngineErrorSink errors)
    {
        private readonly List<object> chosen = [];

        private bool heapChosen;

        private bool spatialChosen;

        private int spatialPosition;

        private bool ForceSeek => (hints.EffectiveFlags & ForceSeekHint) != 0;

        private uint Line => (uint)table.ErrorLine;

        public void Add(IndexHint hint)
        {
            if (table.IsTriggerTable)
            {
                ReportMissing(hint);
            }

            if (hint.Name is { } name)
            {
                AddByName(hint, name);
            }
            else
            {
                AddById(hint.IndexId);
            }
        }

        public void Finish()
        {
            if (heapChosen && chosen.Count > 1)
            {
                Report(HintsBlockPlan, 2);
            }

            if (spatialChosen && spatialPosition != 0 && chosen.Count - 1 != spatialPosition)
            {
                Report(SpatialIndexHintPosition, 3);
            }
        }

        private void AddByName(IndexHint hint, string name)
        {
            var index = definition.Indexes.FirstOrDefault(entry => entry.Name is { } own && names.Equals(own, name));
            if (index is null)
            {
                ReportMissing(hint);
                return;
            }

            CheckSpecialSeek(index);
            if (index.IsXmlIndex)
            {
                Report(XmlIndexInHint, 1, name, table.DisplayName);
                return;
            }

            CheckColumnstoreSeek(index);
            if (index.IsDisabled)
            {
                Report(DisabledIndexName, 1, name, table.DisplayName);
                return;
            }

            if (index.IsSpatialIndex)
            {
                AddSpatial(index, 1);
                return;
            }

            if (!index.IsJsonIndex)
            {
                CheckColumns(index);
            }

            Include(index);
        }

        private void AddById(int id)
        {
            var index = Find(id);
            if (index is not null)
            {
                CheckSpecialSeek(index);
                CheckColumnstoreSeek(index);
            }

            if (id == HeapId)
            {
                CheckColumns(index);
                Include(HeapId);
                heapChosen = true;
                return;
            }

            if (index is null || index.IsXmlIndex)
            {
                Report(IndexIdMissing, 1, id, table.DisplayName);
                return;
            }

            if (index.IsDisabled)
            {
                Report(DisabledIndexId, 1, id, table.DisplayName);
                return;
            }

            if (index.IsSpatialIndex)
            {
                AddSpatial(index, 2);
                return;
            }

            if (!index.IsJsonIndex)
            {
                CheckColumns(index);
            }

            Include(index);
        }

        private CatalogIndex? Find(int id)
        {
            if (id == HeapId)
            {
                return null;
            }

            if (id == ClusteredId)
            {
                return definition.Indexes.FirstOrDefault(entry => entry.IsClustered);
            }

            var found = definition.Indexes.FirstOrDefault(entry => entry.IndexId == id);
            if (found is null && definition.Indexes.Any(index => !index.IsClustered && index.IndexId is null))
            {
                throw new NotSupportedException($"The scanned catalog has no index ids for {table.DisplayName}.");
            }

            return found;
        }

        private void CheckSpecialSeek(CatalogIndex index)
        {
            if ((index.IsSpatialIndex || index.IsJsonIndex) && hints.IndexHintCount > 0)
            {
                var kind = index.IsSpatialIndex ? "spatial index" : "JSON index";
                Report(ForceSeekOnSpecialIndex, 1, table.DisplayName, kind, index.Name ?? string.Empty);
            }
        }

        private void CheckColumnstoreSeek(CatalogIndex index)
        {
            if (index.IsColumnstore && (ForceSeek || hints.IndexHintCount > 0))
            {
                Report(ForceSeekOnColumnstore, 1, table.DisplayName, index.Name ?? string.Empty);
            }
        }

        private void CheckColumns(CatalogIndex? index)
        {
            if (hints.IndexHintCount > 0 && index is not null)
            {
                CheckSeekColumns(index, hints.SeekColumns, definition, names, table, errors);
            }
        }

        private void AddSpatial(CatalogIndex index, int state)
        {
            Include(index);
            if (spatialChosen)
            {
                Report(SpatialIndexHintPosition, state);
                return;
            }

            spatialChosen = true;
            spatialPosition = chosen.Count - 1;
        }

        private void Include(object item)
        {
            if (!chosen.Contains(item))
            {
                chosen.Add(item);
            }
        }

        private void ReportMissing(IndexHint hint)
        {
            if (hint.Name is { } name)
            {
                Report(IndexNameMissing, 1, name, table.DisplayName);
            }
            else
            {
                Report(IndexIdMissing, 1, hint.IndexId, table.DisplayName);
            }
        }

        private void Report(int number, int state, params object[] arguments) =>
            errors.Report(new EngineError(number, ErrorSeverity, state, arguments) { Line = Line });
    }
}
