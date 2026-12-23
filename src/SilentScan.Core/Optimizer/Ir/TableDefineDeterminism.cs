namespace SilentScan.Core.Optimizer.Ir;

public sealed class TableDefineDeterminism(DdlStatementBinder binder, StringComparer names, TableDefineState state)
{
    private const uint NonDeterministicBit = 0x10;

    private const uint ImpreciseBit = 0x40;

    private const uint DataAccessBits = 0x300;

    private const uint NonSchemaBoundBit = 0x1000;

    private const int PersistedNonSchemaBound = 4933;

    private const int PersistedDataAccess = 4934;

    private const int PersistedNonDeterministic = 4936;

    private const int KeyNonSchemaBound = 2707;

    private const int KeyDataAccess = 2709;

    private const int KeyNonDeterministic = 2729;

    private const int KeyImprecise = 2799;

    private const string ObjectWord = "table";

    private const int IncorrectSessionOptions = 1934;

    private const int ObjectCreatedWithOptionsOff = 1935;

    private const string CreateTableStatementName = "CREATE TABLE";

    private const string AnsiNulls = "ANSI_NULLS";

    public void CheckPersisted()
    {
        if (state.Columns.Any(column => column.Persisted))
        {
            CheckSessionOptions();
        }

        foreach (var column in state.Columns.Where(column => column.Persisted).OrderBy(column => column.ColumnId))
        {
            if ((column.PropertyFlags & NonDeterministicBit) != 0)
            {
                throw binder.Raise(PersistedNonDeterministic, 1, column.Name, state.TableName);
            }

            if ((column.PropertyFlags & NonSchemaBoundBit) != 0)
            {
                throw binder.Raise(PersistedNonSchemaBound, 2, column.Name, state.TableName);
            }

            if ((column.PropertyFlags & DataAccessBits) != 0)
            {
                throw binder.Raise(PersistedDataAccess, 3, column.Name, state.TableName);
            }
        }
    }

    public void CheckIndexKeys(IReadOnlyList<PendingConstraint> constraints)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        foreach (var constraint in constraints)
        {
            if (constraint.Index is not { } index)
            {
                continue;
            }

            var computed = index.Keys
                .Select(key => state.FindColumn(key.Name, names))
                .OfType<DefinedColumn>()
                .Where(column => column.Computed)
                .ToList();
            if (computed.Count == 0)
            {
                continue;
            }

            foreach (var column in computed)
            {
                CheckKey(constraint.Name, column);
            }

            CheckSessionOptions();
        }
    }

    private void CheckSessionOptions()
    {
        if (binder.IncorrectSetOptions.Contains(AnsiNulls))
        {
            throw binder.Raise(ObjectCreatedWithOptionsOff, 1, state.TableName, AnsiNulls);
        }

        if (binder.IncorrectSetOptions.Count > 0)
        {
            throw binder.Raise(IncorrectSessionOptions, 1, CreateTableStatementName, string.Join(", ", binder.IncorrectSetOptions));
        }
    }

    private void CheckKey(string indexName, DefinedColumn column)
    {
        if ((column.PropertyFlags & NonDeterministicBit) != 0)
        {
            throw binder.Raise(KeyNonDeterministic, 1, column.Name, ObjectWord, state.TableName);
        }

        if ((column.PropertyFlags & NonSchemaBoundBit) != 0)
        {
            throw binder.Raise(KeyNonSchemaBound, 1, column.Name, ObjectWord, state.TableName);
        }

        if ((column.PropertyFlags & DataAccessBits) != 0)
        {
            throw binder.Raise(KeyDataAccess, 1, column.Name, ObjectWord, state.TableName);
        }

        if (!column.Persisted && (column.PropertyFlags & ImpreciseBit) != 0)
        {
            throw binder.Raise(KeyImprecise, 1, indexName, state.TableName, column.Name);
        }
    }
}
