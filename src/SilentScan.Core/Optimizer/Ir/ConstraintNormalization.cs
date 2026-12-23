namespace SilentScan.Core.Optimizer.Ir;

public sealed class ConstraintNormalization(DdlStatementBinder binder, StringComparer names, string tableName)
{
    private const char TemporaryPrefix = '#';

    private const int MaximumForeignKeyColumns = 32;

    private const int ConflictingNullability = 8150;

    private const int TemporaryConstraintName = 8166;

    private const int DuplicateName = 8168;

    private const int RepeatedColumnConstraint = 8148;

    private const int PrimaryKeyAndUniqueOnColumn = 8151;

    private const int IndexAndKeyOnColumn = 10793;

    private const int SecondPrimaryKey = 8110;

    private const int SecondClusteredConstraint = 8112;

    private const int KeyWithoutColumns = 8135;

    private const int DuplicateForeignKeyColumn = 8136;

    private const int TooManyForeignKeyColumns = 8138;

    private const int ForeignKeyColumnCountMismatch = 8139;

    private const int ColumnForeignKeyNamesSeveralColumns = 8140;

    private const int IdentityOnNullableColumn = 8147;

    private const int SecondRowGuidColumn = 8196;

    private readonly HashSet<string> declaredNames = new(DeclaredNameComparer.Instance);

    private readonly HashSet<ConstraintKind> seenOnColumn = [];

    private ColumnDefinitionNode? column;

    private ConstraintDefinitionNode? primaryKey;

    private ConstraintDefinitionNode? writtenClustered;

    private bool rowGuidSeen;

    public IReadOnlyList<ConstraintDefinitionNode> Normalize(IReadOnlyList<TableDefinitionNode> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var remaining = MergeNullability(definition);
        column = null;
        seenOnColumn.Clear();
        foreach (var node in remaining)
        {
            if (node is ColumnDefinitionNode declared)
            {
                column = declared;
                seenOnColumn.Clear();
                continue;
            }

            Apply((ConstraintDefinitionNode)node);
        }

        return ClusteredFirst(remaining.OfType<ConstraintDefinitionNode>().ToList());
    }

    private List<ConstraintDefinitionNode> ClusteredFirst(List<ConstraintDefinitionNode> constraints)
    {
        var clustered = writtenClustered ?? (primaryKey is { Nonclustered: false } ? primaryKey : null);
        if (clustered is not null)
        {
            constraints.Remove(clustered);
            constraints.Insert(0, clustered);
        }

        return constraints;
    }

    private List<TableDefinitionNode> MergeNullability(IReadOnlyList<TableDefinitionNode> definition)
    {
        var remaining = new List<TableDefinitionNode>();
        var declaredAlready = false;
        ColumnDefinitionNode? current = null;
        foreach (var node in definition)
        {
            if (node is ColumnDefinitionNode declared)
            {
                current = declared;
                declaredAlready = false;
            }

            if (node is not ConstraintDefinitionNode { Kind: ConstraintKind.Nullability } nullability)
            {
                remaining.Add(node);
                continue;
            }

            var owner = current ?? throw new NotSupportedException("A nullability mark before any column is not ported.");
            if (declaredAlready)
            {
                throw binder.Raise(ConflictingNullability, 0, owner.Name, tableName);
            }

            declaredAlready = true;
            if (!owner.Computed && !nullability.NotNull)
            {
                owner.DeclaredNullable = true;
            }
        }

        return remaining;
    }

    private void Apply(ConstraintDefinitionNode constraint)
    {
        CheckNames(constraint);
        if (constraint.ColumnLevel)
        {
            CheckColumnCombination(constraint);
        }
        else
        {
            seenOnColumn.Clear();
            column = null;
        }

        switch (constraint.Kind)
        {
            case ConstraintKind.PrimaryKey:
                if (primaryKey is not null)
                {
                    throw binder.Raise(SecondPrimaryKey, 0, tableName);
                }

                primaryKey = constraint;
                ApplyIndexed(constraint);
                break;
            case ConstraintKind.Unique:
            case ConstraintKind.Index:
                ApplyIndexed(constraint);
                break;
            case ConstraintKind.ForeignKey:
                ApplyForeignKey(constraint);
                break;
            case ConstraintKind.RowGuid:
                if (rowGuidSeen)
                {
                    throw binder.Raise(SecondRowGuidColumn, 1);
                }

                rowGuidSeen = true;
                break;
            case ConstraintKind.Identity:
                if (column is { DeclaredNullable: true })
                {
                    throw binder.Raise(IdentityOnNullableColumn, 1, column.Name, tableName);
                }

                break;
        }
    }

    private void CheckNames(ConstraintDefinitionNode constraint)
    {
        if (constraint.Kind is >= ConstraintKind.PrimaryKey and <= ConstraintKind.Default
            && constraint.Name.Length != 0
            && constraint.Name[0] == TemporaryPrefix)
        {
            throw binder.Raise(TemporaryConstraintName, 0, constraint.Name);
        }

        if (constraint.Name.Length != 0 && !declaredNames.Add(constraint.Name))
        {
            throw binder.Raise(DuplicateName, 0, constraint.Name);
        }

        if (constraint.Kind == ConstraintKind.Index && !declaredNames.Add(constraint.IndexName))
        {
            throw binder.Raise(DuplicateName, 1, constraint.IndexName);
        }
    }

    private void CheckColumnCombination(ConstraintDefinitionNode constraint)
    {
        if (!seenOnColumn.Add(constraint.Kind))
        {
            throw binder.Raise(RepeatedColumnConstraint, 0, constraint.Kind, column?.Name, tableName);
        }

        var keyed = seenOnColumn.Contains(ConstraintKind.PrimaryKey) || seenOnColumn.Contains(ConstraintKind.Unique);
        if (seenOnColumn.Contains(ConstraintKind.PrimaryKey) && seenOnColumn.Contains(ConstraintKind.Unique))
        {
            throw binder.Raise(PrimaryKeyAndUniqueOnColumn, 0, column?.Name, tableName);
        }

        if (seenOnColumn.Contains(ConstraintKind.Index) && keyed)
        {
            throw binder.Raise(IndexAndKeyOnColumn, 0, column?.Name, tableName);
        }
    }

    private void ApplyIndexed(ConstraintDefinitionNode constraint)
    {
        if (constraint.KeyColumns is null)
        {
            if (!constraint.ColumnLevel || column is null)
            {
                throw binder.Raise(KeyWithoutColumns, 0, tableName);
            }

            constraint.KeyColumns = [column.Name];
        }

        if (!constraint.Clustered)
        {
            return;
        }

        if (writtenClustered is not null)
        {
            throw binder.Raise(SecondClusteredConstraint, 0, tableName);
        }

        writtenClustered = constraint;
    }

    private void ApplyForeignKey(ConstraintDefinitionNode constraint)
    {
        var duplicates = 0;
        var referencing = CountDistinct(constraint.ReferencingColumns, ref duplicates);
        var referenced = CountDistinct(constraint.ReferencedColumns, ref duplicates);
        if (duplicates != 0)
        {
            throw binder.Raise(DuplicateForeignKeyColumn, 1, constraint.Kind, tableName);
        }

        if (referencing > MaximumForeignKeyColumns)
        {
            throw binder.Raise(TooManyForeignKeyColumns, 0, tableName);
        }

        if ((constraint.ReferencingColumns is not null || !constraint.ColumnLevel)
            && constraint.ReferencedColumns is not null
            && referencing != referenced)
        {
            throw binder.Raise(ForeignKeyColumnCountMismatch, 0, tableName);
        }

        if (constraint.ColumnLevel && referenced > 1)
        {
            throw binder.Raise(ColumnForeignKeyNamesSeveralColumns, 0, constraint.Kind, column?.Name, tableName);
        }
    }

    private int CountDistinct(List<string>? columns, ref int duplicates)
    {
        var distinct = new HashSet<string>(names);
        foreach (var name in columns ?? [])
        {
            if (!distinct.Add(name))
            {
                duplicates++;
            }
        }

        return distinct.Count;
    }
}
