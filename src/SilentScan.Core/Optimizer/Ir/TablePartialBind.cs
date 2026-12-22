namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct SynonymTarget(string QualifiedName, string ObjectName, int PartCount);

public readonly record struct TableVariableMatch(uint ObjectId, uint DatabaseId, bool FirstFlag, bool SecondFlag);

public interface IPartialBindSource
{
    ICatalogAccess Access { get; }

    bool SkipsDatabaseLookup { get; }

    bool NativelyCompiled { get; }

    bool InCreate { get; }

    ICatalogObject? ModuleObject { get; }

    ICatalogObject? Find(string qualifiedName);

    SynonymTarget TargetOfSynonym(string qualifiedName);

    TableVariableMatch FindTableVariable(string name);

    ICatalogObject? FindTableVariableObject(uint databaseId, uint objectId);

    void RegisterSynonymCopy(QueryBindState query, TableBinding copy);
}

public sealed partial class TableBinding
{
    public bool IsTableVariable { get; set; }

    public byte AttributeByte21D { get; set; }

    public bool VariableLookupFlag { get; set; }

    public string? SoleArgumentName { get; set; }
}

public sealed partial class QueryBindState
{
    public byte TableVariableFlags { get; set; }

    public bool SnapshotViewOptionFlag { get; set; }

    public IList<TableBinding> RegisteredSynonyms { get; } = [];
}

public static class TablePartialBind
{
    public const int ObjectNotFound = 208;

    public const int SynonymTargetInvalid = 5313;

    public const int SynonymChaining = 470;

    public const int MustDeclareTableVariable = 1087;

    public const int ServiceQueueThroughSynonym = 4135;

    public const int SnapshotViewWithNoExpand = 4525;

    public const int SnapshotViewIsolationHint = 4526;

    public const int NativeModuleNeedsMemoryOptimized = 10775;

    public const int ForceSeekWithForceScan = 10746;

    public const int ForceScanWithIndexHint = 10747;

    public const int ForceSeekWithSeveralIndexes = 10750;

    private const int ErrorSeverity = 16;

    private const int HintConflictSeverity = 15;

    private const int FatalSeverity = 25;

    private const int WrongObjectState = 0xe0;

    private const int MissingVariableDatabaseState = 0xde;

    private const int MissingVariableObjectState = 0xdf;

    private const ulong SnapshotHint = 0x80;

    private const ulong NoExpandHint = 0x4000;

    private const ulong SnapshotViewAddedHints = 0x4200;

    private const ulong IsolationHints = 0x8003c2;

    private const ulong ForceSeekHint = 0x40000000;

    private const ulong ForceScanHint = 0x4000000;

    private const byte MayDeclareScopeBit = 0x20;

    private const byte TableValuedParameterBit = 1;

    private const byte VariableUsedFlag = 1;

    private const byte ParameterUsedFlag = 2;

    private const byte MemoryOptimizedUsedFlag = 1;

    private const byte VariableLookupUsedFlag = 1;

    private const byte PeriodBits = 6;

    private const byte PeriodUsedFlag = 0x80;

    private const byte SystemViewFlag = 0x80;

    private const byte SwitchedTableFlag = 0x40;

    private const byte SwitchedTableBit = 0x40;

    private const uint InformationSchemaId = 3;

    public static bool Bind(
        TableBinding table,
        string qualifiedName,
        QueryBindState query,
        IPartialBindSource source,
        IEngineErrorSink errors,
        out string boundName)
    {
        ArgumentNullException.ThrowIfNull(table);
        return Bind(table, qualifiedName, table.SoleArgumentName, query, source, errors, out boundName);
    }

    public static void MergeAddedHints(TableBinding table, ulong added, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(errors);
        if (table.Hints is not { } hints)
        {
            table.Hints = new TableHintState { ParsedFlags = added, EffectiveFlags = added };
            return;
        }

        hints.EffectiveFlags |= added;
        hints.ParsedFlags |= added;
        if (hints.IndexHintTail == 0)
        {
            hints.IndexHintWord = 0;
        }

        CheckMergedHints(hints, errors);
    }

    public static void CheckMergedHints(TableHintState hints, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(hints);
        ArgumentNullException.ThrowIfNull(errors);
        var forceSeek = (hints.EffectiveFlags & ForceSeekHint) != 0;
        var number = 0;
        if (forceSeek && hints.IndexHintWord != hints.IndexHintTail)
        {
            number = ForceSeekWithSeveralIndexes;
        }
        else if ((hints.EffectiveFlags & (ForceSeekHint | ForceScanHint)) == (ForceSeekHint | ForceScanHint))
        {
            number = ForceSeekWithForceScan;
        }
        else if (hints.IndexHintCount > 0 && (hints.EffectiveFlags & ForceScanHint) != 0)
        {
            number = ForceScanWithIndexHint;
        }
        else if (hints.IndexHintCount > 0 && forceSeek)
        {
            number = ForceSeekWithForceScan;
        }

        if (number != 0)
        {
            errors.Report(new EngineError(number, HintConflictSeverity, 1));
        }
    }

    private static bool Bind(
        TableBinding table,
        string qualifiedName,
        string? argument,
        QueryBindState query,
        IPartialBindSource source,
        IEngineErrorSink errors,
        out string boundName)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(qualifiedName);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(errors);
        boundName = qualifiedName;
        if (table.BulkInsertTarget)
        {
            return true;
        }

        var memoryOptimized = false;
        var checksSnapshot = false;
        if (table.Found is null || table.ScopeDeclared)
        {
            checksSnapshot = true;
            if (table.IsTableVariable)
            {
                if (!BindTableVariable(table, qualifiedName, query, source, errors))
                {
                    return false;
                }
            }
            else if (!Resolve(table, qualifiedName, query, source, errors, out memoryOptimized))
            {
                return false;
            }
        }

        if (checksSnapshot && !RefusesSnapshotHint(table, memoryOptimized, errors))
        {
            return false;
        }

        if (!IsBindableType(table))
        {
            RaiseBadTable(table, qualifiedName, WrongObjectState, errors);
            return false;
        }

        AddArgumentHint(table, argument, errors);
        MarkQuery(table, query);
        if (!CheckSnapshotView(table, qualifiedName, query, errors) || !CheckNoExpand(table, qualifiedName, errors))
        {
            return false;
        }

        if (table.TypeCode == TableObjectKinds.ServiceQueue && table.IsBoundViaSynonym)
        {
            errors.Report(new EngineError(ServiceQueueThroughSynonym, ErrorSeverity, 1, qualifiedName));
            errors.Report(new EngineError(ServiceQueueThroughSynonym, FatalSeverity, 1, qualifiedName));
        }

        return table.TypeCode != TableObjectKinds.Synonym
            || FollowSynonym(table, qualifiedName, query, source, errors, out boundName);
    }

    private static bool Resolve(
        TableBinding table,
        string qualifiedName,
        QueryBindState query,
        IPartialBindSource source,
        IEngineErrorSink errors,
        out bool memoryOptimized)
    {
        memoryOptimized = false;
        var found = source.Find(qualifiedName);
        if (found is null)
        {
            var objectName = qualifiedName[(qualifiedName.LastIndexOf('.') + 1)..];
            RaiseBadTable(table, qualifiedName, objectName.StartsWith('#') ? 0 : 1, errors);
            return false;
        }

        if (found.Relation is { } relation)
        {
            var attributes = relation.Attributes;
            var type = unchecked((ushort)found.Header.TypeCode);
            memoryOptimized = (attributes.Byte23 & TableBinding.MemoryOptimizedBit) != 0;
            if (source.NativelyCompiled
                && !memoryOptimized
                && !(type == TableObjectKinds.InlineFunction && found.IsNativelyCompiledModule))
            {
                errors.Report(new EngineError(NativeModuleNeedsMemoryOptimized, ErrorSeverity, 1, qualifiedName));
                return false;
            }

            if (memoryOptimized)
            {
                query.SecurityFlags |= MemoryOptimizedUsedFlag;
                if (!TableReferenceCalleeChecks.CheckMemoryOptimizedHints(table.Hints, unchecked((int)found.DatabaseId), false, errors))
                {
                    return false;
                }
            }

            if ((attributes.Byte28 & PeriodBits) != 0)
            {
                query.SecurityFlags |= PeriodUsedFlag;
            }
        }

        Attach(table, source, found);
        return true;
    }

    private static bool BindTableVariable(
        TableBinding table,
        string qualifiedName,
        QueryBindState query,
        IPartialBindSource source,
        IEngineErrorSink errors)
    {
        ICatalogObject? found;
        if (table.ScopeDeclared && !source.InCreate)
        {
            found = source.ModuleObject;
        }
        else
        {
            var match = source.FindTableVariable(qualifiedName);
            var mayDeclareScope = (table.AttributeByte21D & MayDeclareScopeBit) != 0;
            if (match.ObjectId == 0 || (!mayDeclareScope && match.FirstFlag))
            {
                errors.Report(new EngineError(MustDeclareTableVariable, ErrorSeverity, 1, qualifiedName));
            }

            if (mayDeclareScope && match.FirstFlag)
            {
                table.ScopeDeclared = true;
            }

            table.VariableLookupFlag = match.SecondFlag;
            if (match.SecondFlag)
            {
                query.SecurityFlags |= VariableLookupUsedFlag;
            }

            if (source.Access.Find(unchecked((int)match.DatabaseId)) is null)
            {
                RaiseBadTable(table, qualifiedName, MissingVariableDatabaseState, errors);
                return false;
            }

            found = source.FindTableVariableObject(match.DatabaseId, match.ObjectId);
            if (found is null)
            {
                RaiseBadTable(table, qualifiedName, MissingVariableObjectState, errors);
                return false;
            }
        }

        query.TableVariableFlags |= VariableUsedFlag;
        if ((table.AttributeByte21D & TableValuedParameterBit) != 0)
        {
            query.TableVariableFlags |= ParameterUsedFlag;
        }

        Attach(table, source, found);
        return true;
    }

    private static void Attach(TableBinding table, IPartialBindSource source, ICatalogObject? found) =>
        CatalogObjectAttach.Attach(
            table, source.Access, found, source.SkipsDatabaseLookup, _ => throw new NotSupportedException("ledger column id"));

    private static void RaiseBadTable(TableBinding table, string qualifiedName, int state, IEngineErrorSink errors) =>
        errors.Report(new EngineError(
            table.IsBoundViaSynonym ? SynonymTargetInvalid : ObjectNotFound, ErrorSeverity, state, qualifiedName));

    private static bool RefusesSnapshotHint(TableBinding table, bool memoryOptimized, IEngineErrorSink errors)
    {
        if (memoryOptimized
            || table.TypeCode is TableObjectKinds.View or TableObjectKinds.InlineFunction or TableObjectKinds.Synonym
            || (table.EffectiveHintFlags & SnapshotHint) == 0)
        {
            return true;
        }

        errors.Report(new EngineError(TableReferenceBinding.SnapshotOnNonHekaton, ErrorSeverity, 1));
        return false;
    }

    private static bool IsBindableType(TableBinding table) =>
        table.ScopeDeclared
        || table.TypeCode is TableObjectKinds.UserTable or TableObjectKinds.ExternalTable or TableObjectKinds.InternalTable
            or TableObjectKinds.SystemTable or TableObjectKinds.View or TableObjectKinds.MultiStatementFunction
            or TableObjectKinds.ClrFunction or TableObjectKinds.InlineFunction or TableObjectKinds.Synonym
            or TableObjectKinds.TableType or TableObjectKinds.ServiceQueue;

    private static void AddArgumentHint(TableBinding table, string? argument, IEngineErrorSink errors)
    {
        var accepts = table.ScopeDeclared
            || table.TypeCode is TableObjectKinds.UserTable or TableObjectKinds.ExternalTable
                or TableObjectKinds.InternalTable or TableObjectKinds.SystemTable or TableObjectKinds.View;
        if (accepts && StringComparer.OrdinalIgnoreCase.Equals(argument, "noexpand"))
        {
            MergeAddedHints(table, NoExpandHint, errors);
        }
    }

    private static void MarkQuery(TableBinding table, QueryBindState query)
    {
        if (table.TypeCode == TableObjectKinds.View && unchecked(table.SchemaId - InformationSchemaId) <= 1)
        {
            query.ReferenceFlags |= SystemViewFlag;
        }

        if ((table.AttributeByte21E & SwitchedTableBit) != 0)
        {
            query.ReferenceFlags |= SwitchedTableFlag;
        }
    }

    private static bool CheckSnapshotView(TableBinding table, string qualifiedName, QueryBindState query, IEngineErrorSink errors)
    {
        if (table.TypeCode != TableObjectKinds.View || table.Found?.Relation is not { IsSnapshotView: true } relation)
        {
            return true;
        }

        var refreshed = relation.IsRefreshedSnapshotView;
        var noExpand = (table.EffectiveHintFlags & NoExpandHint) != 0;
        if (!refreshed && noExpand)
        {
            errors.Report(new EngineError(SnapshotViewWithNoExpand, ErrorSeverity, 1, qualifiedName));
            return false;
        }

        if (query.SnapshotViewOptionFlag && !noExpand)
        {
            return true;
        }

        if ((table.EffectiveHintFlags & IsolationHints) != 0)
        {
            errors.Report(new EngineError(SnapshotViewIsolationHint, ErrorSeverity, 1, qualifiedName));
            return false;
        }

        if (refreshed)
        {
            MergeAddedHints(table, SnapshotViewAddedHints, errors);
        }

        return true;
    }

    private static bool CheckNoExpand(TableBinding table, string qualifiedName, IEngineErrorSink errors)
    {
        if ((table.EffectiveHintFlags & NoExpandHint) == 0
            || (table.Found is not null && table.IndexedViewFlag)
            || table.TypeCode == TableObjectKinds.Synonym)
        {
            return true;
        }

        errors.Report(new EngineError(TableReferenceBinding.NoExpandOnNonIndexedView, ErrorSeverity, 2, qualifiedName));
        return false;
    }

    private static bool FollowSynonym(
        TableBinding table,
        string qualifiedName,
        QueryBindState query,
        IPartialBindSource source,
        IEngineErrorSink errors,
        out string boundName)
    {
        boundName = qualifiedName;
        if (table.Enclosing is { TypeCode: TableObjectKinds.Synonym })
        {
            errors.Report(new EngineError(SynonymChaining, ErrorSeverity, 1, qualifiedName));
            errors.Report(new EngineError(SynonymChaining, FatalSeverity, 1, qualifiedName));
            return false;
        }

        var target = source.TargetOfSynonym(qualifiedName);
        var copy = table.Copy();
        table.Enclosing = copy;
        source.RegisterSynonymCopy(query, copy);
        table.DisplayName = target.ObjectName;
        table.ReferenceName = new BindName(target.ObjectName, target.PartCount);
        Attach(table, source, null);
        table.Remote = null;
        return Bind(table, target.QualifiedName, null, query, source, errors, out boundName);
    }
}
