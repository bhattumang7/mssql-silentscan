namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ObjectDropSwitches(
    bool IndexRepairEnabled,
    bool DwEngine,
    bool DwParquetTempTables,
    bool AlwaysRetireExtension,
    bool TraceFlag12507,
    bool NativeDrainFlag);

public readonly record struct LinkedObjectIds(uint? First, uint? Second);

public interface IDroppedTable : IDdlTargetTable
{
    bool IsLedger { get; }

    bool IsStretched { get; }

    bool IsExternalData { get; }

    IEnumerable<IDdlIndex> Indexes { get; }

    IEnumerable<LinkedObjectIds> LinkedObjects { get; }

    IEnumerable<IReleasableObject> ReleasableObjects { get; }

    IEnumerable<uint> DependentObjectIds { get; }

    IEnumerable<uint> SiblingObjectIds { get; }

    uint AuxiliaryObjectId { get; }

    ICompanionObjects? Companion { get; }
}

public interface IReleasableObject
{
    void Release();
}

public interface ICompanionObjects
{
    uint ObjectIdFor(int role);
}

public interface IDroppedModule
{
    byte OptionByte { get; }

    ulong Version { get; }
}

public interface IDropExtension
{
    void Retire();

    void Drop();
}

public interface IModuleFacet
{
    void Drop();
}

public interface IDropFacet
{
    IDropStep Detach();
}

public interface IDropStep
{
    void Commit();
}

public interface IDropCascade
{
    IDropCascadeStep Detach();
}

public interface IDropCascadeStep
{
    void Run(int argument);
}

public interface IDroppedObject
{
    uint DatabaseId { get; }

    uint ObjectId { get; }

    uint TypeCode { get; }

    uint SchemaId { get; }

    string Name { get; }

    IDroppedTable? Table { get; }

    IDroppedModule? NativeModule { get; }

    IDropExtension? Extension { get; }

    object? BoundTarget { get; }

    IModuleFacet? ModuleFacet { get; }

    IDropFacet? Facet(int rank);

    IDropCascade? Cascade { get; }
}

public interface IDropDatabase
{
    IDroppedObject? FindObject(uint objectId);

    object FindSchema(uint schemaId);
}

public abstract class ObjectDropHost
{
    public abstract IDropDatabase Database(uint databaseId);

    public abstract IndexDdlHost RowsetHost { get; }

    public abstract RowsetTransactionStamp CurrentStamp { get; }

    public abstract object? TransactionFor(uint databaseId);

    public abstract void PostIndexRepairCleanup(object transaction, uint databaseId, uint objectId, uint partition);

    public abstract void DropLedgerTable(IDroppedObject droppedObject, object schema, IDropDatabase database);

    public abstract bool StatementAllowsNativeDrop { get; }

    public abstract void MarkStatementNativeDrop();

    public abstract void DropMemoryTable(IDroppedObject droppedObject, int kind);

    public abstract void UnprovisionStretch(IDroppedObject droppedObject);

    public abstract void RecordDwTempTableDrop(IDroppedObject droppedObject);

    public abstract void RecordDwExternalDrop(IDropDatabase database, IDroppedTable table);

    public abstract void RecordDropEvent(IDroppedObject droppedObject);

    public abstract void DropNativeModule(uint databaseId, uint objectId, ulong version);

    public abstract void DrainBoundProcExecutions(object? boundTarget, uint objectId, bool flag);

    public abstract void InvalidateSecurityCaches(uint databaseId, int objectClass, uint objectId, object? transaction);
}

public sealed class ObjectDrop(ObjectDropHost host, ObjectDropSwitches switches, SpatialEscalationSwitches spatial)
{
    private const uint FirstRepairType = 0x2055;

    private const uint RepairTypeSpan = 1;

    private const byte MemoryOptimizedFlag = 4;

    private const byte NativeModuleFlag = 0x80;

    private const byte MemoryOptimizedStatusFlag = 0x20;

    private const int FirstCompanionRole = 0xdd;

    private const int SecondCompanionRole = 0xde;

    private const int FacetCount = 5;

    private const int SecurityObjectClass = 1;

    private const uint AllPartitions = 0xffffffff;

    private const uint ClusteredIndexId = 1;

    private const char TemporaryPrefix = '#';

    private static readonly int[] MemoryTableKinds = [0, 2, 3, 4];

    public void Drop(IDroppedObject droppedObject)
    {
        ArgumentNullException.ThrowIfNull(droppedObject);
        var objectId = droppedObject.ObjectId;
        var databaseId = droppedObject.DatabaseId;
        var table = droppedObject.Table;
        var module = droppedObject.NativeModule;
        var database = host.Database(databaseId);
        var typeCode = droppedObject.TypeCode;
        if (switches.IndexRepairEnabled && unchecked(typeCode - FirstRepairType) <= RepairTypeSpan)
        {
            var repairTransaction = host.TransactionFor(databaseId);
            if (repairTransaction is not null)
            {
                host.PostIndexRepairCleanup(repairTransaction, databaseId, objectId, AllPartitions);
            }
        }

        var name = droppedObject.Name;
        var temporary = name.Length != 0 && name[0] == TemporaryPrefix;
        var ledger = false;
        if (table is not null)
        {
            if (table.IsLedger)
            {
                var schema = database.FindSchema(droppedObject.SchemaId);
                host.DropLedgerTable(droppedObject, schema, database);
                ledger = true;
            }
            else
            {
                DropTable(droppedObject, table, database, databaseId, temporary);
            }
        }

        var native = false;
        if (module is not null)
        {
            native = (module.OptionByte & NativeModuleFlag) != 0;
            if (native)
            {
                RequireDropStatement();
                host.MarkStatementNativeDrop();
                host.DropNativeModule(databaseId, objectId, module.Version);
            }
        }

        var extension = droppedObject.Extension;
        if (extension is not null && (switches.AlwaysRetireExtension || switches.TraceFlag12507))
        {
            extension.Retire();
        }

        DropSubObjects(droppedObject, objectId, native, ledger);
        if (!temporary)
        {
            host.InvalidateSecurityCaches(databaseId, SecurityObjectClass, objectId, host.TransactionFor(databaseId));
        }
    }

    public void DropAllRowsetsForTable(IDroppedObject droppedObject)
    {
        ArgumentNullException.ThrowIfNull(droppedObject);
        host.RecordDropEvent(droppedObject);
        var table = droppedObject.Table ?? throw new InvalidOperationException("table interface missing");
        var rowsets = new IndexRowsetDrop(host.RowsetHost, table, IndexDdlState.Fresh(host.CurrentStamp), spatial);
        foreach (var index in table.Indexes)
        {
            if (index.IndexId == ClusteredIndexId && (table.TableFlags & MemoryOptimizedFlag) != 0)
            {
                if ((index.ReadStatus().Flags2 & MemoryOptimizedStatusFlag) == 0)
                {
                    throw new InvalidOperationException("memory optimized index without its status flag");
                }

                foreach (var kind in MemoryTableKinds)
                {
                    host.DropMemoryTable(droppedObject, kind);
                }
            }

            if (index.PartitionCount != 0)
            {
                rowsets.DropAllRowsets(index, null);
            }
        }
    }

    private void RequireDropStatement()
    {
        if (!host.StatementAllowsNativeDrop)
        {
            host.RowsetHost.Raise(new DdlRaisedError(12331, 16, 101, null, null));
        }
    }

    private void DropTable(IDroppedObject droppedObject, IDroppedTable table, IDropDatabase database, uint databaseId, bool temporary)
    {
        if ((table.TableFlags & MemoryOptimizedFlag) != 0 && !temporary)
        {
            RequireDropStatement();
            host.MarkStatementNativeDrop();
            host.DropMemoryTable(droppedObject, 1);
        }

        if (table.IsStretched)
        {
            host.UnprovisionStretch(droppedObject);
        }

        if (switches.DwEngine && switches.DwParquetTempTables && temporary && table.IsExternalData)
        {
            host.RecordDwTempTableDrop(droppedObject);
        }

        DropAllRowsetsForTable(droppedObject);

        foreach (var link in table.LinkedObjects)
        {
            var linkedId = link.First ?? link.Second;
            if (linkedId is { } id)
            {
                DropRowsetsIfFound(database, id);
            }
        }

        foreach (var releasable in table.ReleasableObjects)
        {
            releasable.Release();
        }

        foreach (var id in table.DependentObjectIds)
        {
            DropRowsetsIfFound(database, id);
        }

        foreach (var id in table.SiblingObjectIds)
        {
            DropRowsetsIfFound(host.Database(databaseId), id);
        }

        DropRowsetsIfFound(database, table.AuxiliaryObjectId);
        var companion = table.Companion;
        if (companion is not null)
        {
            DropCompanion(database, companion, FirstCompanionRole);
            DropCompanion(database, companion, SecondCompanionRole);
        }

        if (table.IsExternalData)
        {
            host.RecordDwExternalDrop(database, table);
        }
    }

    private void DropCompanion(IDropDatabase database, ICompanionObjects companion, int role)
    {
        var id = companion.ObjectIdFor(role);
        if (id == 0)
        {
            return;
        }

        var found = database.FindObject(id) ?? throw new InvalidOperationException("companion object missing");
        DropAllRowsetsForTable(found);
    }

    private void DropRowsetsIfFound(IDropDatabase database, uint objectId)
    {
        var found = database.FindObject(objectId);
        if (found is not null)
        {
            DropAllRowsetsForTable(found);
        }
    }

    private void DropSubObjects(IDroppedObject droppedObject, uint objectId, bool native, bool ledger)
    {
        var boundTarget = droppedObject.BoundTarget;
        var moduleFacet = droppedObject.ModuleFacet;
        if (moduleFacet is not null)
        {
            if (native)
            {
                host.DrainBoundProcExecutions(boundTarget, objectId, switches.NativeDrainFlag);
            }

            moduleFacet.Drop();
            return;
        }

        if (boundTarget is null)
        {
            if (!ledger)
            {
                RequireExtension(droppedObject).Drop();
            }

            return;
        }

        for (var rank = 0; rank < FacetCount; rank++)
        {
            if (droppedObject.Facet(rank) is { } facet)
            {
                facet.Detach().Commit();
                return;
            }
        }

        if (droppedObject.Cascade is { } cascade)
        {
            cascade.Detach().Run(0);
            RequireExtension(droppedObject).Drop();
        }
    }

    private static IDropExtension RequireExtension(IDroppedObject droppedObject) =>
        droppedObject.Extension ?? throw new InvalidOperationException("extension interface missing");
}
