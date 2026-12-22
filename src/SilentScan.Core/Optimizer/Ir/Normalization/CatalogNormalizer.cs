using SilentScan.Core.Catalog;

namespace SilentScan.Core.Optimizer.Ir.Normalization;

public sealed class CatalogNormalizer(BindSession session) : Normalizer(session)
{
    protected internal override bool HoldsConstantOrBound(BoundExpression group, ColRefId column)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.Operator is not Operators.GetOperator { Table: { } binding })
        {
            throw new NotSupportedException($"constraint facts of {group.Operator.GetType().Name}");
        }

        var table = TableOf(binding);
        var scanned = Session.Catalog.Scanned!;
        if (scanned.CheckConstraints.Any(constraint => scanned.IdentifierComparer.Equals(constraint.TableQualifiedName, table.QualifiedName)))
        {
            throw new NotSupportedException($"constraint facts from the check constraints of {table.QualifiedName}");
        }

        return table.RowCount == 1 ? throw new NotSupportedException("constraint facts of a one row table") : false;
    }

    protected internal override bool HasConstraintFacts(BoundExpression group) =>
        throw new NotSupportedException("the constraint property of a group");

    protected internal override object? SourceMarkOf(BoundExpression group) =>
        throw new NotSupportedException("the source object of a group");

    protected internal override ColRefSet NullRejectedColumns(BoundExpression predicate) =>
        throw new NotSupportedException("the null rejecting columns of an expression");

    protected internal override bool IsDeterministic(BoundExpression expression) =>
        throw new NotSupportedException("determinism of an expression");

    protected internal override bool IsEmptyWithoutSideEffects(BoundExpression group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return HasConstantPredicate(group)
            ? throw new NotSupportedException("maximum cardinality below a constant predicate")
            : false;
    }

    protected internal override GroupKeys? KeysOf(TableBinding table)
    {
        var catalog = TableOf(table);
        var comparer = Session.Catalog.Scanned!.IdentifierComparer;
        var keys = new List<IReadOnlyList<ColRefId>>();
        foreach (var index in catalog.Indexes.Where(index => index.IsUnique && !index.IsFiltered && !index.IsDisabled))
        {
            var columns = index.KeyColumns.Select(name => Columns.OfTable(table, OrdinalOf(catalog, name, comparer))).ToList();
            if (keys.Any(key => key.All(columns.Contains)))
            {
                continue;
            }

            keys.RemoveAll(key => columns.All(key.Contains));
            keys.Add(columns);
        }

        return keys.Count == 0 ? null : new GroupKeys(new HashSet<int> { 0 }, [new GroupKeyGroup(keys, table)]);
    }

    protected internal override double MaximumRowsOf(TableBinding table) => double.MaxValue;

    private static int OrdinalOf(CatalogTable table, string name, StringComparer comparer)
    {
        for (var ordinal = 0; ordinal < table.Columns.Count; ordinal++)
        {
            if (comparer.Equals(table.Columns[ordinal].Name, name))
            {
                return ordinal;
            }
        }

        throw new NotSupportedException($"index key column {name} of {table.QualifiedName}");
    }

    private static CatalogTable TableOf(TableBinding binding) =>
        (binding.Found?.Relation as ScannedRelation)?.Table ?? throw new NotSupportedException($"catalog table of {binding.DisplayName}");

    private static bool HasConstantPredicate(BoundExpression expression) =>
        (expression.Operator is Operators.SelectOperator && expression.Children[1]!.Operator is BoundConstant)
        || (expression.Operator is Operators.JoinOperator && expression.Children[2]?.Operator is BoundConstant)
        || (expression.Operator is Operators.RelationalOperator
            && expression.Children.Any(child => child?.Operator is Operators.RelationalOperator && HasConstantPredicate(child)));

}
