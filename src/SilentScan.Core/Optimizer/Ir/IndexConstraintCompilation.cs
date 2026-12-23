namespace SilentScan.Core.Optimizer.Ir;

public sealed class IndexConstraintCompilation(
    DdlStatementBinder binder,
    BindSettings settings,
    StringComparer names,
    TableDefineState state,
    TableDefineErrors errors)
{
    private const int PrimaryKeyKind = 1;

    private const int UniqueKind = 2;

    private const int ComputedKeyNullable = 1711;

    private const int MissingKeyColumn = 1911;

    private const int InvalidKeyColumnType = 1919;

    private const int PrimaryKeyOnNullableColumn = 8111;

    public CompiledIndexConstraint Compile(PendingConstraint constraint)
    {
        ArgumentNullException.ThrowIfNull(constraint);
        var index = constraint.Index ?? throw DdlStatementBinder.NotPorted("IndexConstraintShape");
        var primary = constraint.Kind == PrimaryKeyKind;
        var definition = new IndexDefinitionShape(
            index.Keys.Select(key => key.Name).ToList(),
            IncludedColumns: null,
            PartitionColumns: null,
            ColumnstoreOrderColumns: null,
            (constraint.Flags & PendingConstraintOptions.Clustered) != 0,
            primary || constraint.Kind == UniqueKind,
            index.Columnstore,
            index.IgnoreDuplicateKey);
        new IndexDefinitionCompilation(binder, settings, names).Compile(definition);
        foreach (var key in index.Keys)
        {
            CompileKey(key.Name, primary);
        }

        return new CompiledIndexConstraint { Columnstore = index.Columnstore, Hash = index.Hash };
    }

    private void CompileKey(string name, bool primary)
    {
        if (state.FindColumn(name, names) is not { } column)
        {
            errors.Raise(true, MissingKeyColumn, 1, name);
            return;
        }

        if (column.IsInvalidKeyType)
        {
            errors.Raise(false, InvalidKeyColumnType, 1, column.Name, state.TableName);
            return;
        }

        if (!primary)
        {
            return;
        }

        if (column.DeclaredNull)
        {
            throw binder.Raise(PrimaryKeyOnNullableColumn, 1, state.TableName);
        }

        if (column.DeclaredNotNull)
        {
            return;
        }

        if (column is { Computed: true, Persisted: false, NullabilityUnknown: true })
        {
            throw column.UnknownNullability();
        }

        if (column.Computed && !column.Persisted && !column.NotNullable)
        {
            throw binder.Raise(ComputedKeyNullable, 1, column.Name, state.TableName);
        }

        column.ForceNotNull();
    }
}
