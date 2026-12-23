using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class TableDefineDataSpaces(DdlStatementBinder binder, StringComparer names, TableDefineState state)
{
    private const int UnknownPartitionColumn = 1911;

    private const int TextImageOnPartitionedTable = 1707;

    private const int PartitionColumnNotInUniqueKey = 1908;

    private const int InvalidDataSpace = 1921;

    private const int NotAPartitionScheme = 2704;

    private const int PartitionColumnCountMismatch = 2726;

    private const int PartitionColumnNotPersisted = 7724;

    private const int PartitionColumnTypeMismatch = 7726;

    private const int PartitionColumnCollationMismatch = 7727;

    private const string PrimaryFilegroup = "PRIMARY";

    private const string DefaultFilegroup = "DEFAULT";

    public bool Partitioned { get; private set; }

    public void Check(CreateTableStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        Raise(NameFailure(statement.OnFileGroupOrPartitionScheme));
        CheckTextImage(statement.OnFileGroupOrPartitionScheme, statement.TextImageOn);
        var table = Place(statement.OnFileGroupOrPartitionScheme);
        Raise(table.Failure);
        var indexes = Indexes(statement.Definition).ToList();
        if (indexes.Exists(index => index.MayBeClustered && index.Space is not null) && indexes.Exists(index => index.Space is null))
        {
            throw DdlStatementBinder.NotPorted("IndexDataSpaceInheritance");
        }

        var failures = indexes.Select(index => CheckIndex(index, table)).OfType<Failure>().ToList();
        if (failures.Select(failure => failure.Number).Distinct().Skip(1).Any())
        {
            throw DdlStatementBinder.NotPorted("IndexDataSpaceErrorOrder");
        }

        Raise(failures.FirstOrDefault());
    }

    private void CheckTextImage(FileGroupOrPartitionScheme? table, IdentifierOrValueExpression? textImage)
    {
        if (textImage is null)
        {
            return;
        }

        if (table is not null && binder.DataSpaces.FindScheme(table.Name.Value, names) is not null)
        {
            throw binder.Raise(TextImageOnPartitionedTable, 1);
        }

        var name = textImage.Value;
        if (string.Equals(name, DefaultFilegroup, StringComparison.OrdinalIgnoreCase) || IsFilegroup(name))
        {
            return;
        }

        if (!binder.DataSpaces.Complete && binder.DataSpaces.FindScheme(name, names) is null)
        {
            throw DdlStatementBinder.NotPorted("UnknownDataSpace");
        }

        throw binder.Raise(InvalidDataSpace, 1, "filegroup", name);
    }

    private bool IsFilegroup(string name) => names.Equals(name, PrimaryFilegroup) || binder.DataSpaces.HasFilegroup(name, names);

    private Failure? NameFailure(FileGroupOrPartitionScheme? space)
    {
        if (space is null)
        {
            return null;
        }

        var name = space.Name.Value;
        var columns = space.PartitionSchemeColumns.Count;
        if ((columns == 0 && string.Equals(name, DefaultFilegroup, StringComparison.OrdinalIgnoreCase))
            || binder.DataSpaces.FindScheme(name, names) is not null
            || IsFilegroup(name))
        {
            return null;
        }

        return binder.DataSpaces.Complete
            ? new Failure(InvalidDataSpace, 1, [columns == 0 ? "filegroup" : "partition scheme", name])
            : throw DdlStatementBinder.NotPorted("UnknownDataSpace");
    }

    private void Raise(Failure? failure)
    {
        if (failure is not null)
        {
            throw binder.Raise(failure.Number, failure.State, failure.Arguments);
        }
    }

    private Failure? CheckIndex(TableIndex index, Placement table)
    {
        var placement = index.Space is null ? table : Place(index.Space);
        if (placement.Failure is not null || !placement.Partitioned || !index.Unique)
        {
            return placement.Failure;
        }

        var missing = placement.Columns.FirstOrDefault(column => !index.Keys.Exists(key => names.Equals(key, column)));
        return missing is null ? null : new Failure(PartitionColumnNotInUniqueKey, 1, [missing, index.Name]);
    }

    private Placement Place(FileGroupOrPartitionScheme? space)
    {
        if (space is null)
        {
            return new Placement(false, [], null);
        }

        var name = space.Name.Value;
        var columns = space.PartitionSchemeColumns.Select(column => column.Value).ToList();
        if (columns.Count == 0 && string.Equals(name, DefaultFilegroup, StringComparison.OrdinalIgnoreCase))
        {
            return new Placement(false, columns, null);
        }

        if (NameFailure(space) is { } unknown)
        {
            return new Placement(false, columns, unknown);
        }

        var scheme = binder.DataSpaces.FindScheme(name, names);
        var resolved = new List<DefinedColumn>();
        foreach (var column in columns)
        {
            if (state.FindColumn(column, names) is not { } defined)
            {
                return new Placement(false, columns, new Failure(UnknownPartitionColumn, 1, [column]));
            }

            if (ColumnFailure(defined) is { } failure)
            {
                return new Placement(false, columns, failure);
            }

            resolved.Add(defined);
        }

        if (scheme is null)
        {
            return new Placement(false, columns, columns.Count == 0 ? null : new Failure(NotAPartitionScheme, 1, [name]));
        }

        Partitioned = true;
        return new Placement(true, columns, FunctionFailure(scheme, resolved));
    }

    private Failure? ColumnFailure(DefinedColumn column)
    {
        if (column.IsInvalidKeyType)
        {
            throw DdlStatementBinder.NotPorted("PartitionColumnTypeRestriction");
        }

        if (!column.Computed || column.Persisted)
        {
            return null;
        }

        return new Failure(PartitionColumnNotPersisted, 1, [column.Name, state.TableName]);
    }

    private Failure? FunctionFailure(CatalogPartitionScheme scheme, List<DefinedColumn> columns)
    {
        var function = binder.DataSpaces.FindFunction(scheme.FunctionName, names)
            ?? throw DdlStatementBinder.NotPorted("UnknownPartitionFunction");
        if (function.ParameterTypes.Count != columns.Count)
        {
            return new Failure(PartitionColumnCountMismatch, 1, [function.Name, function.ParameterTypes.Count, columns.Count]);
        }

        for (var i = 0; i < columns.Count; i++)
        {
            var declared = function.ParameterTypes[i] ?? throw DdlStatementBinder.NotPorted("PartitionParameterType");
            var collation = declared.Collation?.Name ?? binder.DatabaseCollationName;
            if (declared.IsStringFamily && !CollationWords.TryGet(collation, out _))
            {
                throw DdlStatementBinder.NotPorted("PartitionParameterCollation");
            }

            var parameter = SqlTypeInfo.ToOperandType(declared, collation, true)
                ?? throw DdlStatementBinder.NotPorted("PartitionParameterType");
            var type = columns[i].Type;
            if (type.Xvt != parameter.Xvt || type.Length != parameter.Length || type.Precision != parameter.Precision || type.Scale != parameter.Scale)
            {
                return new Failure(PartitionColumnTypeMismatch, 1, [columns[i].Name, columns[i].SqlType.Category.ToString(), function.Name, declared.Category.ToString()]);
            }

            if (type.CollationWord != parameter.CollationWord)
            {
                return new Failure(PartitionColumnCollationMismatch, 1, [columns[i].Name, function.Name]);
            }
        }

        return null;
    }

    private static IEnumerable<TableIndex> Indexes(TableDefinition table)
    {
        foreach (var constraint in table.TableConstraints.OfType<UniqueConstraintDefinition>())
        {
            yield return Keyed(constraint, null);
        }

        foreach (var index in table.Indexes)
        {
            yield return Keyed(index, null);
        }

        foreach (var column in table.ColumnDefinitions)
        {
            foreach (var constraint in column.Constraints.OfType<UniqueConstraintDefinition>())
            {
                yield return Keyed(constraint, column.ColumnIdentifier.Value);
            }

            if (column.Index is { } index)
            {
                yield return Keyed(index, column.ColumnIdentifier.Value);
            }
        }
    }

    private static TableIndex Keyed(UniqueConstraintDefinition constraint, string? column) => new(
        constraint.ConstraintIdentifier?.Value ?? string.Empty,
        KeysOf(constraint.Columns, column),
        true,
        constraint.Clustered != false && constraint.IndexType?.IndexTypeKind is not (IndexTypeKind.NonClustered or IndexTypeKind.NonClusteredHash)
            && (constraint.IsPrimaryKey || constraint.Clustered == true || constraint.IndexType?.IndexTypeKind == IndexTypeKind.Clustered),
        constraint.OnFileGroupOrPartitionScheme);

    private static TableIndex Keyed(IndexDefinition index, string? column) => new(
        index.Name.Value,
        KeysOf(index.Columns, column),
        index.Unique,
        index.IndexType?.IndexTypeKind is IndexTypeKind.Clustered or IndexTypeKind.ClusteredColumnStore,
        index.OnFileGroupOrPartitionScheme);

    private static List<string> KeysOf(IList<ColumnWithSortOrder> keys, string? column) =>
        keys.Count == 0 && column is not null
            ? [column]
            : keys.Select(key => key.Column.MultiPartIdentifier.Identifiers[^1].Value).ToList();

    private sealed record Failure(int Number, int State, object?[] Arguments);

    private sealed record Placement(bool Partitioned, List<string> Columns, Failure? Failure);

    private sealed record TableIndex(string Name, List<string> Keys, bool Unique, bool MayBeClustered, FileGroupOrPartitionScheme? Space);
}
