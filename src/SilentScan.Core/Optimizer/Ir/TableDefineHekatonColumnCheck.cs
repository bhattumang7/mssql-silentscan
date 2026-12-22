namespace SilentScan.Core.Optimizer.Ir;

public sealed record HekatonNewColumn(string Name, bool RejectedWithClusteredKey);

public sealed record CompiledConstraintName(string Name);

public interface IHekatonRowLayout
{
    bool HasRowIdColumn { get; set; }

    void AddRowIdColumn();

    void AddKeyColumnName(string name);

    void AddExistingColumn(DefinedTableColumn column);

    void CheckColumn(HekatonNewColumn column);

    int MinimumPossibleSize();
}

public sealed record HekatonColumnInput(
    IReadOnlyList<HekatonNewColumn> Columns,
    HekatonNewColumn? AlteredColumn,
    int? AlteredColumnId,
    CompiledConstraintName? FirstConstraint);

public static class TableDefineHekatonColumnCheck
{
    private const int MaximumRowSize = 8060;

    private const int BigintSize = 8;

    private const int ClusteredIndexExists = 12349;

    private const int RowTooLargeWithRowId = 41833;

    private const int RowTooLarge = 41832;

    private const int ReservedRowTooLarge = 13740;

    private const int ColumnRejectedWithClusteredKey = 41844;

    public static void Check(
        TableDefineState state,
        DdlStatementBinder binder,
        IDefinedRelation? existing,
        IHekatonRowLayout layout,
        HekatonColumnInput input)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(input);
        if (!state.MemoryOptimized)
        {
            return;
        }

        if ((state.Facts & TableDefinitionFacts.ClusteredKey) != 0)
        {
            layout.AddRowIdColumn();
            layout.HasRowIdColumn = true;
        }

        if (state.IsAlter)
        {
            AddExisting(existing ?? throw DdlStatementBinder.NotPorted("MissingAlteredRelation"), layout, input.AlteredColumnId);
        }

        foreach (var column in input.Columns)
        {
            if (state.IsAlter && existing!.HasClusteredIndex)
            {
                throw binder.Raise(ClusteredIndexExists, 1, 1);
            }

            layout.CheckColumn(column);
            if (!state.IsAlter
                && (state.Facts & TableDefinitionFacts.ClusteredKey) != 0
                && column.RejectedWithClusteredKey)
            {
                throw binder.Raise(ColumnRejectedWithClusteredKey, 2);
            }
        }

        if (state.IsAlter && (uint)layout.MinimumPossibleSize() > MaximumRowSize)
        {
            var number = layout.HasRowIdColumn ? RowTooLargeWithRowId : RowTooLarge;
            throw binder.Raise(number, 1, input.FirstConstraint?.Name, state.TableName, MaximumRowSize, MaximumRowSize);
        }

        if (state.ReservesBigintRowSpace && (uint)(layout.MinimumPossibleSize() + BigintSize) > MaximumRowSize)
        {
            throw binder.Raise(ReservedRowTooLarge, 1, MaximumRowSize - BigintSize);
        }

        if (input.AlteredColumn is { } altered)
        {
            layout.CheckColumn(altered);
        }
    }

    private static void AddExisting(IDefinedRelation relation, IHekatonRowLayout layout, int? alteredColumnId)
    {
        foreach (var index in relation.Indexes)
        {
            for (var ordinal = 1; ordinal < index.KeyCount; ordinal++)
            {
                layout.AddKeyColumnName(relation.Column(index.KeyColumnId(ordinal)).Name);
            }
        }

        for (var ordinal = 1; ordinal <= relation.ColumnCount; ordinal++)
        {
            var column = relation.NthColumn(ordinal);
            if (alteredColumnId != column.ColumnId)
            {
                layout.AddExistingColumn(column);
            }
        }
    }
}
