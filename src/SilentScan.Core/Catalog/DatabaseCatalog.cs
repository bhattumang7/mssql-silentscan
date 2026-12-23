using SilentScan.Core.Common;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Catalog;

public sealed record ProcedureParameterInfo(string Name, SqlType? Type, bool IsOutput, string? TableTypeQualifiedName = null);

public sealed class DatabaseCatalog
{
    private StringComparer _identifierComparer = StringComparer.OrdinalIgnoreCase;

    private Dictionary<string, CatalogTable> _tablesByQualifiedName;

    private Dictionary<string, CatalogTable>? _scriptTablesByScopedName;

    private IReadOnlyDictionary<string, IReadOnlyList<string>>? _callerScopesByCalleeScope;

    internal System.Collections.Concurrent.ConcurrentDictionary<(string SourcePath, string Sql, bool QuotedIdentifiers, int? CompatibilityLevel), Parsing.SqlParseResult> ParsedTexts { get; } = new();

    public void SetCallerScopes(IReadOnlyDictionary<string, IReadOnlyList<string>> callerScopesByCalleeScope) =>
        _callerScopesByCalleeScope = callerScopesByCalleeScope;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<SqlType?>> _procedureResultColumns = new(StringComparer.OrdinalIgnoreCase);

    public void SetProcedureResultColumns(string qualifiedName, IReadOnlyList<SqlType?> columnTypes) =>
        _procedureResultColumns[qualifiedName] = columnTypes;

    public bool TryGetProcedureResultColumns(string qualifiedName, out IReadOnlyList<SqlType?> columnTypes)
    {
        columnTypes = [];
        return !SystemProcedureShadowing.Shadows(qualifiedName)
            && _procedureResultColumns.TryGetValue(qualifiedName, out columnTypes!);
    }

    private CatalogTable? FindThroughCallers(string qualifiedName, string scope)
    {
        if (_callerScopesByCalleeScope is not { } callerScopes || !SchemaObjectNameHelper.IsLocalTempName(qualifiedName))
        {
            return null;
        }

        var visited = new HashSet<string>(_identifierComparer) { scope };
        var frontier = new List<string> { scope };
        CatalogTable? resolved = null;
        while (frontier.Count > 0)
        {
            var next = new List<string>();
            foreach (var current in frontier)
            {
                if (!callerScopes.TryGetValue(current, out var callers))
                {
                    continue;
                }

                if (!TryVisitCallers(qualifiedName, callers, visited, next, ref resolved))
                {
                    return null;
                }
            }

            frontier = next;
        }

        return resolved;
    }

    private bool TryVisitCallers(string qualifiedName, IEnumerable<string> callers, HashSet<string> visited, List<string> next, ref CatalogTable? resolved)
    {
        foreach (var caller in callers)
        {
            if (!visited.Add(caller))
            {
                continue;
            }

            if (FindScopedOnly(qualifiedName, caller) is not { } candidate)
            {
                next.Add(caller);
                continue;
            }

            if (resolved is not null && !resolved.HasSameShapeAs(candidate))
            {
                return false;
            }

            resolved ??= candidate;
        }

        return true;
    }

    private CatalogTable? FindScopedOnly(string qualifiedName, string scope)
    {
        var key = Key(qualifiedName, scope);
        if (_scriptTablesByScopedName is not null && _scriptTablesByScopedName.TryGetValue(key, out var scriptScoped))
        {
            return scriptScoped;
        }

        return _tablesByQualifiedName.GetValueOrDefault(key);
    }

    private Dictionary<string, SqlType> _typeAliasesByQualifiedName;

    private Dictionary<string, SqlType?> _scalarFunctionReturnTypesByQualifiedName;

    private Dictionary<string, SqlType> _sequenceTypesByQualifiedName;

    private Dictionary<string, TableValuedFunctionKind> _tableValuedFunctionKindsByQualifiedName;

    private Dictionary<string, ScalarUdfInfo> _scalarUdfInfoByQualifiedName;

    private readonly List<SchemaExpressionReference> _schemaExpressions = [];

    private readonly List<ForeignKeyRelationship> _foreignKeys = [];

    private readonly List<CatalogCheckConstraint> _checkConstraints = [];
    private readonly List<CatalogTriggerEvent> _triggerEvents = [];
    private readonly List<CatalogDropSchemaEvent> _dropSchemaEvents = [];
    private readonly List<CatalogDropRoleEvent> _dropRoleEvents = [];
    private readonly List<CatalogAlterTableRebuildEvent> _alterTableRebuildEvents = [];
    private readonly List<CatalogAlterIndexAllRebuildEvent> _alterIndexAllRebuildEvents = [];
    private readonly List<CatalogDropIndexOnlineEvent> _dropIndexOnlineEvents = [];

    private readonly List<CatalogSecurityPredicate> _securityPredicates = [];

    private readonly List<TemporalTablePair> _temporalTablePairs = [];

    private readonly Dictionary<(string SchemeName, int PartitionNumber), string> _partitionFilegroupsBySchemeAndNumber = [];

    private Dictionary<string, IReadOnlyList<CatalogIndex>> _indexedViewIndexesByQualifiedName;

    private Dictionary<string, CatalogTable> _indexedViewRowsetsByQualifiedName;

    private Dictionary<string, List<string>> _indexedViewsByBaseTableQualifiedName;

    private Dictionary<string, IReadOnlyList<string>> _viewCompiledColumnsByQualifiedName;

    private Dictionary<string, string> _viewDefinitionTextByQualifiedName;

    private Dictionary<string, string> _tvfDefinitionTextByQualifiedName;

    private Dictionary<string, PartitionFunctionSignature> _partitionFunctionSignatureBySchemeName;

    private Dictionary<string, bool> _moduleUsesQuotedIdentifierByQualifiedName;

    private Dictionary<string, bool> _moduleUsesAnsiNullsByQualifiedName;




    private Dictionary<string, string> _synonymTargetsByQualifiedName;

    private Dictionary<string, IReadOnlyList<ProcedureParameterInfo>> _procedureParametersByQualifiedName;

    private Dictionary<string, bool> _columnMasterKeyEnclaveSupportByName;

    private Dictionary<string, IReadOnlyList<string>> _columnEncryptionKeyMasterKeysByName;

    private HashSet<string> _msShippedObjectNames;

    private HashSet<string> _clrUserDefinedTypeNames;
    private HashSet<string> _clrTableFunctionsReadingData;
    private HashSet<string> _tablesTrackedWithoutColumns;

    private const int MaxSynonymHops = 8;

    public DatabaseCatalog()
    {
        _tablesByQualifiedName = new(_identifierComparer);
        _typeAliasesByQualifiedName = new(_identifierComparer);
        _scalarFunctionReturnTypesByQualifiedName = new(_identifierComparer);
        _sequenceTypesByQualifiedName = new(_identifierComparer);
        _tableValuedFunctionKindsByQualifiedName = new(_identifierComparer);
        _scalarUdfInfoByQualifiedName = new(_identifierComparer);
        _indexedViewIndexesByQualifiedName = new(_identifierComparer);
        _indexedViewRowsetsByQualifiedName = new(_identifierComparer);
        _indexedViewsByBaseTableQualifiedName = new(_identifierComparer);
        _viewCompiledColumnsByQualifiedName = new(_identifierComparer);
        _viewDefinitionTextByQualifiedName = new(_identifierComparer);
        _tvfDefinitionTextByQualifiedName = new(_identifierComparer);
        _partitionFunctionSignatureBySchemeName = new(_identifierComparer);
        _moduleUsesQuotedIdentifierByQualifiedName = new(_identifierComparer);
        _moduleUsesAnsiNullsByQualifiedName = new(_identifierComparer);
        _synonymTargetsByQualifiedName = new(_identifierComparer);
        _procedureParametersByQualifiedName = new(_identifierComparer);
        _columnMasterKeyEnclaveSupportByName = new(_identifierComparer);
        _columnEncryptionKeyMasterKeysByName = new(_identifierComparer);
        _msShippedObjectNames = new(_identifierComparer);
        _clrUserDefinedTypeNames = new(_identifierComparer);
        _clrTableFunctionsReadingData = new(_identifierComparer);
        _tablesTrackedWithoutColumns = new(_identifierComparer);
    }

    public StringComparer IdentifierComparer => _identifierComparer;

    public IReadOnlyCollection<CatalogTable> Tables => _tablesByQualifiedName.Values;

    public IReadOnlyDictionary<string, SqlType> TypeAliases => _typeAliasesByQualifiedName;

    public void AddTypeAlias(string qualifiedName, SqlType underlyingType) =>
        _typeAliasesByQualifiedName[qualifiedName] = underlyingType;

    public void AddScalarFunctionReturnType(string qualifiedName, SqlType? returnType) =>
        _scalarFunctionReturnTypesByQualifiedName[qualifiedName] = returnType;

    public void AddSequenceType(string qualifiedName, SqlType type) =>
        _sequenceTypesByQualifiedName[qualifiedName] = type;

    public void RemoveSequenceType(string qualifiedName) =>
        _sequenceTypesByQualifiedName.Remove(qualifiedName);

    public bool TryGetSequenceType(string qualifiedName, out SqlType type) =>
        _sequenceTypesByQualifiedName.TryGetValue(qualifiedName, out type!);

    public void RemoveScalarFunctionReturnType(string qualifiedName) =>
        _scalarFunctionReturnTypesByQualifiedName.Remove(qualifiedName);

    public bool TryGetScalarFunctionReturnType(string qualifiedName, out SqlType? returnType) =>
        _scalarFunctionReturnTypesByQualifiedName.TryGetValue(qualifiedName, out returnType);

    public void AddTableTrackedWithoutColumns(string qualifiedName) => _tablesTrackedWithoutColumns.Add(qualifiedName);

    public bool IsTrackedWithoutColumns(string qualifiedName) => _tablesTrackedWithoutColumns.Contains(qualifiedName);

    public void AddClrTableFunctionDataAccess(string qualifiedName) => _clrTableFunctionsReadingData.Add(qualifiedName);

    public bool ClrTableFunctionReadsData(string qualifiedName) => _clrTableFunctionsReadingData.Contains(qualifiedName);

    public void AddTableValuedFunctionKind(string qualifiedName, TableValuedFunctionKind kind) =>
        _tableValuedFunctionKindsByQualifiedName[qualifiedName] = kind;

    public void RemoveTableValuedFunctionKind(string qualifiedName) =>
        _tableValuedFunctionKindsByQualifiedName.Remove(qualifiedName);

    public bool TryGetTableValuedFunctionKind(string qualifiedName, out TableValuedFunctionKind kind) =>
        _tableValuedFunctionKindsByQualifiedName.TryGetValue(qualifiedName, out kind);

    public void AddScalarUdfInfo(string qualifiedName, ScalarUdfInfo info) =>
        _scalarUdfInfoByQualifiedName[qualifiedName] = info;

    public void RemoveScalarUdfInfo(string qualifiedName) =>
        _scalarUdfInfoByQualifiedName.Remove(qualifiedName);

    public bool TryGetScalarUdfInfo(string qualifiedName, out ScalarUdfInfo? info) =>
        _scalarUdfInfoByQualifiedName.TryGetValue(qualifiedName, out info);

    public void AddSchemaExpression(SchemaExpressionReference reference) => _schemaExpressions.Add(reference);

    public IReadOnlyList<SchemaExpressionReference> SchemaExpressions => _schemaExpressions;

    public void AddForeignKey(ForeignKeyRelationship relationship) => _foreignKeys.Add(relationship);

    public IReadOnlyList<ForeignKeyRelationship> ForeignKeys => _foreignKeys;

    public void AddCheckConstraint(CatalogCheckConstraint constraint) => _checkConstraints.Add(constraint);

    public IReadOnlyList<CatalogCheckConstraint> CheckConstraints => _checkConstraints;

    private readonly List<CatalogSelectiveXmlPath> _selectiveXmlPaths = [];

    public void AddSelectiveXmlPath(CatalogSelectiveXmlPath path) => _selectiveXmlPaths.Add(path);

    public IReadOnlyList<CatalogSelectiveXmlPath> SelectiveXmlPaths => _selectiveXmlPaths;

    public void AddSecurityPredicate(CatalogSecurityPredicate predicate) => _securityPredicates.Add(predicate);

    public IReadOnlyList<CatalogSecurityPredicate> SecurityPredicates => _securityPredicates;

    public void AddTriggerEvent(CatalogTriggerEvent triggerEvent) => _triggerEvents.Add(triggerEvent);

    public IReadOnlyList<CatalogTriggerEvent> TriggerEvents => _triggerEvents;

    public void AddDropSchemaEvent(CatalogDropSchemaEvent dropSchemaEvent) => _dropSchemaEvents.Add(dropSchemaEvent);

    public IReadOnlyList<CatalogDropSchemaEvent> DropSchemaEvents => _dropSchemaEvents;

    public void AddDropRoleEvent(CatalogDropRoleEvent dropRoleEvent) => _dropRoleEvents.Add(dropRoleEvent);

    public IReadOnlyList<CatalogDropRoleEvent> DropRoleEvents => _dropRoleEvents;

    public void AddAlterTableRebuildEvent(CatalogAlterTableRebuildEvent alterTableRebuildEvent) => _alterTableRebuildEvents.Add(alterTableRebuildEvent);

    public IReadOnlyList<CatalogAlterTableRebuildEvent> AlterTableRebuildEvents => _alterTableRebuildEvents;

    public void AddAlterIndexAllRebuildEvent(CatalogAlterIndexAllRebuildEvent alterIndexAllRebuildEvent) => _alterIndexAllRebuildEvents.Add(alterIndexAllRebuildEvent);

    public IReadOnlyList<CatalogAlterIndexAllRebuildEvent> AlterIndexAllRebuildEvents => _alterIndexAllRebuildEvents;

    public void AddDropIndexOnlineEvent(CatalogDropIndexOnlineEvent dropIndexOnlineEvent) => _dropIndexOnlineEvents.Add(dropIndexOnlineEvent);

    public IReadOnlyList<CatalogDropIndexOnlineEvent> DropIndexOnlineEvents => _dropIndexOnlineEvents;

    public bool SchemaOwnsAnyKnownObject(string schemaName)
    {
        if (_tablesByQualifiedName.Values.Any(t => t.SchemaName is { } s && _identifierComparer.Equals(s, schemaName)))
        {
            return true;
        }

        return AnyQualifiedNameInSchema(_procedureParametersByQualifiedName.Keys, schemaName)
            || AnyQualifiedNameInSchema(_scalarFunctionReturnTypesByQualifiedName.Keys, schemaName)
            || AnyQualifiedNameInSchema(_tableValuedFunctionKindsByQualifiedName.Keys, schemaName)
            || AnyQualifiedNameInSchema(_viewDefinitionTextByQualifiedName.Keys, schemaName)
            || AnyQualifiedNameInSchema(_synonymTargetsByQualifiedName.Keys, schemaName);
    }

    private bool AnyQualifiedNameInSchema(IEnumerable<string> qualifiedNames, string schemaName) =>
        qualifiedNames.Any(name =>
        {
            var separator = name.IndexOf('.');
            return separator >= 0 && _identifierComparer.Equals(name[..separator], schemaName);
        });

    public void AddTemporalTablePair(TemporalTablePair pair) => _temporalTablePairs.Add(pair);

    public IReadOnlyList<TemporalTablePair> TemporalTablePairs => _temporalTablePairs;

    public void AddPartitionFilegroup(string schemeName, int partitionNumber, string filegroupName) =>
        _partitionFilegroupsBySchemeAndNumber[(schemeName.ToUpperInvariant(), partitionNumber)] = filegroupName;

    public string? FindPartitionFilegroup(string schemeName, int partitionNumber) =>
        _partitionFilegroupsBySchemeAndNumber.GetValueOrDefault((schemeName.ToUpperInvariant(), partitionNumber));

    public void AddIndexedView(string qualifiedName, IReadOnlyList<CatalogIndex> indexes) =>
        _indexedViewIndexesByQualifiedName[qualifiedName] = indexes;

    public void AddIndexedViewRowset(CatalogTable rowset) =>
        _indexedViewRowsetsByQualifiedName[rowset.QualifiedName] = rowset;

    public bool IsIndexedView(string qualifiedName) => _indexedViewIndexesByQualifiedName.ContainsKey(qualifiedName);

    public bool TryGetIndexedViewIndexes(string qualifiedName, out IReadOnlyList<CatalogIndex> indexes) =>
        _indexedViewIndexesByQualifiedName.TryGetValue(qualifiedName, out indexes!);

    public void AddIndexedViewBaseTables(string viewQualifiedName, IReadOnlyList<string> baseTableQualifiedNames)
    {
        foreach (var baseTableQualifiedName in baseTableQualifiedNames)
        {
            if (!_indexedViewsByBaseTableQualifiedName.TryGetValue(baseTableQualifiedName, out var views))
            {
                views = [];
                _indexedViewsByBaseTableQualifiedName[baseTableQualifiedName] = views;
            }

            if (!views.Contains(viewQualifiedName, _identifierComparer))
            {
                views.Add(viewQualifiedName);
            }
        }
    }

    public IReadOnlyList<string> GetIndexedViewsReferencing(string tableQualifiedName) =>
        _indexedViewsByBaseTableQualifiedName.TryGetValue(tableQualifiedName, out var views) ? views : [];

    public void AddViewCompiledColumns(string qualifiedName, IReadOnlyList<string> columnNames) =>
        _viewCompiledColumnsByQualifiedName[qualifiedName] = columnNames;

    public bool TryGetViewCompiledColumns(string qualifiedName, out IReadOnlyList<string> columnNames) =>
        _viewCompiledColumnsByQualifiedName.TryGetValue(qualifiedName, out columnNames!);

    private readonly Dictionary<string, IReadOnlyList<CatalogColumn>> viewStoredColumns = new(StringComparer.OrdinalIgnoreCase);

    public void AddViewStoredColumns(string qualifiedName, IReadOnlyList<CatalogColumn> columns) =>
        viewStoredColumns[qualifiedName] = columns;

    public bool TryGetViewStoredColumns(string qualifiedName, out IReadOnlyList<CatalogColumn> columns) =>
        viewStoredColumns.TryGetValue(qualifiedName, out columns!);

    public void AddViewDefinitionText(string qualifiedName, string definitionText) =>
        _viewDefinitionTextByQualifiedName[qualifiedName] = definitionText;

    public bool TryGetViewDefinitionText(string qualifiedName, out string definitionText) =>
        _viewDefinitionTextByQualifiedName.TryGetValue(qualifiedName, out definitionText!);

    public void AddTableValuedFunctionDefinitionText(string qualifiedName, string definitionText) =>
        _tvfDefinitionTextByQualifiedName[qualifiedName] = definitionText;

    public bool TryGetTableValuedFunctionDefinitionText(string qualifiedName, out string definitionText) =>
        _tvfDefinitionTextByQualifiedName.TryGetValue(qualifiedName, out definitionText!);

    public void AddPartitionFunctionSignature(string schemeName, PartitionFunctionSignature signature) =>
        _partitionFunctionSignatureBySchemeName[schemeName] = signature;

    public bool TryGetPartitionFunctionSignature(string schemeName, out PartitionFunctionSignature signature) =>
        _partitionFunctionSignatureBySchemeName.TryGetValue(schemeName, out signature!);

    public void AddModuleUsesQuotedIdentifier(string qualifiedName, bool usesQuotedIdentifier) =>
        _moduleUsesQuotedIdentifierByQualifiedName[qualifiedName] = usesQuotedIdentifier;

    public bool TryGetModuleUsesQuotedIdentifier(string qualifiedName, out bool usesQuotedIdentifier) =>
        _moduleUsesQuotedIdentifierByQualifiedName.TryGetValue(qualifiedName, out usesQuotedIdentifier);

    public bool ResolveDynamicSqlQuotedIdentifier(string? enclosingModuleQualifiedName)
    {
        if (enclosingModuleQualifiedName is not null && TryGetModuleUsesQuotedIdentifier(enclosingModuleQualifiedName, out var usesQuotedIdentifier))
        {
            return usesQuotedIdentifier;
        }

        return true;
    }

    public void AddModuleUsesAnsiNulls(string qualifiedName, bool usesAnsiNulls) =>
        _moduleUsesAnsiNullsByQualifiedName[qualifiedName] = usesAnsiNulls;

    public bool TryGetModuleUsesAnsiNulls(string qualifiedName, out bool usesAnsiNulls) =>
        _moduleUsesAnsiNullsByQualifiedName.TryGetValue(qualifiedName, out usesAnsiNulls);


    public void AddProcedureParameters(string qualifiedName, IReadOnlyList<ProcedureParameterInfo> parameters)
    {
        if (parameters.Count == 0 && _procedureParametersByQualifiedName.TryGetValue(qualifiedName, out var existing) && existing.Count > 0)
        {
            return;
        }

        _procedureParametersByQualifiedName[qualifiedName] = parameters;
    }

    public bool TryGetProcedureParameters(string qualifiedName, out IReadOnlyList<ProcedureParameterInfo> parameters)
    {
        parameters = [];
        return !SystemProcedureShadowing.Shadows(qualifiedName)
            && _procedureParametersByQualifiedName.TryGetValue(qualifiedName, out parameters!);
    }

    public void AddColumnMasterKey(string name, bool supportsEnclaveComputations) =>
        _columnMasterKeyEnclaveSupportByName[name] = supportsEnclaveComputations;

    public void AddColumnEncryptionKey(string name, IReadOnlyList<string> columnMasterKeyNames) =>
        _columnEncryptionKeyMasterKeysByName[name] = columnMasterKeyNames;

    public ColumnEncryptionEnclaveSupport ResolveColumnEncryptionKeyEnclaveSupport(string columnEncryptionKeyName)
    {
        if (!_columnEncryptionKeyMasterKeysByName.TryGetValue(columnEncryptionKeyName, out var masterKeyNames) || masterKeyNames.Count == 0)
        {
            return ColumnEncryptionEnclaveSupport.Unknown;
        }

        bool? supportsEnclave = null;
        foreach (var masterKeyName in masterKeyNames)
        {
            if (!_columnMasterKeyEnclaveSupportByName.TryGetValue(masterKeyName, out var masterKeySupportsEnclave))
            {
                return ColumnEncryptionEnclaveSupport.Unknown;
            }

            if (supportsEnclave is null)
            {
                supportsEnclave = masterKeySupportsEnclave;
            }
            else if (supportsEnclave != masterKeySupportsEnclave)
            {
                return ColumnEncryptionEnclaveSupport.Unknown;
            }
        }

        return supportsEnclave == true ? ColumnEncryptionEnclaveSupport.Enabled : ColumnEncryptionEnclaveSupport.Disabled;
    }

    public void AddMsShippedObject(string qualifiedName) => _msShippedObjectNames.Add(qualifiedName);

    public bool IsMsShippedObject(string qualifiedName) => _msShippedObjectNames.Contains(qualifiedName);

    public void AddClrUserDefinedType(string qualifiedName) => _clrUserDefinedTypeNames.Add(qualifiedName);

    public bool IsClrUserDefinedType(string qualifiedName) => _clrUserDefinedTypeNames.Contains(qualifiedName);

    public void AddSynonym(string qualifiedName, string targetQualifiedName) =>
        _synonymTargetsByQualifiedName[qualifiedName] = targetQualifiedName;

    public void RemoveSynonym(string qualifiedName) =>
        _synonymTargetsByQualifiedName.Remove(qualifiedName);

    public bool TryGetSynonymTarget(string qualifiedName, out string targetQualifiedName)
    {
        if (!_synonymTargetsByQualifiedName.TryGetValue(qualifiedName, out var target))
        {
            targetQualifiedName = "";
            return false;
        }

        targetQualifiedName = StripSelfReferencingDatabasePrefix(target);
        return true;
    }

    public string ResolveSynonymName(string qualifiedName)
    {
        var seen = new HashSet<string>(_identifierComparer);
        var current = qualifiedName;

        while (_synonymTargetsByQualifiedName.TryGetValue(current, out var next))
        {
            if (!seen.Add(current) || seen.Count > MaxSynonymHops)
            {
                return qualifiedName;
            }

            current = StripSelfReferencingDatabasePrefix(next);
        }

        return current;
    }

    public string? CurrentDatabaseName { get; set; }

    private Collation? _defaultCollation;

    public Collation? DefaultCollation
    {
        get => _defaultCollation;
        set
        {
            _defaultCollation = value;
            SyncIdentifierComparer();
        }
    }

    public Collation? CatalogCollation { get; set; }

    private Collation? _tempdbCollation;

    public Collation? TempdbCollation
    {
        get => _tempdbCollation;
        set
        {
            _tempdbCollation = value;
            SyncIdentifierComparer();
        }
    }

    public Collation? EffectiveTempdbCollation => TempdbCollation ?? DefaultCollation;

    private StringComparer? _activeDefaultComparer;
    private StringComparer? _activeTempComparer;

    private void SyncIdentifierComparer()
    {
        var defaultComparer = Collation.IdentifierComparer(_defaultCollation);
        var tempComparer = Collation.IdentifierComparer(EffectiveTempdbCollation);
        if (ReferenceEquals(defaultComparer, _activeDefaultComparer) && ReferenceEquals(tempComparer, _activeTempComparer))
        {
            return;
        }

        _activeDefaultComparer = defaultComparer;
        _activeTempComparer = tempComparer;

        var comparer = ReferenceEquals(defaultComparer, tempComparer)
            ? defaultComparer
            : new TempScopedIdentifierComparer(defaultComparer, tempComparer);

        _identifierComparer = comparer;
        _tablesByQualifiedName = new(_tablesByQualifiedName, comparer);
        _typeAliasesByQualifiedName = new(_typeAliasesByQualifiedName, comparer);
        _scalarFunctionReturnTypesByQualifiedName = new(_scalarFunctionReturnTypesByQualifiedName, comparer);
        _sequenceTypesByQualifiedName = new(_sequenceTypesByQualifiedName, comparer);
        _tableValuedFunctionKindsByQualifiedName = new(_tableValuedFunctionKindsByQualifiedName, comparer);
        _scalarUdfInfoByQualifiedName = new(_scalarUdfInfoByQualifiedName, comparer);
        _indexedViewIndexesByQualifiedName = new(_indexedViewIndexesByQualifiedName, comparer);
        _indexedViewRowsetsByQualifiedName = new(_indexedViewRowsetsByQualifiedName, comparer);
        _indexedViewsByBaseTableQualifiedName = new(_indexedViewsByBaseTableQualifiedName, comparer);
        _viewCompiledColumnsByQualifiedName = new(_viewCompiledColumnsByQualifiedName, comparer);
        _moduleUsesQuotedIdentifierByQualifiedName = new(_moduleUsesQuotedIdentifierByQualifiedName, comparer);
        _moduleUsesAnsiNullsByQualifiedName = new(_moduleUsesAnsiNullsByQualifiedName, comparer);
        _synonymTargetsByQualifiedName = new(_synonymTargetsByQualifiedName, comparer);
        _procedureParametersByQualifiedName = new(_procedureParametersByQualifiedName, comparer);
        _columnMasterKeyEnclaveSupportByName = new(_columnMasterKeyEnclaveSupportByName, comparer);
        _columnEncryptionKeyMasterKeysByName = new(_columnEncryptionKeyMasterKeysByName, comparer);
        _msShippedObjectNames = new(_msShippedObjectNames, comparer);
        _clrUserDefinedTypeNames = new(_clrUserDefinedTypeNames, comparer);
        _clrTableFunctionsReadingData = new(_clrTableFunctionsReadingData, comparer);
        _tablesTrackedWithoutColumns = new(_tablesTrackedWithoutColumns, comparer);
        _viewDefinitionTextByQualifiedName = new(_viewDefinitionTextByQualifiedName, comparer);
        _tvfDefinitionTextByQualifiedName = new(_tvfDefinitionTextByQualifiedName, comparer);
        _partitionFunctionSignatureBySchemeName = new(_partitionFunctionSignatureBySchemeName, comparer);
    }

    private sealed class TempScopedIdentifierComparer(StringComparer defaultComparer, StringComparer tempComparer) : StringComparer
    {
        private StringComparer ComparerFor(string? value)
        {
            if (value is null)
            {
                return defaultComparer;
            }

            var scopeSeparator = value.LastIndexOf("::", StringComparison.Ordinal);
            var name = scopeSeparator < 0 ? value : value[(scopeSeparator + 2)..];
            return name is { Length: > 0 } && name[0] == '#' ? tempComparer : defaultComparer;
        }

        public override int Compare(string? x, string? y) => ComparerFor(x).Compare(x, y);

        public override bool Equals(string? x, string? y) => ComparerFor(x).Equals(x, y);

        public override int GetHashCode(string obj) => ComparerFor(obj).GetHashCode(obj);
    }

    public int? CompatibilityLevel { get; set; }

    public int? ScopedMaxDegreeOfParallelism { get; set; }

    public bool QueryOptimizerHotfixesEnabled { get; set; }

    public bool? LegacyCardinalityEstimationEnabled { get; set; } = false;

    public IReadOnlySet<int>? EnabledGlobalTraceFlags { get; set; } = new HashSet<int>();

    public IList<CatalogPlanGuide> PlanGuides { get; } = [];

    public IList<CatalogQueryStoreHint> QueryStoreHints { get; } = [];

    public bool PlanGuidesUnreadable { get; set; }

    public bool QueryStoreHintsUnreadable { get; set; }

    public bool IsParameterizationForced { get; set; }

    public IReadOnlyCollection<string>? CallerDefaultSchemas { get; set; }

    public ISet<string> DisabledScopedConfigurations { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    internal OptimizerEnvironment? OptimizerEnvironmentOverride { get; set; }

    public ServerOptimizerConfig? ServerOptimizerConfig { get; set; }

    public DatabaseCatalog WithOptimizerEnvironment(OptimizerEnvironment environment)
    {
        var clone = (DatabaseCatalog)MemberwiseClone();
        clone.CompatibilityLevel = environment.DatabaseLevel;
        clone.LegacyCardinalityEstimationEnabled = environment.LegacyCardinalityEstimation;
        clone.QueryOptimizerHotfixesEnabled = environment.QueryOptimizerHotfixes ?? QueryOptimizerHotfixesEnabled;
        clone.OptimizerEnvironmentOverride = environment;
        return clone;
    }

    public DatabaseCatalog WithTransformedTables(Func<CatalogTable, CatalogTable> transform)
    {
        var clone = (DatabaseCatalog)MemberwiseClone();
        clone._tablesByQualifiedName = new Dictionary<string, CatalogTable>(_tablesByQualifiedName.Count, _identifierComparer);
        foreach (var (key, table) in _tablesByQualifiedName)
        {
            clone._tablesByQualifiedName[key] = transform(table);
        }

        if (_scriptTablesByScopedName is not null)
        {
            clone._scriptTablesByScopedName = new Dictionary<string, CatalogTable>(_scriptTablesByScopedName.Count, _identifierComparer);
            foreach (var (key, table) in _scriptTablesByScopedName)
            {
                clone._scriptTablesByScopedName[key] = transform(table);
            }
        }

        return clone;
    }

    public bool IsScopedConfigurationDisabled(string name) => DisabledScopedConfigurations.Contains(name);

    public int? EngineMajorVersion { get; set; }


    public bool? IsNestedTriggersEnabled { get; set; }

    public bool? IsDisallowResultsFromTriggersEnabled { get; set; }

    public bool? IsAutoCreateStatsOn { get; set; }

    public bool? IsAnsiNullDefaultOn { get; set; }

    public bool IsLedgerEnabled { get; set; }

    public bool? IsLedgerOn { get; set; }

    public int? CatalogCollationType { get; set; }

    public bool? IsContained { get; set; }

    public DataSpaceCatalog DataSpaces { get; } = new();

    public bool? IsLocalCursorDefault { get; set; }

    public bool? IsReadCommittedSnapshotOn { get; set; }

    public SkipLedger Skipped { get; private set; } = new();

    public void AddOrReplace(CatalogTable table) => AddOrReplace(table, scope: null);

    public void AddOrReplace(CatalogTable table, string? scope)
    {
        var key = Key(table.QualifiedName, scope);
        if (_scriptTablesByScopedName is not null && scope is not null && _scriptTablesByScopedName.ContainsKey(key))
        {
            _scriptTablesByScopedName[key] = table;
            return;
        }

        _tablesByQualifiedName[key] = table;
    }

    public DatabaseCatalog WithScriptTables(string scope, IEnumerable<CatalogTable> tables)
    {
        var clone = (DatabaseCatalog)MemberwiseClone();
        clone.Skipped = new SkipLedger();
        clone._scriptTablesByScopedName = new Dictionary<string, CatalogTable>(_scriptTablesByScopedName ?? [], _identifierComparer);
        foreach (var table in tables)
        {
            clone._scriptTablesByScopedName[Key(table.QualifiedName, scope)] = table;
        }

        return clone;
    }

    public CatalogTable? Find(string qualifiedName)
    {
        if (FindExact(qualifiedName) is { } table)
        {
            return table;
        }

        return TryStripSelfReferencingDatabasePrefix(qualifiedName) is { } normalized
            ? FindExact(normalized)
            : null;
    }

    public CatalogTable? Find(string qualifiedName, string? scope)
    {
        if (scope is not null && _scriptTablesByScopedName is not null && _scriptTablesByScopedName.TryGetValue(Key(qualifiedName, scope), out var scriptScoped))
        {
            return scriptScoped;
        }

        if (scope is not null && _tablesByQualifiedName.TryGetValue(Key(qualifiedName, scope), out var scoped))
        {
            return scoped;
        }

        if (qualifiedName.StartsWith('@'))
        {
            return null;
        }

        if (scope is not null && FindThroughCallers(qualifiedName, scope) is { } fromCaller)
        {
            return fromCaller;
        }

        return Find(qualifiedName);
    }

    private CatalogTable? FindExact(string qualifiedName) =>
        _tablesByQualifiedName.GetValueOrDefault(qualifiedName)
        ?? _indexedViewRowsetsByQualifiedName.GetValueOrDefault(qualifiedName);

    public (CatalogTable? Table, string? ActualScope) FindForMutation(string qualifiedName, string? scope)
    {
        if (scope is not null && _scriptTablesByScopedName is not null && _scriptTablesByScopedName.TryGetValue(Key(qualifiedName, scope), out var scriptScoped))
        {
            return (scriptScoped, scope);
        }

        if (scope is not null && _tablesByQualifiedName.TryGetValue(Key(qualifiedName, scope), out var scoped))
        {
            return (scoped, scope);
        }

        return (Find(qualifiedName, scope: null), null);
    }

    public string StripSelfReferencingDatabasePrefix(string qualifiedName) =>
        TryStripSelfReferencingDatabasePrefix(qualifiedName) ?? qualifiedName;

    private string? TryStripSelfReferencingDatabasePrefix(string qualifiedName)
    {
        if (CurrentDatabaseName is not { Length: > 0 } currentDatabaseName)
        {
            return null;
        }

        var prefix = currentDatabaseName + ".";
        var comparison = _identifierComparer == StringComparer.Ordinal ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return qualifiedName.StartsWith(prefix, comparison) ? qualifiedName[prefix.Length..] : null;
    }

    public void Remove(string qualifiedName, string? scope)
    {
        if (scope is not null && _tablesByQualifiedName.Remove(Key(qualifiedName, scope)))
        {
            return;
        }

        _tablesByQualifiedName.Remove(qualifiedName);
    }

    private static string Key(string qualifiedName, string? scope) =>
        scope is null ? qualifiedName : $"{scope}::{qualifiedName}";

    public void MergeFileModeExtras(DatabaseCatalog fileModeCatalog)
    {
        foreach (var (key, table) in fileModeCatalog._tablesByQualifiedName)
        {
            if (table.Kind is CatalogTableKind.TemporaryTable or CatalogTableKind.TableVariable or CatalogTableKind.TableType)
            {
                _tablesByQualifiedName.TryAdd(key, table);
            }
        }

        foreach (var (qualifiedName, sequenceType) in fileModeCatalog._sequenceTypesByQualifiedName)
        {
            _sequenceTypesByQualifiedName[qualifiedName] = sequenceType;
        }

        foreach (var (qualifiedName, returnType) in fileModeCatalog._scalarFunctionReturnTypesByQualifiedName)
        {
            _scalarFunctionReturnTypesByQualifiedName[qualifiedName] = returnType;
        }

        foreach (var (qualifiedName, parameters) in fileModeCatalog._procedureParametersByQualifiedName)
        {
            AddProcedureParameters(qualifiedName, parameters);
        }

        foreach (var (qualifiedName, kind) in fileModeCatalog._tableValuedFunctionKindsByQualifiedName)
        {
            _tableValuedFunctionKindsByQualifiedName.TryAdd(qualifiedName, kind);
        }

        foreach (var (qualifiedName, fileInfo) in fileModeCatalog._scalarUdfInfoByQualifiedName)
        {
            _scalarUdfInfoByQualifiedName[qualifiedName] = _scalarUdfInfoByQualifiedName.TryGetValue(qualifiedName, out var liveInfo)
                ? liveInfo with
                {
                    InlineabilityBlocker = liveInfo.InlineabilityBlocker ?? fileInfo.InlineabilityBlocker,
                    Body = fileInfo.Body ?? liveInfo.Body,
                    InlineabilityTableReferenceCount = liveInfo.InlineabilityTableReferenceCount ?? fileInfo.InlineabilityTableReferenceCount,
                }
                : fileInfo;
        }

        Skipped.AddRange(fileModeCatalog.Skipped.Entries);
    }
}
