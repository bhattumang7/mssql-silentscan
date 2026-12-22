namespace SilentScan.Core.Optimizer.Ir;

public sealed record IndexDefinitionShape(
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<string>? IncludedColumns,
    IReadOnlyList<string>? PartitionColumns,
    IReadOnlyList<string>? ColumnstoreOrderColumns,
    bool Clustered,
    bool Unique,
    bool Columnstore,
    bool IgnoreDuplicateKey);

public sealed class IndexDefinitionCompilation(DdlStatementBinder binder, BindSettings settings, StringComparer names)
{
    private const int ListLimit = 32;

    private const int SmallKeyLimit = 16;

    private const int TooManyKeyColumns = 1904;

    private const int DuplicateColumn = 1909;

    private const int IncludeOnClusteredIndex = 10601;

    private const int TooManyPartitionColumns = 2728;

    private const int DuplicatePartitionColumn = 2703;

    private const int TooManyOrderColumns = 35332;

    private const int DuplicateOrderColumn = 35331;

    private const int ConflictingOptions = 1916;

    public void Compile(IndexDefinitionShape index)
    {
        ArgumentNullException.ThrowIfNull(index);
        var limit = index.Columnstore ? index.KeyColumns.Count : ListLimit;
        CheckRepeatedKeys(index.KeyColumns, limit);
        var maximum = settings.LargeIndexKeys ? ListLimit : SmallKeyLimit;
        if (index.KeyColumns.Count > maximum && !index.Columnstore)
        {
            throw binder.Raise(TooManyKeyColumns, 1, index.KeyColumns.Count, maximum);
        }

        CheckIncluded(index);
        CheckList(index.PartitionColumns, TooManyPartitionColumns, 1, DuplicatePartitionColumn);
        CheckList(index.ColumnstoreOrderColumns, TooManyOrderColumns, 1, DuplicateOrderColumn);
        if (index.IgnoreDuplicateKey && !index.Unique)
        {
            throw binder.Raise(ConflictingOptions, 4, "ignore_dup_key", "nonunique");
        }
    }

    private void CheckRepeatedKeys(IReadOnlyList<string> keys, int limit)
    {
        for (var i = 0; i < keys.Count && i < limit; i++)
        {
            for (var j = i + 1; j < keys.Count && j - i <= limit; j++)
            {
                if (names.Equals(keys[i], keys[j]))
                {
                    throw binder.Raise(DuplicateColumn, 1, keys[j]);
                }
            }
        }
    }

    private void CheckIncluded(IndexDefinitionShape index)
    {
        if (index.IncludedColumns is not { } included)
        {
            return;
        }

        if (index.Clustered)
        {
            throw binder.Raise(IncludeOnClusteredIndex, 1);
        }

        for (var i = 0; i < included.Count; i++)
        {
            foreach (var key in index.KeyColumns)
            {
                if (names.Equals(included[i], key))
                {
                    throw binder.Raise(DuplicateColumn, 2, key);
                }
            }

            for (var j = included.Count - 1; j > i; j--)
            {
                if (names.Equals(included[i], included[j]))
                {
                    throw binder.Raise(DuplicateColumn, 2, included[j]);
                }
            }
        }
    }

    private void CheckList(IReadOnlyList<string>? columns, int tooMany, int tooManyState, int duplicate)
    {
        if (columns is null)
        {
            return;
        }

        if (columns.Count > ListLimit)
        {
            throw binder.Raise(tooMany, tooManyState, ListLimit);
        }

        for (var i = 0; i < columns.Count; i++)
        {
            for (var j = columns.Count - 1; j > i; j--)
            {
                if (names.Equals(columns[i], columns[j]))
                {
                    throw binder.Raise(duplicate, 2, columns[j]);
                }
            }
        }
    }
}
