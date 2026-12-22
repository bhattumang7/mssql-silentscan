using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class CreateIndexCompilation(DdlStatementBinder binder, BindSettings settings, StringComparer names)
{
    public void Compile(CreateIndexStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        if (statement.IndexOptions.Count != 0 || statement.FileStreamOn is not null)
        {
            throw DdlStatementBinder.NotPorted("IndexOptionParse");
        }

        if (statement.FilterPredicate is not null)
        {
            throw DdlStatementBinder.NotPorted("IndexFilterBinding");
        }

        var shape = new IndexDefinitionShape(
            statement.Columns.Select(column => Name(column.Column)).ToList(),
            statement.IncludeColumns.Count == 0 ? null : statement.IncludeColumns.Select(Name).ToList(),
            statement.OnFileGroupOrPartitionScheme is { PartitionSchemeColumns.Count: > 0 } scheme
                ? scheme.PartitionSchemeColumns.Select(column => column.Value).ToList()
                : null,
            ColumnstoreOrderColumns: null,
            Clustered: statement.Clustered == true,
            Unique: statement.Unique,
            Columnstore: false,
            IgnoreDuplicateKey: false);
        new IndexDefinitionCompilation(binder, settings, names).Compile(shape);
        if (settings.IndexElevationConfigured)
        {
            throw DdlStatementBinder.NotPorted("IndexElevation");
        }

        throw DdlStatementBinder.NotPorted("IndexCreationExecution");
    }

    private static string Name(ColumnReferenceExpression column) =>
        column is { ColumnType: ColumnType.Regular, MultiPartIdentifier.Count: 1 }
            ? column.MultiPartIdentifier.Identifiers[0].Value
            : throw DdlStatementBinder.NotPorted("IndexColumnParse");
}
