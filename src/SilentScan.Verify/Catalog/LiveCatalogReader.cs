using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using SilentScan.Core.Common;

namespace SilentScan.Verify.Catalog;

public sealed partial class LiveCatalogReader
{
    private readonly string _connectionString;

    public LiveCatalogReader(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task<DatabaseCatalog> ReadAsync(CancellationToken cancellationToken = default)
    {
        var catalog = new DatabaseCatalog();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        catalog.CurrentDatabaseName = connection.Database;
        var dbSettings = await ReadDatabaseSettingsAsync(connection, cancellationToken);
        catalog.DefaultCollation = dbSettings.DefaultCollation;
        catalog.CatalogCollation = await ReadCatalogCollationAsync(connection, cancellationToken);
        catalog.TempdbCollation = await ReadTempdbCollationAsync(connection, cancellationToken);
        catalog.CompatibilityLevel = dbSettings.CompatibilityLevel;
        foreach (var name in await ReadDisabledScopedConfigurationsAsync(connection, cancellationToken))
        {
            catalog.DisabledScopedConfigurations.Add(name);
        }

        catalog.ScopedMaxDegreeOfParallelism = await ReadScopedMaxDegreeOfParallelismAsync(connection, cancellationToken);
        catalog.QueryOptimizerHotfixesEnabled = await ReadQueryOptimizerHotfixesEnabledAsync(connection, cancellationToken);
        catalog.LegacyCardinalityEstimationEnabled = await ReadLegacyCardinalityEstimationAsync(connection, cancellationToken);
        catalog.EnabledGlobalTraceFlags = await ReadEnabledGlobalTraceFlagsAsync(connection, cancellationToken);
        await ReadPlanGuidesAsync(connection, catalog, cancellationToken);
        await ReadQueryStoreHintsAsync(connection, catalog, cancellationToken);
        catalog.EngineMajorVersion = await ReadEngineMajorVersionAsync(connection, cancellationToken);
        catalog.IsParameterizationForced = dbSettings.IsParameterizationForced;
        catalog.IsNestedTriggersEnabled = await ReadIsNestedTriggersEnabledAsync(connection, cancellationToken);
        catalog.IsDisallowResultsFromTriggersEnabled = await ReadIsDisallowResultsFromTriggersEnabledAsync(connection, cancellationToken);
        catalog.IsAutoCreateStatsOn = dbSettings.IsAutoCreateStatsOn;
        catalog.IsAnsiNullDefaultOn = dbSettings.IsAnsiNullDefaultOn;
        catalog.IsLocalCursorDefault = dbSettings.IsLocalCursorDefault;
        catalog.IsReadCommittedSnapshotOn = dbSettings.IsReadCommittedSnapshotOn;
        catalog.IsLedgerOn = await ReadIsLedgerOnAsync(connection, cancellationToken);
        (catalog.CatalogCollationType, catalog.IsContained) = await ReadCatalogCollationSettingsAsync(connection, cancellationToken);
        await ReadDataSpacesAsync(connection, catalog.DataSpaces, cancellationToken);
        catalog.ServerOptimizerConfig = await ReadServerOptimizerConfigAsync(connection, cancellationToken);

        foreach (var (qualifiedName, underlyingType) in await ReadTypeAliasesAsync(connection, cancellationToken))
        {
            catalog.AddTypeAlias(qualifiedName, underlyingType);
        }

        foreach (var (qualifiedName, targetQualifiedName) in await ReadSynonymsAsync(connection, cancellationToken))
        {
            catalog.AddSynonym(qualifiedName, targetQualifiedName);
        }

        foreach (var qualifiedName in await ReadMsShippedObjectNamesAsync(connection, cancellationToken))
        {
            catalog.AddMsShippedObject(qualifiedName);
        }

        var tables = await ReadTablesAsync(connection, cancellationToken);
        var columnsByTable = await ReadColumnsAsync(connection, catalog.Skipped, cancellationToken);
        var pageCountsByIndex = await ReadIndexPageCountsAsync(connection, cancellationToken);
        var indexesByTable = await ReadIndexesAsync(connection, pageCountsByIndex, cancellationToken);
        var statisticsByTable = await ReadStatisticsAsync(connection, cancellationToken);
        var rowCountByTable = await ReadTableRowCountsAsync(connection, cancellationToken);
        var filegroupByTable = await ReadTableFilegroupsAsync(connection, cancellationToken);
        var ruleConstraintTables = await ReadRuleConstraintTablesAsync(connection, cancellationToken);
        var ledgerTables = await ReadLedgerTablesAsync(connection, cancellationToken);
        var cdcPartitionSwitchDisallowedTables = await ReadCdcPartitionSwitchDisallowedTablesAsync(connection, dbSettings.IsCdcEnabled, cancellationToken);
        var partitionSchemeByTable = await ReadTablePartitionSchemesAsync(connection, cancellationToken);
        var fullTextIndexTables = await ReadFullTextIndexTablesAsync(connection, cancellationToken);
        var semanticFullTextColumnsByTable = await ReadSemanticFullTextColumnsAsync(connection, cancellationToken);

        foreach (var (schemeName, partitionNumber, filegroupName) in await ReadPartitionFilegroupsAsync(connection, cancellationToken))
        {
            catalog.AddPartitionFilegroup(schemeName, partitionNumber, filegroupName);
        }

        foreach (var (objectId, schemaName, tableName, isMemoryOptimized, isSchemaOnlyDurability) in tables)
        {
            var qualifiedName = $"{schemaName}.{tableName}";
            var (filegroupName, filegroupIsReadOnly) = filegroupByTable.GetValueOrDefault(objectId);
            var (partitionSchemeName, partitioningColumnName) = partitionSchemeByTable.GetValueOrDefault(objectId);
            catalog.AddOrReplace(new CatalogTable(
                SchemaName: schemaName,
                Name: tableName,
                Kind: CatalogTableKind.Table,
                Columns: columnsByTable.GetValueOrDefault(objectId, []),
                Indexes: indexesByTable.GetValueOrDefault(objectId, []),
                SourcePath: qualifiedName,
                SourceLine: 0,
                IsMemoryOptimized: isMemoryOptimized,
                IsSchemaOnlyDurability: isSchemaOnlyDurability,
                Statistics: statisticsByTable.GetValueOrDefault(objectId, []),
                FilegroupName: filegroupName,
                FilegroupIsReadOnly: filegroupIsReadOnly,
                HasRuleConstraint: ruleConstraintTables.Contains(objectId),
                CdcPartitionSwitchDisallowed: cdcPartitionSwitchDisallowedTables.Contains(objectId),
                PartitionSchemeName: partitionSchemeName,
                HasFullTextIndex: fullTextIndexTables.ContainsKey(objectId),
                SemanticFullTextColumnNames: fullTextIndexTables.ContainsKey(objectId)
                    ? semanticFullTextColumnsByTable.GetValueOrDefault(objectId, [])
                    : null,
                FullTextKeyColumnName: fullTextIndexTables.GetValueOrDefault(objectId),
                PartitioningColumnName: partitioningColumnName,
                RowCount: rowCountByTable.TryGetValue(objectId, out var rowCount) ? rowCount : null,
                DataPageCount: ResolveTableDataPageCount(pageCountsByIndex, objectId),
                IsLedger: ledgerTables.Contains(objectId)));
        }

        foreach (var (schemaName, functionName, columns) in await ReadClrTableValuedFunctionShapesAsync(connection, catalog.Skipped, cancellationToken))
        {
            var qualifiedName = $"{schemaName}.{functionName}";
            catalog.AddOrReplace(new CatalogTable(
                SchemaName: schemaName,
                Name: functionName,
                Kind: CatalogTableKind.ClrTableValuedFunction,
                Columns: columns,
                Indexes: [],
                SourcePath: qualifiedName,
                SourceLine: 0));
        }

        foreach (var (qualifiedName, returnType) in await ReadClrScalarFunctionReturnTypesAsync(connection, catalog.DefaultCollation?.Name, cancellationToken))
        {
            catalog.AddScalarFunctionReturnType(qualifiedName, returnType);
        }

        foreach (var (qualifiedName, sequenceType) in await ReadSequenceTypesAsync(connection, cancellationToken))
        {
            catalog.AddSequenceType(qualifiedName, sequenceType);
        }

        foreach (var (schemaName, typeName, columns, typeIndexes) in await ReadTableTypesAsync(connection, catalog.Skipped, cancellationToken))
        {
            catalog.AddOrReplace(new CatalogTable(
                SchemaName: schemaName,
                Name: typeName,
                Kind: CatalogTableKind.TableType,
                Columns: columns,
                Indexes: typeIndexes,
                SourcePath: $"{schemaName}.{typeName}",
                SourceLine: 0));
        }

        foreach (var (qualifiedName, kind) in await ReadTableValuedFunctionKindsAsync(connection, cancellationToken))
        {
            catalog.AddTableValuedFunctionKind(qualifiedName, kind);
        }

        foreach (var qualifiedName in await ReadTablesTrackedWithoutColumnsAsync(connection, cancellationToken))
        {
            catalog.AddTableTrackedWithoutColumns(qualifiedName);
        }

        foreach (var qualifiedName in await ReadClrTableFunctionsReadingDataAsync(connection, cancellationToken))
        {
            catalog.AddClrTableFunctionDataAccess(qualifiedName);
        }

        foreach (var (qualifiedName, info) in await ReadScalarUdfInfoAsync(connection, cancellationToken))
        {
            catalog.AddScalarUdfInfo(qualifiedName, info);
        }

        foreach (var reference in await ReadSchemaExpressionsAsync(connection, cancellationToken))
        {
            catalog.AddSchemaExpression(reference);
        }

        foreach (var foreignKey in await ReadForeignKeysAsync(connection, cancellationToken))
        {
            catalog.AddForeignKey(foreignKey);
        }

        foreach (var checkConstraint in await ReadCheckConstraintsAsync(connection, cancellationToken))
        {
            catalog.AddCheckConstraint(checkConstraint);
        }

        foreach (var path in await ReadSelectiveXmlPathsAsync(connection, cancellationToken))
        {
            catalog.AddSelectiveXmlPath(path);
        }

        foreach (var triggerEvent in await ReadTriggerEventsAsync(connection, cancellationToken))
        {
            catalog.AddTriggerEvent(triggerEvent);
        }

        foreach (var securityPredicate in await ReadSecurityPredicatesAsync(connection, cancellationToken))
        {
            catalog.AddSecurityPredicate(securityPredicate);
        }

        var indexedViews = await ReadIndexedViewsAsync(connection, pageCountsByIndex, cancellationToken);
        foreach (var (qualifiedName, indexes) in indexedViews)
        {
            catalog.AddIndexedView(qualifiedName, indexes);
        }

        foreach (var (objectId, schemaName, viewName) in await ReadIndexedViewObjectsAsync(connection, cancellationToken))
        {
            var qualifiedName = $"{schemaName}.{viewName}";
            catalog.AddIndexedViewRowset(new CatalogTable(
                SchemaName: schemaName,
                Name: viewName,
                Kind: CatalogTableKind.IndexedView,
                Columns: columnsByTable.GetValueOrDefault(objectId, []),
                Indexes: indexedViews.GetValueOrDefault(qualifiedName, []),
                SourcePath: qualifiedName,
                SourceLine: 0,
                Statistics: statisticsByTable.GetValueOrDefault(objectId),
                RowCount: rowCountByTable.TryGetValue(objectId, out var viewRowCount) ? viewRowCount : null,
                DataPageCount: ResolveTableDataPageCount(pageCountsByIndex, objectId)));
        }

        foreach (var (viewQualifiedName, baseTableQualifiedNames) in await ReadIndexedViewBaseTablesAsync(connection, cancellationToken))
        {
            catalog.AddIndexedViewBaseTables(viewQualifiedName, baseTableQualifiedNames);
        }

        foreach (var (qualifiedName, columnNames) in await ReadViewCompiledColumnsAsync(connection, cancellationToken))
        {
            catalog.AddViewCompiledColumns(qualifiedName, columnNames);
        }

        foreach (var (qualifiedName, columns) in await ReadViewStoredColumnsAsync(connection, cancellationToken))
        {
            catalog.AddViewStoredColumns(qualifiedName, columns);
        }

        foreach (var (qualifiedName, definitionText) in await ReadViewDefinitionTextAsync(connection, cancellationToken))
        {
            catalog.AddViewDefinitionText(qualifiedName, definitionText);
        }

        foreach (var (qualifiedName, definitionText) in await ReadInlineTvfDefinitionTextAsync(connection, cancellationToken))
        {
            catalog.AddTableValuedFunctionDefinitionText(qualifiedName, definitionText);
        }

        foreach (var (schemeName, signature) in await ReadPartitionSchemeFunctionSignaturesAsync(connection, cancellationToken))
        {
            catalog.AddPartitionFunctionSignature(schemeName, signature);
        }

        foreach (var pair in await ReadTemporalTablePairsAsync(connection, cancellationToken))
        {
            catalog.AddTemporalTablePair(pair);
        }

        return catalog;
    }

    private static async Task<List<(string QualifiedName, ScalarUdfInfo Info)>> ReadScalarUdfInfoAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const int InvalidColumnNameErrorNumber = 207;

        const string sqlWithInlineable = """
            SELECT s.name AS schema_name, o.name AS function_name, m.is_schema_bound,
                   CASE WHEN m.inline_type = 0 THEN CAST(0 AS bit) ELSE m.is_inlineable END AS is_inlineable
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.sql_modules m ON m.object_id = o.object_id
            WHERE o.type = 'FN' AND o.is_ms_shipped = 0;
            """;

        const string sqlWithoutInlineable = """
            SELECT s.name AS schema_name, o.name AS function_name, m.is_schema_bound
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.sql_modules m ON m.object_id = o.object_id
            WHERE o.type = 'FN' AND o.is_ms_shipped = 0;
            """;

        var tSqlUdfs = new List<(string, ScalarUdfInfo)>();

        try
        {
            await using var command = connection.CreateReadOnlyCommand(sqlWithInlineable);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var qualifiedName = $"{reader.GetString(0)}.{reader.GetString(1)}";
                var isSchemaBound = reader.GetBoolean(2);
                var isInlineable = await reader.IsDBNullAsync(3, cancellationToken) ? (bool?)null : reader.GetBoolean(3);
                tSqlUdfs.Add((qualifiedName, new ScalarUdfInfo(ScalarUdfKind.TSql, isSchemaBound, isInlineable, InlineabilityBlocker: null, ClrDataAccess: null)));
            }
        }
        catch (SqlException ex) when (ex.Number == InvalidColumnNameErrorNumber)
        {
            tSqlUdfs.Clear();
            await using var command = connection.CreateReadOnlyCommand(sqlWithoutInlineable);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var qualifiedName = $"{reader.GetString(0)}.{reader.GetString(1)}";
                var isSchemaBound = reader.GetBoolean(2);
                tSqlUdfs.Add((qualifiedName, new ScalarUdfInfo(ScalarUdfKind.TSql, isSchemaBound, EngineIsInlineable: null, InlineabilityBlocker: null, ClrDataAccess: null)));
            }
        }

        var clrUdfs = await ReadClrScalarUdfInfoAsync(connection, cancellationToken);

        return [.. tSqlUdfs, .. clrUdfs];
    }

    private static async Task<List<(string QualifiedName, ScalarUdfInfo Info)>> ReadClrScalarUdfInfoAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string namesSql = """
            SELECT o.object_id, s.name AS schema_name, o.name AS function_name
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.type = 'FS' AND o.is_ms_shipped = 0;
            """;

        var functions = new List<(int ObjectId, string QualifiedName)>();
        await using (var command = connection.CreateReadOnlyCommand(namesSql))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                functions.Add((reader.GetInt32(0), $"{reader.GetString(1)}.{reader.GetString(2)}"));
            }
        }

        var clrUdfs = new List<(string, ScalarUdfInfo)>();
        foreach (var (objectId, qualifiedName) in functions)
        {
            var dataAccess = await TryReadClrDataAccessAsync(connection, objectId, cancellationToken);
            clrUdfs.Add((qualifiedName, new ScalarUdfInfo(ScalarUdfKind.Clr, IsSchemaBound: null, EngineIsInlineable: null, InlineabilityBlocker: null, dataAccess)));
        }

        return clrUdfs;
    }

    private static async Task<bool?> TryReadClrDataAccessAsync(SqlConnection connection, int objectId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT OBJECTPROPERTYEX(@objectId, 'UserDataAccess') AS user_data_access,
                   OBJECTPROPERTYEX(@objectId, 'SystemDataAccess') AS system_data_access;
            """;

        try
        {
            await using var command = connection.CreateReadOnlyCommand(sql);
            command.Parameters.AddWithValue("@objectId", objectId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            var userDataAccess = await reader.IsDBNullAsync(0, cancellationToken) ? (bool?)null : reader.GetInt32(0) != 0;
            var systemDataAccess = await reader.IsDBNullAsync(1, cancellationToken) ? (bool?)null : reader.GetInt32(1) != 0;

            return userDataAccess is null && systemDataAccess is null
                ? null
                : (userDataAccess ?? false) || (systemDataAccess ?? false);
        }
        catch (SqlException)
        {
            return null;
        }
    }

    private static async Task<List<string>> ReadTablesTrackedWithoutColumnsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, t.name AS table_name
            FROM sys.change_tracking_tables c
            JOIN sys.tables t ON t.object_id = c.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE c.is_track_columns_updated_on = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tables.Add($"{reader.GetString(0)}.{reader.GetString(1)}");
        }

        return tables;
    }

    private static async Task<List<string>> ReadClrTableFunctionsReadingDataAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, o.name AS function_name
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.type = 'FT' AND o.is_ms_shipped = 0
              AND (OBJECTPROPERTYEX(o.object_id, 'UserDataAccess') = 1 OR OBJECTPROPERTYEX(o.object_id, 'SystemDataAccess') = 1);
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var functions = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            functions.Add($"{reader.GetString(0)}.{reader.GetString(1)}");
        }

        return functions;
    }

    private static async Task<List<(string QualifiedName, TableValuedFunctionKind Kind)>> ReadTableValuedFunctionKindsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, o.name AS function_name, o.type
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.type IN ('IF', 'TF', 'FT') AND o.is_ms_shipped = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var kinds = new List<(string, TableValuedFunctionKind)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var qualifiedName = $"{reader.GetString(0)}.{reader.GetString(1)}";
            var kind = reader.GetString(2).Trim() switch
            {
                "IF" => (TableValuedFunctionKind?)TableValuedFunctionKind.Inline,
                "TF" => TableValuedFunctionKind.MultiStatement,
                "FT" => TableValuedFunctionKind.Clr,
                _ => null,
            };

            if (kind is { } resolvedKind)
            {
                kinds.Add((qualifiedName, resolvedKind));
            }
        }

        return kinds;
    }

    private static async Task<List<SchemaExpressionReference>> ReadSchemaExpressionsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, t.name AS table_name, c.name AS column_name,
                   'ComputedColumn' AS kind, cc.definition AS definition_text
            FROM sys.computed_columns cc
            JOIN sys.tables t ON t.object_id = cc.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.columns c ON c.object_id = cc.object_id AND c.column_id = cc.column_id
            WHERE t.is_ms_shipped = 0
            UNION ALL
            SELECT s.name, t.name, c.name, 'DefaultConstraint', dc.definition
            FROM sys.default_constraints dc
            JOIN sys.tables t ON t.object_id = dc.parent_object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
            WHERE t.is_ms_shipped = 0
            UNION ALL
            SELECT s.name, t.name, c.name, 'CheckConstraint', ck.definition
            FROM sys.check_constraints ck
            JOIN sys.tables t ON t.object_id = ck.parent_object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            LEFT JOIN sys.columns c ON c.object_id = ck.parent_object_id AND c.column_id = ck.parent_column_id
            WHERE t.is_ms_shipped = 0
              AND ck.is_disabled = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var references = new List<SchemaExpressionReference>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var schemaName = reader.GetString(0);
            var tableName = reader.GetString(1);
            var columnName = await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2);
            var kind = reader.GetString(3) switch
            {
                "ComputedColumn" => SchemaDependencyKind.ComputedColumn,
                "DefaultConstraint" => SchemaDependencyKind.DefaultConstraint,
                _ => SchemaDependencyKind.CheckConstraint,
            };
            var definitionText = await reader.IsDBNullAsync(4, cancellationToken) ? null : reader.GetString(4);
            if (definitionText is null)
            {
                continue;
            }

            var qualifiedName = $"{schemaName}.{tableName}";
            references.Add(new SchemaExpressionReference(kind, qualifiedName, columnName, definitionText, qualifiedName, Line: 0));
        }

        return references;
    }

    private static async Task<List<ForeignKeyRelationship>> ReadForeignKeysAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT fk.name AS constraint_name,
                   ps.name AS parent_schema, pt.name AS parent_table, pc.name AS parent_column,
                   rs.name AS referenced_schema, rt.name AS referenced_table, rc.name AS referenced_column,
                   fk.is_not_trusted, fk.is_disabled, fk.delete_referential_action, fk.update_referential_action, fk.is_not_for_replication
            FROM sys.foreign_key_columns fkc
            JOIN sys.foreign_keys fk ON fk.object_id = fkc.constraint_object_id
            JOIN sys.tables pt ON pt.object_id = fkc.parent_object_id
            JOIN sys.schemas ps ON ps.schema_id = pt.schema_id
            JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.tables rt ON rt.object_id = fkc.referenced_object_id
            JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
            JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            WHERE pt.is_ms_shipped = 0 AND rt.is_ms_shipped = 0
            ORDER BY fkc.constraint_object_id, fkc.constraint_column_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var relationships = new List<ForeignKeyRelationship>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            relationships.Add(new ForeignKeyRelationship(
                ConstraintName: reader.GetString(0),
                ParentTableQualifiedName: $"{reader.GetString(1)}.{reader.GetString(2)}",
                ParentColumnName: reader.GetString(3),
                ReferencedTableQualifiedName: $"{reader.GetString(4)}.{reader.GetString(5)}",
                ReferencedColumnName: reader.GetString(6),
                IsNotTrusted: reader.GetBoolean(7),
                IsDisabled: reader.GetBoolean(8),
                DeleteAction: (ReferentialAction)reader.GetByte(9),
                UpdateAction: (ReferentialAction)reader.GetByte(10),
                IsNotForReplication: reader.GetBoolean(11)));
        }

        return relationships;
    }

    private static async Task<List<CatalogCheckConstraint>> ReadCheckConstraintsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT cc.name AS constraint_name, s.name AS schema_name, t.name AS table_name,
                   cc.is_not_trusted, cc.is_disabled, cc.definition, cc.is_not_for_replication
            FROM sys.check_constraints cc
            JOIN sys.tables t ON t.object_id = cc.parent_object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var constraints = new List<CatalogCheckConstraint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            constraints.Add(new CatalogCheckConstraint(
                ConstraintName: reader.GetString(0),
                TableQualifiedName: $"{reader.GetString(1)}.{reader.GetString(2)}",
                IsNotTrusted: reader.GetBoolean(3),
                IsDisabled: reader.GetBoolean(4),
                DefinitionText: await reader.IsDBNullAsync(5, cancellationToken) ? string.Empty : reader.GetString(5),
                IsNotForReplication: reader.GetBoolean(6)));
        }

        return constraints;
    }

    private static async Task<List<CatalogSelectiveXmlPath>> ReadSelectiveXmlPathsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, t.name AS table_name, c.name AS column_name, i.name AS index_name, p.path,
                   TYPE_NAME(p.system_type_id) AS type_name, p.max_length, p.[precision], p.scale
            FROM sys.selective_xml_index_paths p
            JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            JOIN sys.tables t ON t.object_id = p.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0 AND i.is_disabled = 0 AND p.path_type_desc = 'SQL' AND p.system_type_id IS NOT NULL;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var paths = new List<CatalogSelectiveXmlPath>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var typeName = reader.GetString(5);
            paths.Add(new CatalogSelectiveXmlPath(
                TableQualifiedName: $"{reader.GetString(0)}.{reader.GetString(1)}",
                ColumnName: reader.GetString(2),
                IndexName: reader.GetString(3),
                Path: reader.GetString(4),
                SqlTypeText: SelectiveXmlTypeText(typeName, reader.GetInt16(6), reader.GetByte(7), reader.GetByte(8))));
        }

        return paths;
    }

    private static string SelectiveXmlTypeText(string typeName, short maxLength, byte precision, byte scale) => typeName switch
    {
        "decimal" or "numeric" => $"{typeName}({precision},{scale})",
        "nvarchar" or "nchar" => maxLength < 0 ? $"{typeName}(max)" : $"{typeName}({maxLength / 2})",
        "varchar" or "char" or "binary" or "varbinary" => maxLength < 0 ? $"{typeName}(max)" : $"{typeName}({maxLength})",
        "time" or "datetime2" or "datetimeoffset" => $"{typeName}({scale})",
        _ => typeName,
    };

    private static async Task<List<CatalogTriggerEvent>> ReadTriggerEventsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, o.name AS table_name, tr.name AS trigger_name,
                   te.type_desc, tr.is_instead_of_trigger, tr.is_disabled, te.is_first, te.is_last,
                   tr.is_not_for_replication
            FROM sys.triggers tr
            JOIN sys.trigger_events te ON te.object_id = tr.object_id
            JOIN sys.objects o ON o.object_id = tr.parent_id AND o.type IN ('U', 'V')
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE tr.parent_class = 1 AND o.is_ms_shipped = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var triggerEvents = new List<CatalogTriggerEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var tableQualifiedName = $"{reader.GetString(0)}.{reader.GetString(1)}";
            var triggerQualifiedName = $"{reader.GetString(0)}.{reader.GetString(2)}";
            triggerEvents.Add(new CatalogTriggerEvent(
                TriggerQualifiedName: triggerQualifiedName,
                TableQualifiedName: tableQualifiedName,
                EventTypeDescription: reader.GetString(3),
                IsInsteadOf: reader.GetBoolean(4),
                IsDisabled: reader.GetBoolean(5),
                IsFirst: reader.GetBoolean(6),
                IsLast: reader.GetBoolean(7),
                SourcePath: triggerQualifiedName,
                SourceLine: 0,
                IsNotForReplication: reader.GetBoolean(8)));
        }

        return triggerEvents;
    }

    private static async Task<List<CatalogSecurityPredicate>> ReadSecurityPredicatesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT ps.name AS policy_schema, pol.name AS policy_name,
                   ts.name AS table_schema, tt.name AS table_name,
                   sp.predicate_definition, sp.predicate_type_desc, pol.is_enabled,
                   (SELECT TOP (1) m.definition
                    FROM sys.sql_expression_dependencies d
                    JOIN sys.objects fo ON fo.object_id = d.referenced_id AND fo.type = 'IF'
                    JOIN sys.schemas fs ON fs.schema_id = fo.schema_id
                    JOIN sys.sql_modules m ON m.object_id = fo.object_id
                    WHERE d.referencing_id = pol.object_id
                      AND (CHARINDEX(QUOTENAME(fs.name) + N'.' + QUOTENAME(fo.name), sp.predicate_definition COLLATE DATABASE_DEFAULT) > 0
                           OR CHARINDEX(fo.name, sp.predicate_definition COLLATE DATABASE_DEFAULT) > 0)
                    ORDER BY CASE WHEN CHARINDEX(QUOTENAME(fs.name) + N'.' + QUOTENAME(fo.name), sp.predicate_definition COLLATE DATABASE_DEFAULT) > 0 THEN 0 ELSE 1 END) AS function_definition
            FROM sys.security_predicates sp
            JOIN sys.security_policies pol ON pol.object_id = sp.object_id
            JOIN sys.schemas ps ON ps.schema_id = pol.schema_id
            JOIN sys.tables tt ON tt.object_id = sp.target_object_id
            JOIN sys.schemas ts ON ts.schema_id = tt.schema_id
            WHERE tt.is_ms_shipped = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var predicates = new List<CatalogSecurityPredicate>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            predicates.Add(new CatalogSecurityPredicate(
                PolicyQualifiedName: $"{reader.GetString(0)}.{reader.GetString(1)}",
                TargetTableQualifiedName: $"{reader.GetString(2)}.{reader.GetString(3)}",
                PredicateDefinitionText: await reader.IsDBNullAsync(4, cancellationToken) ? string.Empty : reader.GetString(4),
                IsFilterPredicate: string.Equals(reader.GetString(5), "FILTER", StringComparison.OrdinalIgnoreCase),
                IsPolicyEnabled: reader.GetBoolean(6),
                PredicateFunctionDefinition: await reader.IsDBNullAsync(7, cancellationToken) ? null : reader.GetString(7)));
        }

        return predicates;
    }

    private static async Task<List<string>> ReadMsShippedObjectNamesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, o.name AS object_name
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.is_ms_shipped = 1;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            names.Add($"{reader.GetString(0)}.{reader.GetString(1)}");
        }

        return names;
    }

    private static async Task<List<TemporalTablePair>> ReadTemporalTablePairsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT ps.name AS current_schema, pt.name AS current_table,
                   hs.name AS history_schema, ht.name AS history_table
            FROM sys.tables pt
            JOIN sys.schemas ps ON ps.schema_id = pt.schema_id
            JOIN sys.tables ht ON ht.object_id = pt.history_table_id
            JOIN sys.schemas hs ON hs.schema_id = ht.schema_id
            WHERE pt.temporal_type = 2 AND pt.is_ms_shipped = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var pairs = new List<TemporalTablePair>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            pairs.Add(new TemporalTablePair(
                CurrentTableQualifiedName: $"{reader.GetString(0)}.{reader.GetString(1)}",
                HistoryTableQualifiedName: $"{reader.GetString(2)}.{reader.GetString(3)}"));
        }

        return pairs;
    }

    private static async Task<List<(string SchemaName, string FunctionName, List<CatalogColumn> Columns)>> ReadClrTableValuedFunctionShapesAsync(
        SqlConnection connection, SkipLedger skipLedger, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT o.object_id, s.name AS schema_name, o.name AS function_name, c.name AS column_name,
                   COALESCE(bt.name, ty.name) AS type_name, c.max_length, c.precision, c.scale, c.collation_name, c.is_nullable
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.columns c ON c.object_id = o.object_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            LEFT JOIN sys.types bt ON bt.user_type_id = ty.system_type_id AND ty.is_user_defined = 1 AND ty.is_assembly_type = 0 AND ty.is_table_type = 0
            WHERE o.type = 'FT' AND o.is_ms_shipped = 0
            ORDER BY o.object_id, c.column_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var byFunction = new Dictionary<int, (string SchemaName, string FunctionName, List<CatalogColumn> Columns)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var objectId = reader.GetInt32(0);
            var schemaName = reader.GetString(1);
            var functionName = reader.GetString(2);
            var columnName = reader.GetString(3);
            var typeName = reader.GetString(4);
            var maxLength = reader.GetInt16(5);
            var precision = reader.GetByte(6);
            var scale = reader.GetByte(7);
            var collationName = await reader.IsDBNullAsync(8, cancellationToken) ? null : reader.GetString(8);
            var isNullable = reader.GetBoolean(9);

            var type = LiveTypeMapper.BuildType(typeName, maxLength, precision, scale, collationName);
            if (type is null)
            {
                skipLedger.Record(
                    AnalysisPass.Catalog, $"{schemaName}.{functionName}", 0, 0,
                    "live column type",
                    $"'{columnName}' has sys.types name '{typeName}', which this pass does not map to a scalar comparison type (CLR UDT, geography/geometry, hierarchyid, or similar) - type left UNKNOWN.");
            }

            if (!byFunction.TryGetValue(objectId, out var entry))
            {
                entry = (schemaName, functionName, []);
                byFunction[objectId] = entry;
            }

            entry.Columns.Add(new CatalogColumn(columnName, type, isNullable, IsIdentity: false, IsComputed: false, IsPersisted: false));
        }

        return [.. byFunction.Values];
    }

    private static async Task<List<(string SchemaName, string TypeName, List<CatalogColumn> Columns, List<CatalogIndex> Indexes)>> ReadTableTypesAsync(
        SqlConnection connection, SkipLedger skipLedger, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT tt.user_type_id, tt.type_table_object_id, s.name AS schema_name, tt.name AS type_name, c.name AS column_name,
                   COALESCE(bt.name, ty.name) AS column_type_name, c.max_length, c.precision, c.scale, c.collation_name, c.is_nullable,
                   c.is_identity, c.is_computed, COALESCE(cc.is_persisted, CAST(0 AS bit)) AS is_persisted, c.is_ansi_padded
            FROM sys.table_types tt
            JOIN sys.schemas s ON s.schema_id = tt.schema_id
            JOIN sys.columns c ON c.object_id = tt.type_table_object_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            LEFT JOIN sys.types bt ON bt.user_type_id = ty.system_type_id AND ty.is_user_defined = 1 AND ty.is_assembly_type = 0 AND ty.is_table_type = 0
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            WHERE tt.is_user_defined = 1
            ORDER BY tt.user_type_id, c.column_id;
            """;

        var byType = new Dictionary<int, (int TypeTableObjectId, string SchemaName, string TypeName, List<CatalogColumn> Columns)>();
        await using (var command = connection.CreateReadOnlyCommand(sql))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var userTypeId = reader.GetInt32(0);
                var typeTableObjectId = reader.GetInt32(1);
                var schemaName = reader.GetString(2);
                var typeName = reader.GetString(3);
                var columnName = reader.GetString(4);
                var columnTypeName = reader.GetString(5);
                var maxLength = reader.GetInt16(6);
                var precision = reader.GetByte(7);
                var scale = reader.GetByte(8);
                var collationName = await reader.IsDBNullAsync(9, cancellationToken) ? null : reader.GetString(9);
                var isNullable = reader.GetBoolean(10);
                var isIdentity = reader.GetBoolean(11);
                var isComputed = reader.GetBoolean(12);
                var isPersisted = reader.GetBoolean(13);
                var isAnsiPadded = reader.GetBoolean(14);

                var type = LiveTypeMapper.BuildType(columnTypeName, maxLength, precision, scale, collationName);
                if (type is null)
                {
                    skipLedger.Record(
                        AnalysisPass.Catalog, $"{schemaName}.{typeName}", 0, 0,
                        "live column type",
                        $"'{columnName}' has sys.types name '{columnTypeName}', which this pass does not map to a scalar comparison type (CLR UDT, geography/geometry, hierarchyid, or similar) - type left UNKNOWN.");
                }

                if (!byType.TryGetValue(userTypeId, out var entry))
                {
                    entry = (typeTableObjectId, schemaName, typeName, []);
                    byType[userTypeId] = entry;
                }

                entry.Columns.Add(new CatalogColumn(columnName, type, isNullable, isIdentity, isComputed, isPersisted, IsAnsiPadded: isAnsiPadded));
            }
        }

        var indexesByObject = byType.Count > 0
            ? await ReadTableTypeIndexesAsync(connection, cancellationToken)
            : [];

        return byType.Values
            .Select(v => (
                v.SchemaName,
                v.TypeName,
                v.Columns,
                indexesByObject.TryGetValue(v.TypeTableObjectId, out var idxs) ? idxs : []))
            .ToList();
    }

    private static async Task<Dictionary<int, List<CatalogIndex>>> ReadTableTypeIndexesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT i.object_id, i.index_id, i.name AS index_name, i.type_desc, i.is_unique,
                   i.is_primary_key, i.is_unique_constraint, i.has_filter, i.is_disabled,
                   i.filter_definition, i.optimize_for_sequential_key,
                   ic.key_ordinal, ic.is_included_column, ic.index_column_id, c.name AS column_name,
                   ic.is_descending_key,
                   CAST(NULL AS sysname) AS partition_scheme_name,
                   CAST(NULL AS sysname) AS partitioning_column_name,
                   i.ignore_dup_key, i.allow_row_locks, i.allow_page_locks
            FROM sys.table_types tt
            JOIN sys.indexes i ON i.object_id = tt.type_table_object_id
            LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            LEFT JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE tt.is_user_defined = 1 AND i.type_desc <> 'HEAP' AND i.is_hypothetical = 0
            ORDER BY i.object_id, i.index_id, ic.index_column_id;
            """;

        var rowsByIndex = new Dictionary<(int ObjectId, int IndexId), IndexRow>();
        await using var command = connection.CreateReadOnlyCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            await AccumulateIndexRowAsync(reader, rowsByIndex, cancellationToken);
        }

        return BuildIndexesByTable(rowsByIndex, [], []);
    }

    private static async Task<List<(string QualifiedName, SqlType Type)>> ReadSequenceTypesAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, q.name AS sequence_name, COALESCE(bt.name, ty.name) AS type_name, q.precision, q.scale
            FROM sys.sequences q
            JOIN sys.schemas s ON s.schema_id = q.schema_id
            JOIN sys.types ty ON ty.user_type_id = q.user_type_id
            LEFT JOIN sys.types bt ON bt.user_type_id = ty.system_type_id AND ty.is_user_defined = 1
            WHERE q.is_ms_shipped = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var sequences = new List<(string, SqlType)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var type = LiveTypeMapper.BuildType(reader.GetString(2), maxLength: 0, reader.GetByte(3), reader.GetByte(4), collationName: null);
            if (type is not null)
            {
                sequences.Add(($"{reader.GetString(0)}.{reader.GetString(1)}", type));
            }
        }

        return sequences;
    }

    private static async Task<List<(string QualifiedName, SqlType? ReturnType)>> ReadClrScalarFunctionReturnTypesAsync(
        SqlConnection connection, string? databaseDefaultCollationName, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, o.name AS function_name,
                   COALESCE(bt.name, ty.name) AS type_name, p.max_length, p.precision, p.scale
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.parameters p ON p.object_id = o.object_id AND p.parameter_id = 0
            JOIN sys.types ty ON ty.user_type_id = p.user_type_id
            LEFT JOIN sys.types bt ON bt.user_type_id = ty.system_type_id AND ty.is_user_defined = 1 AND ty.is_assembly_type = 0 AND ty.is_table_type = 0
            WHERE o.type = 'FS' AND o.is_ms_shipped = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var returnTypes = new List<(string, SqlType?)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var qualifiedName = $"{reader.GetString(0)}.{reader.GetString(1)}";
            var typeName = reader.GetString(2);
            var maxLength = reader.GetInt16(3);
            var precision = reader.GetByte(4);
            var scale = reader.GetByte(5);

            var returnType = LiveTypeMapper.BuildType(typeName, maxLength, precision, scale, databaseDefaultCollationName);
            returnTypes.Add((qualifiedName, returnType));
        }

        return returnTypes;
    }

    private readonly record struct DatabaseSettings(
        Collation? DefaultCollation,
        int? CompatibilityLevel,
        bool IsParameterizationForced,
        bool? IsAutoCreateStatsOn,
        bool? IsAnsiNullDefaultOn,
        bool? IsLocalCursorDefault,
        bool? IsReadCommittedSnapshotOn,
        bool IsCdcEnabled);

    private static async Task<DatabaseSettings> ReadDatabaseSettingsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT
                collation_name,
                compatibility_level,
                is_parameterization_forced,
                is_auto_create_stats_on,
                is_ansi_null_default_on,
                is_local_cursor_default,
                is_read_committed_snapshot_on,
                is_cdc_enabled
            FROM sys.databases
            WHERE database_id = DB_ID();
            """;
        await using var command = connection.CreateReadOnlyCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return default;
        }

        var collation = await reader.IsDBNullAsync(0, cancellationToken)
            ? null
            : new Collation(reader.GetString(0), CollationSource.DatabaseDefaultFromDdl);
        int? compatLevel = await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetByte(1);
        var isParamForced = !await reader.IsDBNullAsync(2, cancellationToken) && reader.GetBoolean(2);
        bool? autoCreateStats = await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetBoolean(3);
        bool? ansiNullDefault = await reader.IsDBNullAsync(4, cancellationToken) ? null : reader.GetBoolean(4);
        bool? localCursorDefault = await reader.IsDBNullAsync(5, cancellationToken) ? null : reader.GetBoolean(5);
        bool? rcsi = await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetBoolean(6);
        var isCdcEnabled = !await reader.IsDBNullAsync(7, cancellationToken) && reader.GetBoolean(7);
        return new DatabaseSettings(collation, compatLevel, isParamForced, autoCreateStats, ansiNullDefault, localCursorDefault, rcsi, isCdcEnabled);
    }

    private static async Task<Collation?> ReadCatalogCollationAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateReadOnlyCommand(
            "SELECT TOP (1) collation_name FROM sys.all_columns WHERE object_id = OBJECT_ID('sys.objects') AND name = 'name';");
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is string name ? new Collation(name, CollationSource.DatabaseDefaultFromDdl) : null;
    }

    private static async Task<bool?> ReadIsLedgerOnAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateReadOnlyCommand(
            "SELECT ISNULL(database_row.facts.value('(/d/is_ledger_on)[1]', 'bit'), 0) FROM (SELECT (SELECT d.* FROM sys.databases AS d WHERE d.database_id = DB_ID() FOR XML PATH('d'), TYPE) AS facts) AS database_row;");
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is bool isLedgerOn ? isLedgerOn : null;
    }

    private static async Task ReadDataSpacesAsync(SqlConnection connection, DataSpaceCatalog spaces, CancellationToken cancellationToken)
    {
        await using (var command = connection.CreateReadOnlyCommand("SELECT name FROM sys.filegroups;"))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                spaces.AddFilegroup(reader.GetString(0));
            }
        }

        const string schemesSql = """
            SELECT ps.name, pf.name
            FROM sys.partition_schemes ps
            JOIN sys.partition_functions pf ON pf.function_id = ps.function_id;
            """;
        await using (var command = connection.CreateReadOnlyCommand(schemesSql))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                spaces.AddScheme(new CatalogPartitionScheme(reader.GetString(0), reader.GetString(1)));
            }
        }

        const string parametersSql = """
            SELECT pf.name, t.name, pp.max_length, pp.precision, pp.scale, pp.collation_name
            FROM sys.partition_functions pf
            JOIN sys.partition_parameters pp ON pp.function_id = pf.function_id
            JOIN sys.types t ON t.user_type_id = pp.system_type_id
            ORDER BY pf.name, pp.parameter_id;
            """;
        var parameters = new List<(string Function, SqlType? Type)>();
        await using (var command = connection.CreateReadOnlyCommand(parametersSql))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var collation = await reader.IsDBNullAsync(5, cancellationToken) ? null : reader.GetString(5);
                parameters.Add((reader.GetString(0), LiveTypeMapper.BuildType(reader.GetString(1), reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), collation)));
            }
        }

        foreach (var function in parameters.GroupBy(parameter => parameter.Function, StringComparer.Ordinal))
        {
            spaces.AddFunction(new CatalogPartitionFunction(function.Key, function.Select(parameter => parameter.Type).ToList()));
        }

        spaces.Complete = true;
    }

    private static async Task<(int? CatalogCollationType, bool? IsContained)> ReadCatalogCollationSettingsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateReadOnlyCommand(
            "SELECT ISNULL(database_row.facts.value('(/d/catalog_collation_type)[1]', 'int'), 0), CAST(CASE WHEN database_row.facts.value('(/d/containment)[1]', 'int') <> 0 THEN 1 ELSE 0 END AS bit) FROM (SELECT (SELECT d.* FROM sys.databases AS d WHERE d.database_id = DB_ID() FOR XML PATH('d'), TYPE) AS facts) AS database_row;");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetInt32(0), reader.GetBoolean(1)) : (null, null);
    }

    private static async Task<Collation?> ReadTempdbCollationAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateReadOnlyCommand(
            "SELECT collation_name FROM sys.databases WHERE name = N'tempdb' AND EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND containment = 0);");
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is string name ? new Collation(name, CollationSource.DatabaseDefaultFromDdl) : null;
    }

    private static readonly string[] BooleanScopedConfigurations =
    [
        "OPTIONAL_PARAMETER_OPTIMIZATION",
        "PARAMETER_SENSITIVE_PLAN_OPTIMIZATION",
        "DEFERRED_COMPILATION_TV",
        "INTERLEAVED_EXECUTION_TVF",
        "TSQL_SCALAR_UDF_INLINING",
        "PARAMETER_SNIFFING",
        "BATCH_MODE_ON_ROWSTORE",
        "BATCH_MODE_ADAPTIVE_JOINS",
        "BATCH_MODE_MEMORY_GRANT_FEEDBACK",
        "ROW_MODE_MEMORY_GRANT_FEEDBACK",
        "CE_FEEDBACK",
        "CE_FEEDBACK_FOR_EXPRESSIONS",
        "DOP_FEEDBACK",
        "MEMORY_GRANT_FEEDBACK_PERCENTILE_GRANT",
        "MEMORY_GRANT_FEEDBACK_PERSISTENCE",
        "OPTIMIZED_PLAN_FORCING",
    ];

    private static async Task<List<string>> ReadDisabledScopedConfigurationsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            var names = string.Join(", ", BooleanScopedConfigurations.Select(name => $"N'{name}'"));
            await using var command = connection.CreateReadOnlyCommand(
                $"SELECT name FROM sys.database_scoped_configurations WHERE name IN ({names}) AND is_value_default = 0 AND LOWER(CAST(value AS NVARCHAR(60))) IN (N'0', N'off');");
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var disabled = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
            {
                disabled.Add(reader.GetString(0));
            }

            return disabled;
        }
        catch (SqlException)
        {
            return [];
        }
    }

    private static async Task<int?> ReadScopedMaxDegreeOfParallelismAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateReadOnlyCommand("SELECT TRY_CAST(value AS INT) FROM sys.database_scoped_configurations WHERE name = N'MAXDOP';");
            return await command.ExecuteScalarAsync(cancellationToken) is int degree ? degree : null;
        }
        catch (SqlException)
        {
            return null;
        }
    }

    private static async Task<bool> ReadQueryOptimizerHotfixesEnabledAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateReadOnlyCommand(
                "SELECT 1 FROM sys.database_scoped_configurations WHERE name = N'QUERY_OPTIMIZER_HOTFIXES' AND LOWER(CAST(value AS NVARCHAR(60))) IN (N'1', N'on');");
            return await command.ExecuteScalarAsync(cancellationToken) is not null;
        }
        catch (SqlException)
        {
            return false;
        }
    }

    private static async Task<bool?> ReadLegacyCardinalityEstimationAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateReadOnlyCommand(
                "SELECT CASE WHEN LOWER(CAST(value AS NVARCHAR(60))) IN (N'1', N'on') THEN 1 ELSE 0 END FROM sys.database_scoped_configurations WHERE name = N'LEGACY_CARDINALITY_ESTIMATION';");
            return await command.ExecuteScalarAsync(cancellationToken) is int on && on == 1;
        }
        catch (SqlException)
        {
            return null;
        }
    }

    private static async Task<IReadOnlySet<int>?> ReadEnabledGlobalTraceFlagsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateGlobalTraceStatusCommand();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var flags = new HashSet<int>();
            while (await reader.ReadAsync(cancellationToken))
            {
                if (Convert.ToInt32(reader["Status"], System.Globalization.CultureInfo.InvariantCulture) == 1
                    && Convert.ToInt32(reader["Global"], System.Globalization.CultureInfo.InvariantCulture) == 1)
                {
                    flags.Add(Convert.ToInt32(reader["TraceFlag"], System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            return flags;
        }
        catch (SqlException)
        {
            return null;
        }
    }

    private static async Task ReadPlanGuidesAsync(SqlConnection connection, DatabaseCatalog catalog, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateReadOnlyCommand("""
                SELECT g.name, g.scope_type_desc,
                       CASE WHEN g.scope_object_id IS NULL THEN NULL ELSE OBJECT_SCHEMA_NAME(g.scope_object_id) + N'.' + OBJECT_NAME(g.scope_object_id) END,
                       g.query_text, g.hints
                FROM sys.plan_guides AS g
                WHERE g.is_disabled = 0;
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                catalog.PlanGuides.Add(new CatalogPlanGuide(
                    reader.GetString(0),
                    reader.GetString(1),
                    await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2),
                    reader.GetString(3),
                    await reader.IsDBNullAsync(4, cancellationToken) ? null : reader.GetString(4)));
            }
        }
        catch (SqlException)
        {
            catalog.PlanGuidesUnreadable = true;
        }
    }

    private const int InvalidObjectNameErrorNumber = 208;

    private static async Task ReadQueryStoreHintsAsync(SqlConnection connection, DatabaseCatalog catalog, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateReadOnlyCommand("""
                SELECT CASE WHEN q.object_id = 0 THEN NULL ELSE OBJECT_SCHEMA_NAME(q.object_id) + N'.' + OBJECT_NAME(q.object_id) END,
                       t.query_sql_text, h.query_hint_text
                FROM sys.query_store_query_hints AS h
                JOIN sys.query_store_query AS q ON q.query_id = h.query_id
                JOIN sys.query_store_query_text AS t ON t.query_text_id = q.query_text_id
                WHERE h.query_hint_text IS NOT NULL AND h.query_hint_text <> N'' AND h.last_query_hint_failure_reason = 0;
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                catalog.QueryStoreHints.Add(new CatalogQueryStoreHint(
                    await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2)));
            }
        }
        catch (SqlException ex)
        {
            catalog.QueryStoreHintsUnreadable = ex.Number != InvalidObjectNameErrorNumber;
        }
    }

    private static async Task<int?> ReadEngineMajorVersionAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateReadOnlyCommand("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS INT);");
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is int version ? version : null;
    }

    private static async Task<bool?> ReadIsNestedTriggersEnabledAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateReadOnlyCommand(
            "SELECT value_in_use FROM sys.configurations WHERE name = 'nested triggers';");
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result switch
        {
            int intValue => intValue != 0,
            bool boolValue => boolValue,
            _ => null,
        };
    }

    private static async Task<bool?> ReadIsDisallowResultsFromTriggersEnabledAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateReadOnlyCommand(
            "SELECT value_in_use FROM sys.configurations WHERE name = 'disallow results from triggers';");
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result switch
        {
            int intValue => intValue != 0,
            bool boolValue => boolValue,
            _ => null,
        };
    }

    private static async Task<List<(string QualifiedName, SqlType UnderlyingType)>> ReadTypeAliasesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, t.name AS alias_name, bt.name AS base_type_name,
                   t.max_length, t.precision, t.scale, t.collation_name
            FROM sys.types t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.types bt ON bt.system_type_id = t.system_type_id AND bt.user_type_id = bt.system_type_id
            WHERE t.is_user_defined = 1 AND t.is_table_type = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var aliases = new List<(string, SqlType)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var baseTypeName = reader.GetString(2);
            var maxLength = reader.GetInt16(3);
            var precision = reader.GetByte(4);
            var scale = reader.GetByte(5);
            var collationName = await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetString(6);

            var underlyingType = LiveTypeMapper.BuildType(baseTypeName, maxLength, precision, scale, collationName);
            if (underlyingType is null)
            {
                continue;
            }

            aliases.Add(($"{reader.GetString(0)}.{reader.GetString(1)}", underlyingType));
        }

        return aliases;
    }

    private static async Task<List<(string QualifiedName, string TargetQualifiedName)>> ReadSynonymsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, syn.name AS synonym_name, syn.base_object_name
            FROM sys.synonyms syn
            JOIN sys.schemas s ON s.schema_id = syn.schema_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var synonyms = new List<(string, string)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var qualifiedName = $"{reader.GetString(0)}.{reader.GetString(1)}";
            var baseObjectName = reader.GetString(2);

            if (TryParseSchemaObjectName(baseObjectName) is { } targetQualifiedName)
            {
                synonyms.Add((qualifiedName, targetQualifiedName));
            }
        }

        return synonyms;
    }

    private static string? TryParseSchemaObjectName(string rawName)
    {
        var result = SqlScriptParser.ParseText("synonym-target", $"SELECT * FROM {rawName};");
        if (result.HasErrors || result.Fragment is not TSqlScript { Batches: [{ Statements: [SelectStatement { QueryExpression: QuerySpecification { FromClause.TableReferences: [NamedTableReference namedTable] } }] }] })
        {
            return null;
        }

        return SchemaObjectNameHelper.Qualify(namedTable.SchemaObject);
    }

    private static async Task<List<(int ObjectId, string SchemaName, string TableName, bool IsMemoryOptimized, bool IsSchemaOnlyDurability)>> ReadTablesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT t.object_id, s.name AS schema_name, t.name AS table_name, t.is_memory_optimized,
                   CAST(CASE WHEN t.is_memory_optimized = 1 AND t.durability = 1 THEN 1 ELSE 0 END AS bit)
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0
            ORDER BY s.name, t.name;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var tables = new List<(int, string, string, bool, bool)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tables.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4)));
        }

        return tables;
    }

    private static async Task<Dictionary<int, List<CatalogColumn>>> ReadColumnsAsync(
        SqlConnection connection, SkipLedger skipLedger, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT c.object_id, s.name AS schema_name, t.name AS table_name, c.name AS column_name,
                   COALESCE(bt.name, ty.name) AS type_name, c.max_length, c.precision, c.scale, c.collation_name,
                   c.is_nullable, c.is_identity, c.is_computed, cc.is_persisted, c.is_ansi_padded,
                   CONVERT(nvarchar(40), CONVERT(decimal(38,0), idc.seed_value)), CONVERT(nvarchar(40), CONVERT(decimal(38,0), idc.increment_value)),
                   CONVERT(nvarchar(40), CONVERT(decimal(38,0), idc.last_value)), c.encryption_type,
                   c.is_masked, mc.masking_function, c.generated_always_type, c.is_hidden,
                   CONVERT(bit, ISNULL(COLUMNPROPERTY(c.object_id, c.name, 'IsDeterministic'), 0)),
                   c.is_sparse, cc.definition
            FROM sys.columns c
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            LEFT JOIN sys.types bt ON bt.user_type_id = ty.system_type_id AND ty.is_user_defined = 1 AND ty.is_assembly_type = 0 AND ty.is_table_type = 0
            JOIN (
                SELECT object_id, schema_id, name, is_ms_shipped FROM sys.tables
                UNION ALL
                SELECT v.object_id, v.schema_id, v.name, v.is_ms_shipped FROM sys.views v
                WHERE EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = v.object_id AND i.index_id > 0)
            ) t ON t.object_id = c.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            LEFT JOIN sys.identity_columns idc ON idc.object_id = c.object_id AND idc.column_id = c.column_id
            LEFT JOIN sys.masked_columns mc ON mc.object_id = c.object_id AND mc.column_id = c.column_id
            WHERE t.is_ms_shipped = 0
            ORDER BY c.object_id, c.column_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var columnsByTable = new Dictionary<int, List<CatalogColumn>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var (objectId, column) = await ReadColumnAsync(reader, skipLedger, cancellationToken);

            if (!columnsByTable.TryGetValue(objectId, out var columns))
            {
                columns = [];
                columnsByTable[objectId] = columns;
            }

            columns.Add(column);
        }

        return columnsByTable;
    }

    private static async Task<(int ObjectId, CatalogColumn Column)> ReadColumnAsync(
        SqlDataReader reader, SkipLedger skipLedger, CancellationToken cancellationToken)
    {
        var objectId = reader.GetInt32(0);
        var schemaName = reader.GetString(1);
        var tableName = reader.GetString(2);
        var columnName = reader.GetString(3);
        var typeName = reader.GetString(4);
        var type = LiveTypeMapper.BuildType(typeName, reader.GetInt16(5), reader.GetByte(6), reader.GetByte(7), await ReadNullableStringAsync(reader, 8, cancellationToken));
        if (type is null)
        {
            skipLedger.Record(
                AnalysisPass.Catalog, $"{schemaName}.{tableName}", 0, 0,
                "live column type",
                $"'{columnName}' has sys.types name '{typeName}', which this pass does not map to a scalar comparison type (CLR UDT, geography/geometry, hierarchyid, or similar) - type left UNKNOWN.");
        }

        var encryptionType = await ReadEncryptionTypeAsync(reader, cancellationToken);
        var isMasked = reader.GetBoolean(18);
        var maskingFunctionLiteral = await ReadNullableStringAsync(reader, 19, cancellationToken);
        var maskingFunctionName = MaskingFunctionNameNormalizer.Normalize(maskingFunctionLiteral);
        var generatedAlwaysType = await reader.IsDBNullAsync(20, cancellationToken) ? 0 : reader.GetByte(20);
        var column = new CatalogColumn(
            columnName, type, reader.GetBoolean(9), reader.GetBoolean(10), reader.GetBoolean(11),
            !await reader.IsDBNullAsync(12, cancellationToken) && reader.GetBoolean(12), reader.GetBoolean(13),
            await ReadNullableDecimalAsync(reader, 14, cancellationToken),
            await ReadNullableDecimalAsync(reader, 15, cancellationToken),
            await ReadNullableDecimalAsync(reader, 16, cancellationToken), encryptionType,
            EnclaveSupport: ColumnEncryptionEnclaveSupport.Unknown,
            IsMasked: isMasked,
            MaskingFunctionName: maskingFunctionName,
            MaskingFunctionIdentity: MaskingFunctionNameNormalizer.Identity(maskingFunctionLiteral),
            IsGeneratedAlwaysPeriod: generatedAlwaysType is 1 or 2,
            IsHidden: reader.GetBoolean(21),
            IsDeterministic: reader.GetBoolean(22),
            IsSparse: reader.GetBoolean(23),
            ComputedDefinitionText: await ReadNullableStringAsync(reader, 24, cancellationToken));
        return (objectId, column);
    }

    private static async Task<string?> ReadNullableStringAsync(SqlDataReader reader, int ordinal, CancellationToken cancellationToken) =>
        await reader.IsDBNullAsync(ordinal, cancellationToken) ? null : reader.GetString(ordinal);

    private static async Task<decimal?> ReadNullableDecimalAsync(SqlDataReader reader, int ordinal, CancellationToken cancellationToken)
    {
        if (await reader.IsDBNullAsync(ordinal, cancellationToken))
        {
            return null;
        }

        var text = reader.GetString(ordinal);
        return decimal.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static async Task<SilentScan.Core.Catalog.ColumnEncryptionType> ReadEncryptionTypeAsync(
        SqlDataReader reader, CancellationToken cancellationToken)
    {
        if (await reader.IsDBNullAsync(17, cancellationToken))
        {
            return SilentScan.Core.Catalog.ColumnEncryptionType.None;
        }

        return reader.GetInt32(17) switch
        {
            1 => SilentScan.Core.Catalog.ColumnEncryptionType.Deterministic,
            2 => SilentScan.Core.Catalog.ColumnEncryptionType.Randomized,
            _ => SilentScan.Core.Catalog.ColumnEncryptionType.None,
        };
    }

    private static async Task<Dictionary<int, List<CatalogIndex>>> ReadIndexesAsync(
        SqlConnection connection,
        Dictionary<(int ObjectId, int IndexId), (long InRowDataPages, long UsedPages)> pageCountsByIndex,
        CancellationToken cancellationToken)
    {

        const string sql = """
            SELECT i.object_id, i.index_id, i.name AS index_name, i.type_desc, i.is_unique,
                   i.is_primary_key, i.is_unique_constraint, i.has_filter, i.is_disabled,
                   i.filter_definition, i.optimize_for_sequential_key,
                   ic.key_ordinal, ic.is_included_column, ic.index_column_id, c.name AS column_name,
                   ic.is_descending_key,
                   CASE WHEN ds.type = 'PS' THEN ds.name ELSE NULL END AS partition_scheme_name,
                   pc.name AS partitioning_column_name, i.ignore_dup_key,
                   i.allow_row_locks, i.allow_page_locks
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            LEFT JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            LEFT JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
            LEFT JOIN sys.index_columns pic ON pic.object_id = i.object_id AND pic.index_id = i.index_id AND pic.partition_ordinal = 1
            LEFT JOIN sys.columns pc ON pc.object_id = pic.object_id AND pc.column_id = pic.column_id
            WHERE t.is_ms_shipped = 0 AND i.type_desc <> 'HEAP' AND i.is_hypothetical = 0
            ORDER BY i.object_id, i.index_id, ic.index_column_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var rowsByIndex = new Dictionary<(int ObjectId, int IndexId), IndexRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            await AccumulateIndexRowAsync(reader, rowsByIndex, cancellationToken);
        }

        await reader.CloseAsync();
        var jsonPaths = rowsByIndex.Values.Any(row => IsJsonIndexType(row.TypeDesc))
            ? await ReadJsonIndexPathsAsync(connection, cancellationToken)
            : [];
        return BuildIndexesByTable(rowsByIndex, jsonPaths, pageCountsByIndex);
    }

    private static bool IsJsonIndexType(string typeDesc) => string.Equals(typeDesc, "JSON", StringComparison.OrdinalIgnoreCase);

    private static async Task<Dictionary<(int ObjectId, int IndexId), List<string>>> ReadJsonIndexPathsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = "SELECT object_id, index_id, path FROM sys.json_index_paths ORDER BY object_id, index_id, path;";

        await using var command = connection.CreateReadOnlyCommand(sql);

        var paths = new Dictionary<(int ObjectId, int IndexId), List<string>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = (reader.GetInt32(0), reader.GetInt32(1));
            if (!paths.TryGetValue(key, out var list))
            {
                list = [];
                paths[key] = list;
            }

            list.Add(reader.GetString(2));
        }

        return paths;
    }

    private static void AddIndexColumn(SqlDataReader reader, IndexRow row)
    {
        var isIncluded = reader.GetBoolean(12);
        var columnName = reader.GetString(14);
        var keyOrdinal = reader.GetByte(11);
        if (!isIncluded && keyOrdinal == 0 && IsSpecialKeyIndexType(row.TypeDesc))
        {
            var isDescending = reader.GetBoolean(15);
            row.KeyColumns.Add(((byte)Math.Clamp(reader.GetInt32(13), 1, 255), columnName, isDescending));
        }
        else if (isIncluded || keyOrdinal == 0)
        {
            row.IncludedColumns.Add(columnName);
        }
        else
        {
            var isDescending = reader.GetBoolean(15);
            row.KeyColumns.Add((keyOrdinal, columnName, isDescending));
        }
    }

    private static bool IsSpecialKeyIndexType(string typeDesc) =>
        string.Equals(typeDesc, "JSON", StringComparison.OrdinalIgnoreCase)
        || string.Equals(typeDesc, "XML", StringComparison.OrdinalIgnoreCase)
        || string.Equals(typeDesc, "SPATIAL", StringComparison.OrdinalIgnoreCase)
        || string.Equals(typeDesc, "VECTOR", StringComparison.OrdinalIgnoreCase);

    private static async Task AccumulateIndexRowAsync(
        SqlDataReader reader,
        Dictionary<(int ObjectId, int IndexId), IndexRow> rowsByIndex,
        CancellationToken cancellationToken)
    {
        var objectId = reader.GetInt32(0);
        var indexId = reader.GetInt32(1);
        var key = (objectId, indexId);

        if (!rowsByIndex.TryGetValue(key, out var row))
        {
            var indexName = await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2);
            var filterDefinition = await reader.IsDBNullAsync(9, cancellationToken) ? null : reader.GetString(9);
            var partitionSchemeName = await reader.IsDBNullAsync(16, cancellationToken) ? null : reader.GetString(16);
            var partitioningColumnName = await reader.IsDBNullAsync(17, cancellationToken) ? null : reader.GetString(17);
            row = new IndexRow(
                Name: indexName,
                TypeDesc: reader.GetString(3),
                IsUnique: reader.GetBoolean(4),
                IsPrimaryKey: reader.GetBoolean(5),
                IsUniqueConstraint: reader.GetBoolean(6),
                HasFilter: reader.GetBoolean(7),
                IsDisabled: reader.GetBoolean(8),
                KeyColumns: [],
                IncludedColumns: [],
                FilterDefinition: filterDefinition,
                OptimizeForSequentialKey: reader.GetBoolean(10),
                PartitionSchemeName: partitionSchemeName,
                PartitioningColumnName: partitioningColumnName,
                IgnoreDupKey: reader.GetBoolean(18),
                AllowRowLocks: reader.GetBoolean(19),
                AllowPageLocks: reader.GetBoolean(20));
            rowsByIndex[key] = row;
        }

        if (await reader.IsDBNullAsync(14, cancellationToken))
        {

            return;
        }

        AddIndexColumn(reader, row);

    }

    private static Dictionary<int, List<CatalogIndex>> BuildIndexesByTable(
        Dictionary<(int ObjectId, int IndexId), IndexRow> rowsByIndex,
        Dictionary<(int ObjectId, int IndexId), List<string>> jsonPaths,
        Dictionary<(int ObjectId, int IndexId), (long InRowDataPages, long UsedPages)> pageCountsByIndex)
    {
        var indexesByTable = new Dictionary<int, List<CatalogIndex>>();
        foreach (var ((objectId, indexId), row) in rowsByIndex)
        {
            var kind = ClassifyIndexKind(row);

            var orderedKeyColumnRows = row.KeyColumns.OrderBy(k => k.Ordinal).ToList();
            var orderedKeyColumns = orderedKeyColumnRows.Select(k => k.Name).ToList();
            var orderedDescendingFlags = orderedKeyColumnRows.Select(k => k.IsDescending).ToList();

            var index = new CatalogIndex(
                Name: row.Name,
                Kind: kind,
                IsUnique: row.IsUnique,
                KeyColumns: orderedKeyColumns,
                IncludedColumns: row.IncludedColumns,
                IsFiltered: row.HasFilter,
                IsColumnstore: row.TypeDesc.Contains("COLUMNSTORE", StringComparison.OrdinalIgnoreCase),
                IsDisabled: row.IsDisabled,
                IsClustered: row.TypeDesc.StartsWith("CLUSTERED", StringComparison.OrdinalIgnoreCase),
                FilterDefinition: row.FilterDefinition,
                KeyColumnIsDescendingRaw: orderedKeyColumns.Count > 0 ? orderedDescendingFlags : [],
                OptimizeForSequentialKey: row.OptimizeForSequentialKey,
                PartitionSchemeName: row.PartitionSchemeName,
                PartitioningColumnName: row.PartitioningColumnName,
                IgnoreDupKey: row.IgnoreDupKey,
                IsXmlIndex: string.Equals(row.TypeDesc, "XML", StringComparison.OrdinalIgnoreCase),
                IsSpatialIndex: string.Equals(row.TypeDesc, "SPATIAL", StringComparison.OrdinalIgnoreCase),
                AllowRowLocks: row.AllowRowLocks,
                AllowPageLocks: row.AllowPageLocks,
                IsHash: string.Equals(row.TypeDesc, "NONCLUSTERED HASH", StringComparison.OrdinalIgnoreCase),
                IndexId: indexId,
                IsJsonIndex: IsJsonIndexType(row.TypeDesc),
                IsVectorIndex: string.Equals(row.TypeDesc, "VECTOR", StringComparison.OrdinalIgnoreCase),
                JsonPaths: jsonPaths.GetValueOrDefault((objectId, indexId)),
                PageCount: pageCountsByIndex.TryGetValue((objectId, indexId), out var pageCount) ? (pageCount.InRowDataPages > 0 ? pageCount.InRowDataPages : pageCount.UsedPages) : null);

            if (!indexesByTable.TryGetValue(objectId, out var indexes))
            {
                indexes = [];
                indexesByTable[objectId] = indexes;
            }

            indexes.Add(index);
        }

        return indexesByTable;
    }

    private static async Task<Dictionary<int, List<CatalogStatisticsInfo>>> ReadStatisticsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.object_id, s.stats_id, s.name, s.no_recompute, s.auto_created, c.name AS column_name, s.filter_definition,
                   sch.name AS schema_name, o.name AS table_name
            FROM sys.stats s
            JOIN sys.objects o ON o.object_id = s.object_id AND o.type IN ('U', 'V')
            JOIN sys.schemas sch ON sch.schema_id = o.schema_id
            JOIN sys.stats_columns sc ON sc.object_id = s.object_id AND sc.stats_id = s.stats_id
            JOIN sys.columns c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
            WHERE o.is_ms_shipped = 0
            ORDER BY s.object_id, s.stats_id, sc.stats_column_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var rowsByStat = new Dictionary<(int ObjectId, int StatsId), (string Name, bool NoRecompute, bool IsAutoCreated, List<string> KeyColumns, string? Filter, string SchemaName, string TableName)>();
        var statOrderByTable = new Dictionary<int, List<(int ObjectId, int StatsId)>>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var objectId = reader.GetInt32(0);
                var statsId = reader.GetInt32(1);
                var key = (objectId, statsId);

                if (!rowsByStat.TryGetValue(key, out var row))
                {
                    row = (
                        reader.GetString(2),
                        reader.GetBoolean(3),
                        reader.GetBoolean(4),
                        [],
                        await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetString(6),
                        reader.GetString(7),
                        reader.GetString(8));
                    rowsByStat[key] = row;

                    if (!statOrderByTable.TryGetValue(objectId, out var order))
                    {
                        order = [];
                        statOrderByTable[objectId] = order;
                    }

                    order.Add(key);
                }

                row.KeyColumns.Add(reader.GetString(5));
            }
        }

        var propertiesByStat = await ReadStatisticsPropertiesAsync(connection, cancellationToken);
        var histogramsByStat = await ReadStatisticsHistogramsAsync(connection, cancellationToken);
        var densityVectorsByStat = await ReadStatisticsDensityVectorsAsync(connection, rowsByStat, propertiesByStat, cancellationToken);
        var statsStreamsByStat = await ReadStatisticsStatsStreamsAsync(connection, rowsByStat, propertiesByStat, cancellationToken);

        var statisticsByTable = new Dictionary<int, List<CatalogStatisticsInfo>>();
        foreach (var (objectId, order) in statOrderByTable)
        {
            statisticsByTable[objectId] = order
                .Select(key =>
                {
                    var row = rowsByStat[key];
                    return new CatalogStatisticsInfo(
                        row.Name,
                        row.NoRecompute,
                        row.IsAutoCreated,
                        row.KeyColumns,
                        row.Filter,
                        propertiesByStat.GetValueOrDefault(key),
                        histogramsByStat.GetValueOrDefault(key),
                        densityVectorsByStat.GetValueOrDefault(key),
                        statsStreamsByStat.GetValueOrDefault(key));
                })
                .ToList();
        }

        return statisticsByTable;
    }

    private static async Task<Dictionary<(int ObjectId, int StatsId), CatalogStatisticsProperties>> ReadStatisticsPropertiesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.object_id, s.stats_id, sp.rows, sp.rows_sampled, sp.steps, sp.unfiltered_rows, sp.modification_counter, sp.last_updated
            FROM sys.stats s
            JOIN sys.objects o ON o.object_id = s.object_id AND o.type IN ('U', 'V')
            CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
            WHERE o.is_ms_shipped = 0;
            """;

        var result = new Dictionary<(int ObjectId, int StatsId), CatalogStatisticsProperties>();
        try
        {
            await using var command = connection.CreateReadOnlyCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = (reader.GetInt32(0), reader.GetInt32(1));
                result[key] = new CatalogStatisticsProperties(
                    Rows: await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetInt64(2),
                    RowsSampled: await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetInt64(3),
                    Steps: await reader.IsDBNullAsync(4, cancellationToken) ? null : reader.GetInt32(4),
                    UnfilteredRows: await reader.IsDBNullAsync(5, cancellationToken) ? null : reader.GetInt64(5),
                    ModificationCounter: await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetInt64(6),
                    LastUpdated: await reader.IsDBNullAsync(7, cancellationToken) ? null : reader.GetDateTime(7));
            }
        }
        catch (SqlException)
        {
            return result;
        }

        return result;
    }

    private static async Task<Dictionary<(int ObjectId, int StatsId), List<CatalogHistogramStep>>> ReadStatisticsHistogramsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.object_id, s.stats_id, h.step_number, h.range_high_key,
                   h.range_rows, h.equal_rows, h.distinct_range_rows, h.average_range_rows
            FROM sys.stats s
            JOIN sys.objects o ON o.object_id = s.object_id AND o.type IN ('U', 'V')
            CROSS APPLY sys.dm_db_stats_histogram(s.object_id, s.stats_id) h
            WHERE o.is_ms_shipped = 0
            ORDER BY s.object_id, s.stats_id, h.step_number;
            """;

        var result = new Dictionary<(int ObjectId, int StatsId), List<CatalogHistogramStep>>();
        try
        {
            await using var command = connection.CreateReadOnlyCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = (reader.GetInt32(0), reader.GetInt32(1));
                if (!result.TryGetValue(key, out var steps))
                {
                    steps = [];
                    result[key] = steps;
                }

                steps.Add(await ReadHistogramStepAsync(reader, cancellationToken));
            }
        }
        catch (SqlException)
        {
            return result;
        }

        return result;
    }

    private static async Task<CatalogHistogramStep> ReadHistogramStepAsync(
        SqlDataReader reader,
        CancellationToken cancellationToken)
    {
        var rangeHighKey = await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetValue(3);
        var rangeHighKeyText = rangeHighKey is null ? null : Convert.ToString(rangeHighKey, CultureInfo.InvariantCulture);
        return new CatalogHistogramStep(
            RangeHighKey: rangeHighKey,
            RangeHighKeyText: rangeHighKeyText,
            RangeRows: await ReadDoubleOrZeroAsync(reader, 4, cancellationToken),
            EqualRows: await ReadDoubleOrZeroAsync(reader, 5, cancellationToken),
            DistinctRangeRows: await ReadDoubleOrZeroAsync(reader, 6, cancellationToken),
            AverageRangeRows: await ReadDoubleOrZeroAsync(reader, 7, cancellationToken));
    }

    private static async Task<double> ReadDoubleOrZeroAsync(
        SqlDataReader reader,
        int ordinal,
        CancellationToken cancellationToken) =>
        await reader.IsDBNullAsync(ordinal, cancellationToken)
            ? 0.0
            : Convert.ToDouble(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    private static async Task<Dictionary<(int ObjectId, int StatsId), byte[]>> ReadStatisticsStatsStreamsAsync(
        SqlConnection connection,
        Dictionary<(int ObjectId, int StatsId), (string Name, bool NoRecompute, bool IsAutoCreated, List<string> KeyColumns, string? Filter, string SchemaName, string TableName)> rowsByStat,
        Dictionary<(int ObjectId, int StatsId), CatalogStatisticsProperties> propertiesByStat,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT sc.object_id, sc.stats_id
            FROM sys.stats_columns sc
            JOIN sys.columns c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
            JOIN sys.objects o ON o.object_id = sc.object_id AND o.type IN ('U', 'V')
            WHERE sc.stats_column_id = 1 AND c.system_type_id IN (167, 175, 231, 239) AND o.is_ms_shipped = 0;
            """;

        var result = new Dictionary<(int ObjectId, int StatsId), byte[]>();
        var stringLeading = new HashSet<(int ObjectId, int StatsId)>();
        try
        {
            await using var command = connection.CreateReadOnlyCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                stringLeading.Add((reader.GetInt32(0), reader.GetInt32(1)));
            }
        }
        catch (SqlException)
        {
            return result;
        }

        foreach (var (key, row) in rowsByStat)
        {
            if (!stringLeading.Contains(key) || (propertiesByStat.TryGetValue(key, out var props) && props.Steps is <= 0))
            {
                continue;
            }

            try
            {
                await using var command = connection.CreateShowStatisticsStatsStreamCommand(row.SchemaName, row.TableName, row.Name);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken) && !await reader.IsDBNullAsync(0, cancellationToken))
                {
                    result[key] = (byte[])reader.GetValue(0);
                }
            }
            catch (SqlException)
            {
                continue;
            }
        }

        return result;
    }

    private static async Task<Dictionary<(int ObjectId, int StatsId), List<CatalogDensityVectorEntry>>> ReadStatisticsDensityVectorsAsync(
        SqlConnection connection,
        Dictionary<(int ObjectId, int StatsId), (string Name, bool NoRecompute, bool IsAutoCreated, List<string> KeyColumns, string? Filter, string SchemaName, string TableName)> rowsByStat,
        Dictionary<(int ObjectId, int StatsId), CatalogStatisticsProperties> propertiesByStat,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<(int ObjectId, int StatsId), List<CatalogDensityVectorEntry>>();
        foreach (var (key, row) in rowsByStat)
        {
            if (propertiesByStat.TryGetValue(key, out var props) && props.Steps is <= 0)
            {
                continue;
            }

            try
            {
                await using var command = connection.CreateShowStatisticsDensityVectorCommand(row.SchemaName, row.TableName, row.Name);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var entries = new List<CatalogDensityVectorEntry>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    var allDensity = await reader.IsDBNullAsync(0, cancellationToken) ? 0.0 : Convert.ToDouble(reader.GetValue(0), CultureInfo.InvariantCulture);
                    var avgLength = await reader.IsDBNullAsync(1, cancellationToken) ? 0.0 : Convert.ToDouble(reader.GetValue(1), CultureInfo.InvariantCulture);
                    var columnsRaw = await reader.IsDBNullAsync(2, cancellationToken) ? string.Empty : reader.GetString(2);
                    var columns = columnsRaw.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    entries.Add(new CatalogDensityVectorEntry(columns, allDensity, avgLength));
                }

                if (entries.Count > 0)
                {
                    result[key] = entries;
                }
            }
            catch (SqlException)
            {
                continue;
            }
        }

        return result;
    }

    private static async Task<Dictionary<(int ObjectId, int IndexId), (long InRowDataPages, long UsedPages)>> ReadIndexPageCountsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT ps.object_id, ps.index_id, SUM(ps.in_row_data_page_count), SUM(ps.used_page_count)
            FROM sys.dm_db_partition_stats ps
            JOIN sys.objects o ON o.object_id = ps.object_id AND o.type IN ('U', 'V')
            WHERE o.is_ms_shipped = 0
            GROUP BY ps.object_id, ps.index_id;
            """;

        var pageCounts = new Dictionary<(int ObjectId, int IndexId), (long InRowDataPages, long UsedPages)>();
        try
        {
            await using var command = connection.CreateReadOnlyCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                pageCounts[(reader.GetInt32(0), reader.GetInt32(1))] = (reader.GetInt64(2), reader.GetInt64(3));
            }
        }
        catch (SqlException)
        {
            return pageCounts;
        }

        return pageCounts;
    }

    private static long? ResolveTableDataPageCount(
        Dictionary<(int ObjectId, int IndexId), (long InRowDataPages, long UsedPages)> pageCountsByIndex,
        int objectId)
    {
        if (pageCountsByIndex.TryGetValue((objectId, 1), out var clustered))
        {
            return clustered.InRowDataPages > 0 ? clustered.InRowDataPages : clustered.UsedPages;
        }

        if (pageCountsByIndex.TryGetValue((objectId, 0), out var heap))
        {
            return heap.InRowDataPages > 0 ? heap.InRowDataPages : heap.UsedPages;
        }

        var lowestIndexId = int.MaxValue;
        (long InRowDataPages, long UsedPages)? fallback = null;
        foreach (var ((objId, idxId), counts) in pageCountsByIndex)
        {
            if (objId == objectId && idxId < lowestIndexId)
            {
                lowestIndexId = idxId;
                fallback = counts;
            }
        }

        if (fallback is { } fb)
        {
            return fb.InRowDataPages > 0 ? fb.InRowDataPages : fb.UsedPages;
        }

        return null;
    }

    private static async Task<ServerOptimizerConfig?> ReadServerOptimizerConfigAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string configSql = """
            SELECT
                MAX(CASE WHEN c.name = N'cost threshold for parallelism' THEN CAST(c.value_in_use AS int) END),
                MAX(CASE WHEN c.name = N'max degree of parallelism' THEN CAST(c.value_in_use AS int) END),
                MAX(CASE WHEN c.name = N'max server memory (MB)' THEN CAST(c.value_in_use AS bigint) END),
                MAX(CASE WHEN c.name = N'min memory per query (KB)' THEN CAST(c.value_in_use AS int) END)
            FROM sys.configurations c
            WHERE c.name IN (
                N'cost threshold for parallelism',
                N'max degree of parallelism',
                N'max server memory (MB)',
                N'min memory per query (KB)');
            """;

        try
        {
            int ctp;
            int maxDop;
            long configuredMaxMemMb;
            var minMemoryPerQueryKb = 1024;
            await using (var command = connection.CreateReadOnlyCommand(configSql))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken)
                    || await reader.IsDBNullAsync(0, cancellationToken)
                    || await reader.IsDBNullAsync(1, cancellationToken)
                    || await reader.IsDBNullAsync(2, cancellationToken))
                {
                    return null;
                }

                ctp = reader.GetInt32(0);
                maxDop = reader.GetInt32(1);
                configuredMaxMemMb = reader.GetInt64(2);
                if (!await reader.IsDBNullAsync(3, cancellationToken))
                {
                    minMemoryPerQueryKb = reader.GetInt32(3);
                }
            }

            var cpuCount = 4;
            int? schedulerCount = null;
            var physicalMemMb = configuredMaxMemMb;
            try
            {
                await using var sysInfoCmd = connection.CreateReadOnlyCommand("SELECT cpu_count, physical_memory_kb / 1024, scheduler_count FROM sys.dm_os_sys_info;");
                await using var sysInfoReader = await sysInfoCmd.ExecuteReaderAsync(cancellationToken);
                if (await sysInfoReader.ReadAsync(cancellationToken) && !await sysInfoReader.IsDBNullAsync(0, cancellationToken))
                {
                    cpuCount = sysInfoReader.GetInt32(0);
                    if (!await sysInfoReader.IsDBNullAsync(1, cancellationToken))
                    {
                        physicalMemMb = sysInfoReader.GetInt64(1);
                    }

                    if (!await sysInfoReader.IsDBNullAsync(2, cancellationToken))
                    {
                        schedulerCount = sysInfoReader.GetInt32(2);
                    }
                }
            }
            catch (SqlException)
            {
                physicalMemMb = configuredMaxMemMb;
            }

            var effectiveMaxMemMb = physicalMemMb > 0 ? Math.Min(configuredMaxMemMb, physicalMemMb) : configuredMaxMemMb;
            return new ServerOptimizerConfig(
                CostThresholdForParallelism: ctp,
                ServerMaxDegreeOfParallelism: maxDop,
                CpuCount: cpuCount,
                MaxServerMemoryMb: effectiveMaxMemMb,
                MinMemoryPerQueryKb: minMemoryPerQueryKb,
                SchedulerCount: schedulerCount);
        }
        catch (SqlException)
        {
            return null;
        }
    }

    private static async Task<Dictionary<int, long>> ReadTableRowCountsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT ps.object_id, ps.index_id, SUM(ps.row_count)
            FROM sys.dm_db_partition_stats ps
            JOIN sys.objects o ON o.object_id = ps.object_id AND o.type IN ('U', 'V')
            LEFT JOIN sys.tables t ON t.object_id = o.object_id
            WHERE o.is_ms_shipped = 0 AND (ps.index_id IN (0, 1) OR t.is_memory_optimized = 1)
            GROUP BY ps.object_id, ps.index_id
            ORDER BY ps.object_id, ps.index_id;
            """;

        var rowCountByTable = new Dictionary<int, long>();
        try
        {
            await using var command = connection.CreateReadOnlyCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rowCountByTable.TryAdd(reader.GetInt32(0), reader.GetInt64(2));
            }
        }
        catch (SqlException)
        {
            return rowCountByTable;
        }

        return rowCountByTable;
    }

    private static async Task<Dictionary<int, (string Name, bool IsReadOnly)>> ReadTableFilegroupsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT t.object_id, fg.name, fg.is_read_only
            FROM sys.tables t
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id IN (0, 1)
            JOIN sys.filegroups fg ON fg.data_space_id = i.data_space_id
            WHERE t.is_ms_shipped = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var filegroupByTable = new Dictionary<int, (string Name, bool IsReadOnly)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            filegroupByTable[reader.GetInt32(0)] = (reader.GetString(1), reader.GetBoolean(2));
        }

        return filegroupByTable;
    }

    private static async Task<Dictionary<int, (string? Scheme, string? Column)>> ReadTablePartitionSchemesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT t.object_id, ps.name, pc.name
            FROM sys.tables t
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id IN (0, 1)
            JOIN sys.partition_schemes ps ON ps.data_space_id = i.data_space_id
            LEFT JOIN sys.index_columns pic ON pic.object_id = i.object_id AND pic.index_id = i.index_id AND pic.partition_ordinal = 1
            LEFT JOIN sys.columns pc ON pc.object_id = pic.object_id AND pc.column_id = pic.column_id
            WHERE t.is_ms_shipped = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var schemeByTable = new Dictionary<int, (string? Scheme, string? Column)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            schemeByTable[reader.GetInt32(0)] = (reader.GetString(1), await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2));
        }

        return schemeByTable;
    }

    private static async Task<List<(string SchemeName, int PartitionNumber, string FilegroupName)>> ReadPartitionFilegroupsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT ps.name, dds.destination_id, fg.name
            FROM sys.partition_schemes ps
            JOIN sys.destination_data_spaces dds ON dds.partition_scheme_id = ps.data_space_id
            JOIN sys.filegroups fg ON fg.data_space_id = dds.data_space_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var results = new List<(string, int, string)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));
        }

        return results;
    }

    private static async Task<HashSet<int>> ReadRuleConstraintTablesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT DISTINCT c.object_id
            FROM sys.columns c
            JOIN sys.tables t ON t.object_id = c.object_id
            WHERE t.is_ms_shipped = 0 AND c.rule_object_id <> 0;
            """;

        var tables = new HashSet<int>();
        try
        {
            await using var command = connection.CreateReadOnlyCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                tables.Add(reader.GetInt32(0));
            }
        }
        catch (SqlException)
        {
            return tables;
        }

        return tables;
    }

    private static async Task<HashSet<int>> ReadLedgerTablesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string probeSql = "SELECT COUNT(*) FROM sys.all_columns WHERE object_id = OBJECT_ID(N'sys.tables') AND name = N'ledger_type';";
        const string sql = "SELECT t.object_id FROM sys.tables t WHERE t.is_ms_shipped = 0 AND t.ledger_type > 0;";

        var tables = new HashSet<int>();
        try
        {
            await using (var probe = connection.CreateReadOnlyCommand(probeSql))
            {
                if ((int)(await probe.ExecuteScalarAsync(cancellationToken))! == 0)
                {
                    return tables;
                }
            }

            await using var command = connection.CreateReadOnlyCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                tables.Add(reader.GetInt32(0));
            }
        }
        catch (SqlException)
        {
            return tables;
        }

        return tables;
    }

    private static async Task<Dictionary<int, string?>> ReadFullTextIndexTablesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT fi.object_id, c.name
            FROM sys.fulltext_indexes fi
            LEFT JOIN sys.index_columns ic ON ic.object_id = fi.object_id AND ic.index_id = fi.unique_index_id AND ic.key_ordinal = 1
            LEFT JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var tables = new Dictionary<int, string?>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tables[reader.GetInt32(0)] = await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetString(1);
        }

        return tables;
    }

    private static async Task<Dictionary<int, List<string>>> ReadSemanticFullTextColumnsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT fic.object_id, c.name
            FROM sys.fulltext_index_columns AS fic
            JOIN sys.columns AS c ON c.object_id = fic.object_id AND c.column_id = fic.column_id
            WHERE fic.statistical_semantics = 1;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var columnsByTable = new Dictionary<int, List<string>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var objectId = reader.GetInt32(0);
            var columnName = reader.GetString(1);
            if (!columnsByTable.TryGetValue(objectId, out var columnNames))
            {
                columnNames = [];
                columnsByTable[objectId] = columnNames;
            }

            columnNames.Add(columnName);
        }

        return columnsByTable;
    }

    private static async Task<HashSet<int>> ReadCdcPartitionSwitchDisallowedTablesAsync(
        SqlConnection connection, bool isCdcEnabled, CancellationToken cancellationToken)
    {
        if (!isCdcEnabled)
        {
            return [];
        }

        const string sql = """
            SELECT DISTINCT source_object_id
            FROM cdc.change_tables
            WHERE partition_switch = 0;
            """;

        var tables = new HashSet<int>();
        try
        {
            await using var command = connection.CreateReadOnlyCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                tables.Add(reader.GetInt32(0));
            }
        }
        catch (SqlException)
        {
            return tables;
        }

        return tables;
    }

    private static CatalogIndexKind ClassifyIndexKind(IndexRow row)
    {
        if (row.IsPrimaryKey)
        {
            return CatalogIndexKind.PrimaryKey;
        }

        return row.IsUniqueConstraint ? CatalogIndexKind.UniqueConstraint : CatalogIndexKind.Index;
    }

    private sealed record IndexRow(
        string? Name,
        string TypeDesc,
        bool IsUnique,
        bool IsPrimaryKey,
        bool IsUniqueConstraint,
        bool HasFilter,
        bool IsDisabled,
        List<(int Ordinal, string Name, bool IsDescending)> KeyColumns,
        List<string> IncludedColumns,


        string? FilterDefinition = null,

        bool OptimizeForSequentialKey = false,

        string? PartitionSchemeName = null,
        string? PartitioningColumnName = null,
        bool IgnoreDupKey = false,
        bool AllowRowLocks = true,
        bool AllowPageLocks = true);

    private static async Task<List<(int ObjectId, string SchemaName, string ViewName)>> ReadIndexedViewObjectsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT v.object_id, s.name AS schema_name, v.name AS view_name
            FROM sys.views v
            JOIN sys.schemas s ON s.schema_id = v.schema_id
            WHERE v.is_ms_shipped = 0
              AND EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = v.object_id AND i.index_id > 0 AND i.is_hypothetical = 0)
            ORDER BY s.name, v.name;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var views = new List<(int ObjectId, string SchemaName, string ViewName)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            views.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }

        return views;
    }

    private static async Task<Dictionary<string, IReadOnlyList<CatalogIndex>>> ReadIndexedViewsAsync(
        SqlConnection connection,
        Dictionary<(int ObjectId, int IndexId), (long InRowDataPages, long UsedPages)> pageCountsByIndex,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, v.name AS view_name, i.index_id, i.name AS index_name, i.type_desc, i.is_unique,
                   i.is_primary_key, i.is_unique_constraint, i.has_filter, i.is_disabled,
                   ic.key_ordinal, ic.is_included_column, ic.index_column_id, c.name AS column_name,
                   ps.name AS partition_scheme_name, pc.name AS partitioning_column_name, ic.is_descending_key,
                   v.object_id, i.filter_definition
            FROM sys.indexes i
            JOIN sys.views v ON v.object_id = i.object_id
            JOIN sys.schemas s ON s.schema_id = v.schema_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            LEFT JOIN sys.partition_schemes ps ON ps.data_space_id = i.data_space_id
            LEFT JOIN sys.index_columns pic ON pic.object_id = i.object_id AND pic.index_id = i.index_id AND pic.partition_ordinal = 1
            LEFT JOIN sys.columns pc ON pc.object_id = pic.object_id AND pc.column_id = pic.column_id
            WHERE v.is_ms_shipped = 0 AND i.type_desc <> 'HEAP' AND i.is_hypothetical = 0
            ORDER BY s.name, v.name, i.index_id, ic.index_column_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var rowsByIndex = new Dictionary<(string QualifiedName, int IndexId), (IndexRow Row, int ObjectId, string? FilterDefinition)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var qualifiedName = $"{reader.GetString(0)}.{reader.GetString(1)}";
            var indexId = reader.GetInt32(2);
            var key = (qualifiedName, indexId);

            if (!rowsByIndex.TryGetValue(key, out var entry))
            {
                var row = await ReadIndexRowAsync(reader, cancellationToken);
                var objectId = reader.GetInt32(17);
                var filterDef = await reader.IsDBNullAsync(18, cancellationToken) ? null : reader.GetString(18);
                entry = (row, objectId, filterDef);
                rowsByIndex[key] = entry;
            }

            var isIncluded = reader.GetBoolean(11);
            var columnName = reader.GetString(13);
            var keyOrdinal = reader.GetByte(10);
            if (isIncluded || keyOrdinal == 0)
            {
                entry.Row.IncludedColumns.Add(columnName);
            }
            else
            {
                var isDescending = reader.GetBoolean(16);
                entry.Row.KeyColumns.Add((keyOrdinal, columnName, isDescending));
            }
        }

        var indexesByView = new Dictionary<string, IReadOnlyList<CatalogIndex>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in rowsByIndex.GroupBy(kv => kv.Key.QualifiedName, StringComparer.OrdinalIgnoreCase))
        {
            indexesByView[group.Key] = [.. group.Select(kv =>
            {
                var row = kv.Value.Row;
                var orderedKeys = row.KeyColumns.OrderBy(k => k.Ordinal).ToList();
                long? pageCount = null;
                if (pageCountsByIndex.TryGetValue((kv.Value.ObjectId, kv.Key.IndexId), out var pc))
                {
                    pageCount = pc.InRowDataPages > 0 ? pc.InRowDataPages : pc.UsedPages;
                }
                return new CatalogIndex(
                    Name: row.Name,
                    Kind: ClassifyIndexKind(row),
                    IsUnique: row.IsUnique,
                    KeyColumns: [.. orderedKeys.Select(k => k.Name)],
                    IncludedColumns: row.IncludedColumns,
                    IsFiltered: row.HasFilter,
                    IsColumnstore: row.TypeDesc.Contains("COLUMNSTORE", StringComparison.OrdinalIgnoreCase),
                    IsDisabled: row.IsDisabled,
                    IsClustered: row.TypeDesc.StartsWith("CLUSTERED", StringComparison.OrdinalIgnoreCase),
                    PartitionSchemeName: row.PartitionSchemeName,
                    PartitioningColumnName: row.PartitioningColumnName,
                    KeyColumnIsDescendingRaw: [.. orderedKeys.Select(k => k.IsDescending)],
                    FilterDefinition: kv.Value.FilterDefinition,
                    IndexId: kv.Key.IndexId,
                    PageCount: pageCount);
            })];
        }

        return indexesByView;
    }

    private static async Task<IndexRow> ReadIndexRowAsync(SqlDataReader reader, CancellationToken cancellationToken)
    {
        var indexName = await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetString(3);
        var typeDesc = reader.GetString(4);
        var partitionSchemeName = await reader.IsDBNullAsync(14, cancellationToken) ? null : reader.GetString(14);
        var partitioningColumnName = await reader.IsDBNullAsync(15, cancellationToken) ? null : reader.GetString(15);
        return new IndexRow(
            Name: indexName,
            TypeDesc: typeDesc,
            IsUnique: reader.GetBoolean(5),
            IsPrimaryKey: reader.GetBoolean(6),
            IsUniqueConstraint: reader.GetBoolean(7),
            HasFilter: reader.GetBoolean(8),
            IsDisabled: reader.GetBoolean(9),
            KeyColumns: [],
            IncludedColumns: [],
            PartitionSchemeName: partitionSchemeName,
            PartitioningColumnName: partitioningColumnName);
    }

    private static async Task<Dictionary<string, IReadOnlyList<string>>> ReadIndexedViewBaseTablesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT DISTINCT vs.name AS view_schema, v.name AS view_name, ts.name AS table_schema, t.name AS table_name
            FROM sys.sql_expression_dependencies d
            JOIN sys.views v ON v.object_id = d.referencing_id
            JOIN sys.schemas vs ON vs.schema_id = v.schema_id
            JOIN sys.tables t ON t.object_id = d.referenced_id
            JOIN sys.schemas ts ON ts.schema_id = t.schema_id
            WHERE v.is_ms_shipped = 0;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var baseTablesByView = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var viewQualifiedName = $"{reader.GetString(0)}.{reader.GetString(1)}";
            var tableQualifiedName = $"{reader.GetString(2)}.{reader.GetString(3)}";

            if (!baseTablesByView.TryGetValue(viewQualifiedName, out var tables))
            {
                tables = [];
                baseTablesByView[viewQualifiedName] = tables;
            }

            tables.Add(tableQualifiedName);
        }

        return baseTablesByView.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<List<(string QualifiedName, List<string> ColumnNames)>> ReadViewCompiledColumnsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, v.name AS view_name, c.name AS column_name
            FROM sys.columns c
            JOIN sys.views v ON v.object_id = c.object_id
            JOIN sys.schemas s ON s.schema_id = v.schema_id
            WHERE v.is_ms_shipped = 0
            ORDER BY s.name, v.name, c.column_id;
            """;

        await using var command = connection.CreateReadOnlyCommand(sql);

        var byView = new Dictionary<string, (string QualifiedName, List<string> ColumnNames)>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var qualifiedName = $"{reader.GetString(0)}.{reader.GetString(1)}";
            var columnName = reader.GetString(2);

            if (!byView.TryGetValue(qualifiedName, out var entry))
            {
                entry = (qualifiedName, []);
                byView[qualifiedName] = entry;
            }

            entry.ColumnNames.Add(columnName);
        }

        return [.. byView.Values];
    }

    private static async Task<List<(string QualifiedName, string DefinitionText)>> ReadViewDefinitionTextAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, v.name AS view_name, m.definition
            FROM sys.views v
            JOIN sys.schemas s ON s.schema_id = v.schema_id
            JOIN sys.sql_modules m ON m.object_id = v.object_id
            WHERE v.is_ms_shipped = 0 AND m.definition IS NOT NULL;
            """;

        return await ReadModuleDefinitionsAsync(connection, sql, cancellationToken);
    }

    private static async Task<List<(string QualifiedName, string DefinitionText)>> ReadInlineTvfDefinitionTextAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name AS schema_name, o.name AS fn_name, m.definition
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.sql_modules m ON m.object_id = o.object_id
            WHERE o.is_ms_shipped = 0 AND o.type = 'IF' AND m.definition IS NOT NULL;
            """;

        return await ReadModuleDefinitionsAsync(connection, sql, cancellationToken);
    }

    private static async Task<List<(string QualifiedName, string DefinitionText)>> ReadModuleDefinitionsAsync(
        SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateReadOnlyCommand(sql);

        var definitions = new List<(string, string)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var qualifiedName = $"{reader.GetString(0)}.{reader.GetString(1)}";
            definitions.Add((qualifiedName, reader.GetString(2)));
        }

        return definitions;
    }

    private static async Task<List<(string SchemeName, PartitionFunctionSignature Signature)>> ReadPartitionSchemeFunctionSignaturesAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        const string schemesSql = """
            SELECT ps.name AS scheme_name, pf.name AS function_name, pf.boundary_value_on_right,
                   ISNULL(t.name, N'') AS parameter_type_name
            FROM sys.partition_schemes ps
            JOIN sys.partition_functions pf ON pf.function_id = ps.function_id
            OUTER APPLY (
                SELECT TOP (1) COALESCE(bt.name, ty.name) AS name
                FROM sys.partition_parameters pp
                JOIN sys.types ty ON ty.user_type_id = pp.user_type_id
                LEFT JOIN sys.types bt ON bt.user_type_id = ty.system_type_id AND ty.is_user_defined = 1
                WHERE pp.function_id = pf.function_id
                ORDER BY pp.parameter_id
            ) t;
            """;

        const string boundariesSql = """
            SELECT pf.name AS function_name, prv.boundary_id, CONVERT(NVARCHAR(4000), prv.value) AS value_text
            FROM sys.partition_functions pf
            JOIN sys.partition_range_values prv ON prv.function_id = pf.function_id
            ORDER BY pf.name, prv.boundary_id;
            """;

        var boundaryValuesByFunction = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateReadOnlyCommand(boundariesSql))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var functionName = reader.GetString(0);
                var valueText = await reader.IsDBNullAsync(2, cancellationToken) ? "NULL" : reader.GetString(2);

                if (!boundaryValuesByFunction.TryGetValue(functionName, out var values))
                {
                    values = [];
                    boundaryValuesByFunction[functionName] = values;
                }

                values.Add(valueText);
            }
        }

        var signatures = new List<(string, PartitionFunctionSignature)>();
        await using (var command = connection.CreateReadOnlyCommand(schemesSql))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var schemeName = reader.GetString(0);
                var functionName = reader.GetString(1);
                var isRangeRight = reader.GetBoolean(2);
                var parameterTypeName = reader.GetString(3);
                var boundaryValues = boundaryValuesByFunction.TryGetValue(functionName, out var values)
                    ? (IReadOnlyList<string>)values
                    : [];

                signatures.Add((schemeName, new PartitionFunctionSignature(functionName, isRangeRight, parameterTypeName, boundaryValues)));
            }
        }

        return signatures;
    }
}
