using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class CreateTableCompilation(DdlStatementBinder binder, BindSettings settings, StringComparer names)
{
    private const char TemporaryPrefix = '#';

    private const string ParserStep = "InlineConstraintParse";

    private const int SyntaxError = 102;

    private const int PartitionNumberOnUnpartitionedObject = 7729;

    private const int StatisticsCannotBeIncremental = 9108;

    private const int ClusteredIndexWithIncludedColumns = 10601;

    private const int HashIndexWithoutBucketCount = 10789;

    private const int UniqueColumnstoreIndex = 35301;

    private const int ColumnstoreSortOrder = 35302;

    private const int SortedHashIndex = 10794;

    private const int ExistingColumnName = 2705;

    private const int ExistingColumnNameState = 4;

    private const int SecondRowGuidColumn = 8196;

    private const int SecondRowGuidColumnState = 16;

    private const int SortedHashIndexState = 93;

    private const int ColumnstoreIncludedColumns = 35311;

    private readonly IndexOptionCheck indexOptions = new(binder);

    private string writtenTableName = string.Empty;

    private bool altersTable;

    public void Compile(CreateTableStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        indexOptions.CheckWrittenDurations(statement);
        CheckOrdinaryColumn(statement.Definition);
        CheckStatementShape(statement);
        writtenTableName = statement.SchemaObjectName.BaseIdentifier.Value;
        var definition = BuildDefinition(statement.Definition);
        var name = statement.SchemaObjectName;
        var tableName = name.BaseIdentifier.Value;
        if (name.DatabaseIdentifier is not null && tableName[0] != TemporaryPrefix)
        {
            throw DdlStatementBinder.NotPorted("DatabaseQualifiedTableName");
        }

        IReadOnlyList<ConstraintDefinitionNode> ordered = [];
        var state = TableDefineState.Create(
            TableOperations.None,
            skipsNormalization: false,
            argument4: false,
            new TableStatementBits(0, 0),
            serverConfigurationValue: 0,
            () => ordered = new ConstraintNormalization(binder, names, tableName).Normalize(definition));
        state.TableName = tableName;
        var errors = new TableDefineErrors(binder, _ => throw DdlStatementBinder.NotPorted("AlterErrorDelay"), state);
        new TableDefineColumnCompilation(binder, settings, names, state, errors).Compile(
            statement.Definition.ColumnDefinitions,
            statement.TextImageOn is not null,
            statement.FileStreamOn is not null);
        var constraints = ordered.Select(Pending).OfType<PendingConstraint>().ToList();
        CompileConstraints(state, errors, constraints, existing: null);
        TableDefineHekatonColumnCheck.Check(
            state,
            binder,
            null,
            new HekatonRowLayout(() => throw DdlStatementBinder.NotPorted("HekatonRowSize")),
            new HekatonColumnInput([], null, null, null));
        var determinism = new TableDefineDeterminism(binder, names, state);
        determinism.CheckPersisted();
        determinism.CheckIndexKeys(constraints);
        var spaces = new TableDefineDataSpaces(binder, names, state);
        spaces.Check(statement);
        CheckPartitionOptions(tableName, spaces.Partitioned);
        CheckColumnstorePlacement(statement, spaces.Partitioned);
        new ColumnstoreIndexCheck(binder, names, state).Check(constraints);
        ProcessDataDeletion(statement, state, tableName);
        state.ClusteredColumnstore = constraints.Exists(constraint =>
            constraint.Index is { Columnstore: true } && (constraint.Flags & PendingConstraintOptions.Clustered) != 0);
        binder.Record(name, state);
        throw DdlStatementBinder.NotPorted("TableCreationExecution");
    }

    public void CompileAlterAdd(AlterTableAddTableElementStatement statement, TableDefineState? target)
    {
        ArgumentNullException.ThrowIfNull(statement);
        indexOptions.CheckWrittenDurations(statement);
        var name = statement.SchemaObjectName;
        var tableName = name.BaseIdentifier.Value;
        if (statement.Definition.SystemTimePeriod is not null || name.ServerIdentifier is not null)
        {
            throw DdlStatementBinder.NotPorted("TableOptionParse");
        }

        if (name.DatabaseIdentifier is not null && tableName[0] != TemporaryPrefix)
        {
            throw DdlStatementBinder.NotPorted("DatabaseQualifiedTableName");
        }

        writtenTableName = tableName;
        altersTable = true;
        var definition = BuildDefinition(statement.Definition);
        IReadOnlyList<ConstraintDefinitionNode> ordered = [];
        var state = TableDefineState.Create(
            TableOperations.Alter,
            skipsNormalization: false,
            argument4: false,
            new TableStatementBits(0, 0),
            serverConfigurationValue: 0,
            () => ordered = new ConstraintNormalization(binder, names, tableName).Normalize(definition));
        state.TableName = tableName;
        if (target is null)
        {
            throw DdlStatementBinder.NotPorted("AlterTargetTable");
        }

        var errors = new TableDefineErrors(binder, _ => false, state);
        var relation = CopyTarget(target, state, tableName);
        CheckAddedColumnNames(statement.Definition, target, tableName);
        var existingColumns = state.Columns.Count;
        new TableDefineColumnCompilation(binder, settings, names, state, errors).Compile(
            statement.Definition.ColumnDefinitions,
            hasTextImageClause: false,
            existing: relation);
        var constraints = ordered.Select(Pending).OfType<PendingConstraint>().ToList();
        CompileConstraints(state, errors, constraints, relation);
        TableDefineHekatonColumnCheck.Check(
            state,
            binder,
            relation,
            new HekatonRowLayout(() => throw DdlStatementBinder.NotPorted("HekatonRowSize")),
            new HekatonColumnInput([], null, null, null));
        if (target.ClusteredColumnstore)
        {
            new ColumnstoreIndexCheck(binder, names, state).CheckAddedColumns(
                state.Columns.Skip(existingColumns),
                hasNonclusteredIndex: (target.Facts & TableDefinitionFacts.NonclusteredKey) != 0);
        }

        var determinism = new TableDefineDeterminism(binder, names, state);
        determinism.CheckPersisted();
        determinism.CheckIndexKeys(constraints);
        throw DdlStatementBinder.NotPorted("TableAlterExecution");
    }

    private DefinedRelation CopyTarget(TableDefineState target, TableDefineState state, string tableName)
    {
        state.Facts = target.Facts
            & (TableDefinitionFacts.ClusteredKey | TableDefinitionFacts.NonclusteredKey | TableDefinitionFacts.PrimaryKey
                | TableDefinitionFacts.Identity | TableDefinitionFacts.Timestamp);
        foreach (var column in target.Columns)
        {
            state.AddColumn(column.AsExisting());
        }

        state.ColumnCount = target.Columns.Count;
        if (target.Columns.Any(column => column.RowGuid))
        {
            state.Operation |= TableOperations.HasRowGuidColumn;
        }

        return new DefinedRelation
        {
            FullName = tableName,
            Names = names,
            HasClusteredIndex = (target.Facts & TableDefinitionFacts.ClusteredKey) != 0,
            Columns = target.Columns.Select(column => new DefinedTableColumn(column.ColumnId, column.Name)).ToList(),
        };
    }

    private void CheckAddedColumnNames(TableDefinition definition, TableDefineState target, string tableName)
    {
        foreach (var column in definition.ColumnDefinitions)
        {
            var columnName = column.ColumnIdentifier.Value;
            if (target.FindColumn(columnName, names) is not null)
            {
                throw binder.Raise(ExistingColumnName, ExistingColumnNameState, columnName, tableName);
            }

            if (column.IsRowGuidCol && target.Columns.Any(existing => existing.RowGuid))
            {
                throw binder.Raise(SecondRowGuidColumn, SecondRowGuidColumnState);
            }
        }
    }

    private void ProcessDataDeletion(CreateTableStatement statement, TableDefineState state, string tableName)
    {
        if (statement.Options.OfType<DataRetentionTableOption>().LastOrDefault() is not { OptionState: OptionState.On } retention)
        {
            return;
        }

        var relation = new DefinedRelation
        {
            FullName = tableName,
            Names = names,
            Columns = state.Columns.Select(column => new DefinedTableColumn(column.ColumnId, column.Name, column.Type.Xvt)).ToList(),
        };
        var changesFilter = retention.FilterColumn is not null;
        TableDefineStorageChecks.CheckDataDeletionValidity(
            state,
            binder,
            systemDatabase: false,
            relation,
            retention.FilterColumn?.Value ?? string.Empty,
            ref changesFilter);
    }

    private void CheckPartitionOptions(string tableName, bool partitioned)
    {
        if (partitioned && (indexOptions.NamesPartitions || indexOptions.KeepsIncrementalStatistics))
        {
            throw DdlStatementBinder.NotPorted("PartitionedIndexOptions");
        }

        if (indexOptions is { NamesPartitions: true, KeepsIncrementalStatistics: true })
        {
            throw DdlStatementBinder.NotPorted("PartitionOptionErrorOrder");
        }

        if (indexOptions.NamesPartitions)
        {
            throw binder.Raise(PartitionNumberOnUnpartitionedObject, 3, "create", "table", "table", tableName);
        }

        if (indexOptions.KeepsIncrementalStatistics)
        {
            throw binder.Raise(StatisticsCannotBeIncremental, 9);
        }
    }

    private static void CheckColumnstorePlacement(CreateTableStatement statement, bool partitioned)
    {
        if (partitioned && statement.Definition.Indexes.Any(index => IsColumnstore(index.IndexType?.IndexTypeKind) && index.OnFileGroupOrPartitionScheme is not null))
        {
            throw DdlStatementBinder.NotPorted("ColumnstorePartitionAlignment");
        }
    }

    private static bool IsColumnstore(IndexTypeKind? kind) =>
        kind is IndexTypeKind.ClusteredColumnStore or IndexTypeKind.NonClusteredColumnStore;

    private void CheckOrdinaryColumn(TableDefinition? definition)
    {
        if (definition is { ColumnDefinitions.Count: > 0, TableConstraints.Count: 0, Indexes.Count: 0, SystemTimePeriod: null }
            && definition.ColumnDefinitions.All(column => column.ComputedColumnExpression is not null))
        {
            throw binder.RaiseFromParser(SyntaxError, 1, ")");
        }
    }

    private void CompileConstraints(
        TableDefineState state,
        TableDefineErrors errors,
        List<PendingConstraint> constraints,
        DefinedRelation? existing)
    {
        var indexes = new IndexConstraintCompilation(binder, settings, names, state, errors);
        var host = new CreateTableConstraintHost(binder, indexes, new DefaultConstraintCheck(binder, names, state));
        new TableDefineConstraintCompilation(state, errors, binder, host).Compile(
            constraints,
            existing,
            hasRowLayout: false,
            _ => throw DdlStatementBinder.NotPorted("HekatonKeyColumnName"));
    }

    private static PendingConstraint? Pending(ConstraintDefinitionNode node)
    {
        var kind = node.Kind switch
        {
            ConstraintKind.PrimaryKey => 1,
            ConstraintKind.Unique => 2,
            ConstraintKind.ForeignKey => 3,
            ConstraintKind.Check => 4,
            ConstraintKind.Default => 5,
            ConstraintKind.Index => 9,
            _ => 0,
        };
        if (kind == 0)
        {
            return null;
        }

        var keyed = node.Kind is ConstraintKind.PrimaryKey or ConstraintKind.Unique or ConstraintKind.Index;
        var flags = node.Clustered ? PendingConstraintOptions.Clustered : PendingConstraintOptions.None;
        if (node.Nonclustered)
        {
            flags |= PendingConstraintOptions.Nonclustered;
        }

        return new PendingConstraint(kind)
        {
            TargetColumn = node.TargetColumn,
            DefaultExpression = node.DefaultExpression,
            Flags = flags,
            Name = node.Kind == ConstraintKind.Index ? node.IndexName : node.Name,
            Index = keyed
                ? new ConstraintIndexShape(
                    (node.KeyColumns ?? []).Select(key => new ConstraintKeyColumn(key, 0)).ToList(),
                    node.Kind != ConstraintKind.Index,
                    Filtered: false)
                {
                    IgnoreDuplicateKey = node.IgnoreDuplicateKey,
                    Columnstore = node.Columnstore,
                    Hash = node.Hash,
                }
                : null,
        };
    }

    private static void CheckStatementShape(CreateTableStatement statement)
    {
        if (statement.Definition is null
            || statement.SelectStatement is not null
            || statement.Options.Any(option => option is not DataRetentionTableOption)
            || statement.AsFileTable
            || statement.AsNode
            || statement.AsEdge
            || statement.Definition.SystemTimePeriod is not null
            || statement.SchemaObjectName.ServerIdentifier is not null
            || statement.FederationScheme is not null)
        {
            throw DdlStatementBinder.NotPorted("TableOptionParse");
        }
    }

    private List<TableDefinitionNode> BuildDefinition(TableDefinition table)
    {
        var elements = table.ColumnDefinitions.Cast<TSqlFragment>()
            .Concat(table.TableConstraints)
            .Concat(table.Indexes)
            .OrderBy(element => element.FirstTokenIndex);
        var definition = new List<TableDefinitionNode>();
        foreach (var element in elements)
        {
            switch (element)
            {
                case ColumnDefinition column:
                    AddColumn(definition, column);
                    break;
                case ConstraintDefinition constraint:
                    definition.Add(Constraint(constraint, columnLevel: false));
                    break;
                case IndexDefinition index:
                    definition.Add(Index(index, columnLevel: false));
                    break;
            }
        }

        return definition;
    }

    private void AddColumn(List<TableDefinitionNode> definition, ColumnDefinition column)
    {
        CheckColumnShape(column);
        definition.Add(new ColumnDefinitionNode(column.ColumnIdentifier.Value, column.ComputedColumnExpression is not null));
        var members = new List<(int Position, TableDefinitionNode Node)>();
        foreach (var constraint in column.Constraints)
        {
            members.Add((constraint.FirstTokenIndex, Constraint(constraint, columnLevel: true)));
        }

        if (column.DefaultConstraint is { } defaulted)
        {
            var node = Constraint(defaulted, columnLevel: true);
            node.TargetColumn = column.ColumnIdentifier.Value;
            members.Add((defaulted.FirstTokenIndex, node));
        }

        if (column.IdentityOptions is { } identity)
        {
            members.Add((identity.FirstTokenIndex, new ConstraintDefinitionNode(ConstraintKind.Identity) { ColumnLevel = true }));
        }

        if (column.IsRowGuidCol)
        {
            members.Add((RowGuidPosition(column), new ConstraintDefinitionNode(ConstraintKind.RowGuid) { ColumnLevel = true }));
        }

        if (column.Index is { } index)
        {
            members.Add((index.FirstTokenIndex, Index(index, columnLevel: true)));
        }

        definition.AddRange(members.OrderBy(member => member.Position).Select(member => member.Node));
    }

    private void CheckColumnShape(ColumnDefinition column)
    {
        if (column.StorageOptions is not null
            || column.GeneratedAlways is not null
            || column.Encryption is not null
            || column.IsHidden
            || column.IsMasked)
        {
            throw DdlStatementBinder.NotPorted("ColumnOptionParse");
        }

        if (column.Collation is { } collation && !CollationWords.TryGet(collation.Value, out _))
        {
            throw DdlStatementBinder.NotPorted("ColumnCollationParse");
        }

        if (column.DataType is not { } dataType)
        {
            return;
        }

        var (number, state) = ColumnTypeParseCheck.Check(dataType);
        if (number != 0)
        {
            throw binder.RaiseFromParser(number, state, column.ColumnIdentifier.Value);
        }
    }

    private static int RowGuidPosition(ColumnDefinition column)
    {
        var tokens = column.ScriptTokenStream;
        for (var i = column.FirstTokenIndex; i <= column.LastTokenIndex; i++)
        {
            if (string.Equals(tokens[i].Text, "ROWGUIDCOL", StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw DdlStatementBinder.NotPorted("RowGuidPosition");
    }

    private ConstraintDefinitionNode Constraint(ConstraintDefinition constraint, bool columnLevel)
    {
        var name = constraint.ConstraintIdentifier?.Value ?? string.Empty;
        switch (constraint)
        {
            case NullableConstraintDefinition nullable:
                return new ConstraintDefinitionNode(ConstraintKind.Nullability) { ColumnLevel = columnLevel, NotNull = !nullable.Nullable };
            case UniqueConstraintDefinition unique:
                return UniqueConstraint(unique, name, columnLevel);
            case CheckConstraintDefinition check:
                CheckExpression(check.CheckCondition);
                return new ConstraintDefinitionNode(ConstraintKind.Check) { Name = name, ColumnLevel = columnLevel };
            case DefaultConstraintDefinition defaulted when columnLevel || altersTable:
                CheckExpression(defaulted.Expression);
                return new ConstraintDefinitionNode(ConstraintKind.Default)
                {
                    Name = name,
                    ColumnLevel = columnLevel,
                    TargetColumn = defaulted.Column?.Value,
                    DefaultExpression = defaulted.Expression,
                };
            case ForeignKeyConstraintDefinition foreign:
                return new ConstraintDefinitionNode(ConstraintKind.ForeignKey)
                {
                    Name = name,
                    ColumnLevel = columnLevel,
                    ReferencingColumns = NamesOf(foreign.Columns),
                    ReferencedColumns = NamesOf(foreign.ReferencedTableColumns),
                };
            default:
                throw DdlStatementBinder.NotPorted(ParserStep);
        }
    }

    private ConstraintDefinitionNode UniqueConstraint(UniqueConstraintDefinition unique, string name, bool columnLevel)
    {
        CheckIndexShape(unique.IndexType?.IndexTypeKind, true, unique.Columns, 0, unique.IndexOptions.Count != 0, name);
        var ignoresDuplicateKey = indexOptions.Check(unique.IndexOptions, unique.IndexType?.IndexTypeKind, name);
        var keys = unique.Columns.Count == 0 ? null : unique.Columns.Select(KeyName).ToList();
        return new ConstraintDefinitionNode(unique.IsPrimaryKey ? ConstraintKind.PrimaryKey : ConstraintKind.Unique)
        {
            Name = name,
            ColumnLevel = columnLevel,
            IgnoreDuplicateKey = ignoresDuplicateKey,
            Clustered = unique.Clustered == true || unique.IndexType?.IndexTypeKind == IndexTypeKind.Clustered,
            Nonclustered = unique.Clustered == false || unique.IndexType?.IndexTypeKind is IndexTypeKind.NonClustered or IndexTypeKind.NonClusteredHash,
            Hash = unique.IndexType?.IndexTypeKind == IndexTypeKind.NonClusteredHash,
            KeyColumns = keys,
        };
    }

    private ConstraintDefinitionNode Index(IndexDefinition index, bool columnLevel)
    {
        if (index.FilterPredicate is not null)
        {
            throw DdlStatementBinder.NotPorted(ParserStep);
        }

        var kind = index.IndexType?.IndexTypeKind;
        CheckIndexShape(kind, index.Unique, index.Columns, index.IncludeColumns.Count, index.IndexOptions.Count != 0, index.Name.Value);
        if (index.IncludeColumns.Count != 0)
        {
            throw DdlStatementBinder.NotPorted(ParserStep);
        }

        var ignoresDuplicateKey = indexOptions.Check(index.IndexOptions, kind, index.Name.Value, index.FileStreamOn is not null);
        return new ConstraintDefinitionNode(ConstraintKind.Index)
        {
            IndexName = index.Name.Value,
            ColumnLevel = columnLevel,
            IgnoreDuplicateKey = ignoresDuplicateKey,
            Clustered = kind is IndexTypeKind.Clustered or IndexTypeKind.ClusteredColumnStore,
            Columnstore = IsColumnstore(kind),
            Hash = kind == IndexTypeKind.NonClusteredHash,
            KeyColumns = index.Columns.Count == 0 && kind != IndexTypeKind.ClusteredColumnStore ? null : index.Columns.Select(KeyName).ToList(),
        };
    }

    private void CheckIndexShape(IndexTypeKind? kind, bool unique, IList<ColumnWithSortOrder> keys, int includedColumns, bool writesOptions, string indexName)
    {
        var columnstore = IsColumnstore(kind);
        var hash = kind == IndexTypeKind.NonClusteredHash;
        if (columnstore && unique)
        {
            throw binder.RaiseFromParser(UniqueColumnstoreIndex, 1);
        }

        var sorted = keys.Any(key => key.SortOrder != SortOrder.NotSpecified);
        if (sorted && hash)
        {
            throw binder.RaiseFromParser(SortedHashIndex, SortedHashIndexState);
        }

        if (sorted && columnstore)
        {
            throw binder.RaiseFromParser(ColumnstoreSortOrder, 2);
        }

        if (includedColumns != 0 && columnstore)
        {
            throw binder.RaiseFromParser(ColumnstoreIncludedColumns, 2);
        }

        if (includedColumns != 0 && kind == IndexTypeKind.Clustered)
        {
            throw binder.RaiseFromParser(ClusteredIndexWithIncludedColumns, 2);
        }

        if (hash && !writesOptions)
        {
            throw binder.RaiseFromParser(HashIndexWithoutBucketCount, 1, "bucket_count", indexName, writtenTableName);
        }
    }

    private static string KeyName(ColumnWithSortOrder column) =>
        column.Column is { ColumnType: ColumnType.Regular, MultiPartIdentifier.Count: 1 } reference
            ? reference.MultiPartIdentifier.Identifiers[0].Value
            : throw DdlStatementBinder.NotPorted(ParserStep);

    private static List<string>? NamesOf(IList<Identifier> identifiers) =>
        identifiers.Count == 0 ? null : identifiers.Select(identifier => identifier.Value).ToList();

    private static void CheckExpression(TSqlFragment expression)
    {
        var finder = new SubqueryFinder();
        expression.Accept(finder);
        if (finder.Found)
        {
            throw DdlStatementBinder.NotPorted("ConstraintExpressionParse");
        }
    }

    private sealed class SubqueryFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(QuerySpecification node) => Found = true;
    }
}
