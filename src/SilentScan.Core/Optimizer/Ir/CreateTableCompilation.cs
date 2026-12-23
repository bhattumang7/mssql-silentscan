using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class CreateTableCompilation(DdlStatementBinder binder, BindSettings settings, StringComparer names)
{
    private const char TemporaryPrefix = '#';

    private const string ParserStep = "InlineConstraintParse";

    private const int SyntaxError = 102;

    public void Compile(CreateTableStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        CheckOrdinaryColumn(statement.Definition);
        CheckStatementShape(statement);
        var definition = BuildDefinition(statement);
        var name = statement.SchemaObjectName;
        var tableName = name.BaseIdentifier.Value;
        if (name.DatabaseIdentifier is not null && tableName[0] != TemporaryPrefix)
        {
            throw DdlStatementBinder.NotPorted("DatabaseQualifiedTableName");
        }

        var state = TableDefineState.Create(
            TableOperations.None,
            skipsNormalization: false,
            argument4: false,
            new TableStatementBits(0, 0),
            serverConfigurationValue: 0,
            () => new ConstraintNormalization(binder, names, tableName).Normalize(definition));
        state.TableName = tableName;
        var errors = new TableDefineErrors(binder, _ => throw DdlStatementBinder.NotPorted("AlterErrorDelay"), state);
        new TableDefineColumnCompilation(binder, settings, names, state, errors).Compile(
            statement.Definition.ColumnDefinitions,
            statement.TextImageOn is not null,
            statement.FileStreamOn is not null);
        var constraints = definition.OfType<ConstraintDefinitionNode>().Select(Pending).OfType<PendingConstraint>().ToList();
        CompileConstraints(state, errors, constraints);
        TableDefineHekatonColumnCheck.Check(
            state,
            binder,
            null,
            new HekatonRowLayout(() => throw DdlStatementBinder.NotPorted("HekatonRowSize")),
            new HekatonColumnInput([], null, null, null));
        var determinism = new TableDefineDeterminism(binder, names, state);
        determinism.CheckPersisted();
        determinism.CheckIndexKeys(constraints);
        throw DdlStatementBinder.NotPorted("TableCreationExecution");
    }

    private void CheckOrdinaryColumn(TableDefinition? definition)
    {
        if (definition is { ColumnDefinitions.Count: > 0, TableConstraints.Count: 0, Indexes.Count: 0, SystemTimePeriod: null }
            && definition.ColumnDefinitions.All(column => column.ComputedColumnExpression is not null))
        {
            throw binder.RaiseFromParser(SyntaxError, 1, ")");
        }
    }

    private void CompileConstraints(TableDefineState state, TableDefineErrors errors, List<PendingConstraint> constraints)
    {
        var indexes = new IndexConstraintCompilation(binder, settings, names, state, errors);
        var host = new CreateTableConstraintHost(binder, indexes);
        new TableDefineConstraintCompilation(state, errors, binder, host).Compile(
            constraints,
            existing: null,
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
            Flags = flags,
            Name = node.Kind == ConstraintKind.Index ? node.IndexName : node.Name,
            Index = keyed
                ? new ConstraintIndexShape(
                    (node.KeyColumns ?? []).Select(key => new ConstraintKeyColumn(key, 0)).ToList(),
                    node.Kind != ConstraintKind.Index,
                    Filtered: false)
                {
                    IgnoreDuplicateKey = node.IgnoreDuplicateKey,
                }
                : null,
        };
    }

    private static void CheckStatementShape(CreateTableStatement statement)
    {
        if (statement.Definition is null
            || statement.SelectStatement is not null
            || statement.Options.Count != 0
            || statement.AsFileTable
            || statement.AsNode
            || statement.AsEdge
            || statement.Definition.SystemTimePeriod is not null
            || statement.SchemaObjectName.ServerIdentifier is not null
            || statement.FederationScheme is not null
            || statement.OnFileGroupOrPartitionScheme is { PartitionSchemeColumns.Count: > 0 })
        {
            throw DdlStatementBinder.NotPorted("TableOptionParse");
        }
    }

    private List<TableDefinitionNode> BuildDefinition(CreateTableStatement statement)
    {
        var table = statement.Definition;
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
            members.Add((defaulted.FirstTokenIndex, Constraint(defaulted, columnLevel: true)));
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

    private static ConstraintDefinitionNode Constraint(ConstraintDefinition constraint, bool columnLevel)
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
            case DefaultConstraintDefinition defaulted when columnLevel:
                CheckExpression(defaulted.Expression);
                return new ConstraintDefinitionNode(ConstraintKind.Default) { Name = name, ColumnLevel = true };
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

    private static ConstraintDefinitionNode UniqueConstraint(UniqueConstraintDefinition unique, string name, bool columnLevel)
    {
        if (unique.OnFileGroupOrPartitionScheme is { PartitionSchemeColumns.Count: > 0 }
            || unique.IndexType is { IndexTypeKind: not (null or IndexTypeKind.Clustered or IndexTypeKind.NonClustered) })
        {
            throw DdlStatementBinder.NotPorted(ParserStep);
        }

        var keys = unique.Columns.Count == 0 ? null : unique.Columns.Select(KeyName).ToList();
        return new ConstraintDefinitionNode(unique.IsPrimaryKey ? ConstraintKind.PrimaryKey : ConstraintKind.Unique)
        {
            Name = name,
            ColumnLevel = columnLevel,
            IgnoreDuplicateKey = IgnoresDuplicateKey(unique.IndexOptions),
            Clustered = unique.Clustered == true || unique.IndexType?.IndexTypeKind == IndexTypeKind.Clustered,
            Nonclustered = unique.Clustered == false || unique.IndexType?.IndexTypeKind == IndexTypeKind.NonClustered,
            KeyColumns = keys,
        };
    }

    private static ConstraintDefinitionNode Index(IndexDefinition index, bool columnLevel)
    {
        if (index.FilterPredicate is not null
            || index.IncludeColumns.Count != 0
            || index.OnFileGroupOrPartitionScheme is { PartitionSchemeColumns.Count: > 0 }
            || index.IndexType is { IndexTypeKind: not (null or IndexTypeKind.Clustered or IndexTypeKind.NonClustered) })
        {
            throw DdlStatementBinder.NotPorted(ParserStep);
        }

        return new ConstraintDefinitionNode(ConstraintKind.Index)
        {
            IndexName = index.Name.Value,
            ColumnLevel = columnLevel,
            IgnoreDuplicateKey = IgnoresDuplicateKey(index.IndexOptions),
            Clustered = index.IndexType?.IndexTypeKind == IndexTypeKind.Clustered,
            KeyColumns = index.Columns.Count == 0 ? null : index.Columns.Select(KeyName).ToList(),
        };
    }

    private static bool IgnoresDuplicateKey(IList<IndexOption> options)
    {
        var ignores = false;
        foreach (var option in options)
        {
            switch (option)
            {
                case IndexStateOption { OptionKind: IndexOptionKind.IgnoreDupKey } state:
                    ignores = state.OptionState == OptionState.On;
                    break;
                case IndexStateOption
                {
                    OptionKind: IndexOptionKind.PadIndex or IndexOptionKind.StatisticsNoRecompute or IndexOptionKind.AllowRowLocks
                        or IndexOptionKind.AllowPageLocks or IndexOptionKind.OptimizeForSequentialKey,
                }:
                case IndexExpressionOption { OptionKind: IndexOptionKind.FillFactor, Expression: IntegerLiteral }:
                    break;
                default:
                    throw DdlStatementBinder.NotPorted(ParserStep);
            }
        }

        return ignores;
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
