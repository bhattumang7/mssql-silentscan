using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class CreateTableCompilation(DdlStatementBinder binder, StringComparer names)
{
    private const char TemporaryPrefix = '#';

    private const string ParserStep = "InlineConstraintParse";

    public void Compile(CreateTableStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        CheckStatementShape(statement);
        var definition = BuildDefinition(statement);
        var name = statement.SchemaObjectName;
        var tableName = name.BaseIdentifier.Value;
        if (name.DatabaseIdentifier is not null && tableName[0] != TemporaryPrefix)
        {
            throw DdlStatementBinder.NotPorted("DatabaseQualifiedTableName");
        }

        new ConstraintNormalization(binder, names, tableName).Normalize(definition);
        throw DdlStatementBinder.NotPorted("ColumnCompilation");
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
            || statement.SchemaObjectName.ServerIdentifier is not null)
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
        if (unique.IndexOptions.Count != 0
            || unique.OnFileGroupOrPartitionScheme is { PartitionSchemeColumns.Count: > 0 }
            || unique.IndexType is { IndexTypeKind: not (null or IndexTypeKind.Clustered or IndexTypeKind.NonClustered) })
        {
            throw DdlStatementBinder.NotPorted(ParserStep);
        }

        var keys = unique.Columns.Count == 0 ? null : unique.Columns.Select(KeyName).ToList();
        return new ConstraintDefinitionNode(unique.IsPrimaryKey ? ConstraintKind.PrimaryKey : ConstraintKind.Unique)
        {
            Name = name,
            ColumnLevel = columnLevel,
            Clustered = unique.Clustered == true || unique.IndexType?.IndexTypeKind == IndexTypeKind.Clustered,
            KeyColumns = keys,
        };
    }

    private static ConstraintDefinitionNode Index(IndexDefinition index, bool columnLevel)
    {
        if (index.IndexOptions.Count != 0
            || index.FilterPredicate is not null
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
            Clustered = index.IndexType?.IndexTypeKind == IndexTypeKind.Clustered,
            KeyColumns = index.Columns.Count == 0 ? null : index.Columns.Select(KeyName).ToList(),
        };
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
