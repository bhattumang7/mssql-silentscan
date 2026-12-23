using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed record DmlColumnWrite(uint ColumnId, ConstraintDomain NewValue, bool IsConstant = false);

public sealed record DmlMergeActions(bool HasInsert, bool HasDelete, IReadOnlyList<uint> InsertedColumnIds, IReadOnlyList<uint> InsertLocatorColumnIds);

public sealed record DmlTarget(HalloweenStatementType Statement, CatalogTable Table, int Reads, string? UnsupportedShape)
{
    public IReadOnlyList<DmlColumnWrite> Writes { get; init; } = [];

    public DmlMergeActions? MergeActions { get; init; }

    public static DmlTarget? From(TSqlStatement statement, DatabaseCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);
        switch (statement)
        {
            case InsertStatement { InsertSpecification: { InsertSource: SelectInsertSource source } spec } insert:
                {
                    var shape = new ReadShape(catalog);
                    source.Select.Accept(shape);
                    return Resolve(HalloweenStatementType.Insert, spec.Target, catalog, shape, insert.WithCtesAndXmlNamespaces, shape.References);
                }

            case DeleteStatement delete:
                return Delete(delete, catalog);
            case UpdateStatement update:
                return Update(update, catalog);
            case MergeStatement { MergeSpecification: { } merge } statementWithCtes:
                return MergeTarget(merge, statementWithCtes.WithCtesAndXmlNamespaces, catalog);
            default:
                return null;
        }
    }

    private static DmlTarget? MergeTarget(MergeSpecification specification, WithCtesAndXmlNamespaces? withClause, DatabaseCatalog catalog)
    {
        var shape = new ReadShape(catalog);
        specification.TableReference?.Accept(shape);
        specification.SearchCondition?.Accept(shape);
        foreach (var clause in specification.ActionClauses)
        {
            clause.Accept(shape);
        }

        var resolved = Resolve(HalloweenStatementType.Merge, specification.Target, catalog, shape, withClause, shape.References + 1);
        return resolved is null ? null : WithMergeActions(resolved, specification, catalog);
    }

    private static DmlTarget WithMergeActions(DmlTarget target, MergeSpecification specification, DatabaseCatalog catalog)
    {
        var comparer = catalog.IdentifierComparer;
        var updates = specification.ActionClauses.Select(static clause => clause.Action).OfType<UpdateMergeAction>().SelectMany(static action => action.SetClauses).ToList();
        var written = WithWrites(target, updates, null, catalog);
        var columns = target.Table.Columns.ToList();
        var alias = specification.TableAlias?.Value ?? ((NamedTableReference)specification.Target).SchemaObject.BaseIdentifier.Value;
        var equalities = new List<(string Column, ScalarExpression Value)>();
        CollectLocatorEqualities(specification.SearchCondition, alias, columns, comparer, equalities);

        var inserted = new List<uint>();
        var locators = new List<uint>();
        var unsupported = written.UnsupportedShape;
        var hasInsert = false;
        foreach (var insert in specification.ActionClauses.Select(static clause => clause.Action).OfType<InsertMergeAction>())
        {
            hasInsert = true;
            if (insert.Columns.Count == 0 || insert.Source is not { RowValues: [var row] } || row.ColumnValues.Count != insert.Columns.Count)
            {
                unsupported ??= "a MERGE insert without a column list is not ported";
                continue;
            }

            for (var position = 0; position < insert.Columns.Count; position++)
            {
                var name = insert.Columns[position].MultiPartIdentifier.Identifiers[^1].Value;
                var ordinal = columns.FindIndex(column => comparer.Equals(column.Name, name));
                if (ordinal < 0)
                {
                    unsupported ??= "an inserted column was not found in the target table";
                    continue;
                }

                inserted.Add((uint)(ordinal + 1));
                var value = row.ColumnValues[position];
                if (equalities.Exists(equality => comparer.Equals(equality.Column, name) && SameExpression(equality.Value, value, comparer)))
                {
                    locators.Add((uint)(ordinal + 1));
                }
            }
        }

        var hasDelete = specification.ActionClauses.Any(static clause => clause.Action is DeleteMergeAction);
        return written with { UnsupportedShape = unsupported, MergeActions = new DmlMergeActions(hasInsert, hasDelete, inserted, locators) };
    }

    private static void CollectLocatorEqualities(
        BooleanExpression? condition,
        string alias,
        List<CatalogColumn> columns,
        StringComparer comparer,
        List<(string Column, ScalarExpression Value)> equalities)
    {
        switch (condition)
        {
            case BooleanParenthesisExpression parenthesis:
                CollectLocatorEqualities(parenthesis.Expression, alias, columns, comparer, equalities);
                break;
            case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } both:
                CollectLocatorEqualities(both.FirstExpression, alias, columns, comparer, equalities);
                CollectLocatorEqualities(both.SecondExpression, alias, columns, comparer, equalities);
                break;
            case BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } comparison:
                if (TargetColumn(comparison.FirstExpression, alias, columns, comparer) is { } first)
                {
                    equalities.Add((first, comparison.SecondExpression));
                }
                else if (TargetColumn(comparison.SecondExpression, alias, columns, comparer) is { } second)
                {
                    equalities.Add((second, comparison.FirstExpression));
                }

                break;
            default:
                break;
        }
    }

    private static string? TargetColumn(ScalarExpression side, string alias, List<CatalogColumn> columns, StringComparer comparer)
    {
        if (side is not ColumnReferenceExpression { MultiPartIdentifier: { Count: > 0 } identifier })
        {
            return null;
        }

        var name = identifier.Identifiers[^1].Value;
        var ofTarget = identifier.Count == 1
            ? columns.Exists(column => comparer.Equals(column.Name, name))
            : comparer.Equals(identifier.Identifiers[^2].Value, alias);
        return ofTarget ? name : null;
    }

    private static bool SameExpression(ScalarExpression first, ScalarExpression second, StringComparer comparer) => (first, second) switch
    {
        (ParenthesisExpression left, _) => SameExpression(left.Expression, second, comparer),
        (_, ParenthesisExpression right) => SameExpression(first, right.Expression, comparer),
        (UnaryExpression left, UnaryExpression right) =>
            left.UnaryExpressionType == right.UnaryExpressionType && SameExpression(left.Expression, right.Expression, comparer),
        (BinaryExpression left, BinaryExpression right) =>
            left.BinaryExpressionType == right.BinaryExpressionType
            && SameExpression(left.FirstExpression, right.FirstExpression, comparer)
            && SameExpression(left.SecondExpression, right.SecondExpression, comparer),
        (ColumnReferenceExpression { MultiPartIdentifier: { } left }, ColumnReferenceExpression { MultiPartIdentifier: { } right }) =>
            left.Identifiers.Select(static part => part.Value).SequenceEqual(right.Identifiers.Select(static part => part.Value), comparer),
        (VariableReference left, VariableReference right) => comparer.Equals(left.Name, right.Name),
        (Literal left, Literal right) => left.LiteralType == right.LiteralType && string.Equals(left.Value, right.Value, StringComparison.Ordinal),
        _ => false,
    };

    private static DmlTarget? Delete(DeleteStatement delete, DatabaseCatalog catalog)
    {
        var specification = delete.DeleteSpecification;
        var shape = new ReadShape(catalog);
        specification.FromClause?.Accept(shape);
        specification.WhereClause?.Accept(shape);
        var inFrom = specification.FromClause is { } from ? SqlAlgebrizer.TargetInFromClause(from, specification.Target) : null;
        var reads = shape.References + (inFrom is null ? 1 : 0);
        return Resolve(HalloweenStatementType.Delete, inFrom ?? specification.Target, catalog, shape, delete.WithCtesAndXmlNamespaces, reads);
    }

    private static DmlTarget? Update(UpdateStatement update, DatabaseCatalog catalog)
    {
        var specification = update.UpdateSpecification;
        var shape = new ReadShape(catalog);
        specification.FromClause?.Accept(shape);
        specification.WhereClause?.Accept(shape);
        foreach (var clause in specification.SetClauses)
        {
            clause.Accept(shape);
        }

        var inFrom = specification.FromClause is { } from ? SqlAlgebrizer.TargetInFromClause(from, specification.Target) : null;
        var reads = shape.References + (inFrom is null ? 1 : 0);
        var target = Resolve(HalloweenStatementType.Update, inFrom ?? specification.Target, catalog, shape, update.WithCtesAndXmlNamespaces, reads);
        return target is null ? null : WithWrites(target, specification.SetClauses, specification.WhereClause, catalog);
    }

    private static DmlTarget WithWrites(DmlTarget target, IList<SetClause> clauses, WhereClause? where, DatabaseCatalog catalog)
    {
        var comparer = catalog.IdentifierComparer;
        var columns = target.Table.Columns.ToList();
        var fixedColumns = target.Reads == 1 ? FixedByPredicate(target.Table, where?.SearchCondition, columns, comparer) : [];
        var writes = new List<DmlColumnWrite>();
        var names = new HashSet<string>(comparer);
        foreach (var clause in clauses)
        {
            if (clause is not AssignmentSetClause assignment)
            {
                return target with { UnsupportedShape = target.UnsupportedShape ?? "a method call that writes a column is not ported" };
            }

            if (assignment.Column?.MultiPartIdentifier is not { Count: > 0 } identifier)
            {
                continue;
            }

            var name = identifier.Identifiers[^1].Value;
            var ordinal = columns.FindIndex(column => comparer.Equals(column.Name, name));
            if (ordinal < 0)
            {
                return target with { UnsupportedShape = target.UnsupportedShape ?? "a written column was not found in the target table" };
            }

            names.Add(columns[ordinal].Name);
            var value = assignment.AssignmentKind == AssignmentKind.Equals ? NewValue(assignment.NewValue) : ConstraintDomain.Unconstrained;
            var constant = assignment.AssignmentKind == AssignmentKind.Equals
                && (IsConstant(assignment.NewValue)
                    || (target.Reads == 1 && (IsColumn(assignment.NewValue, columns[ordinal].Name, comparer) || IsFixedColumn(assignment.NewValue, fixedColumns))));
            writes.Add(new DmlColumnWrite((uint)(ordinal + 1), value, constant));
        }

        for (var ordinal = 0; ordinal < columns.Count; ordinal++)
        {
            if (columns[ordinal] is { IsComputed: true, ComputedDefinitionText: { } definition } && ReferencesAny(definition, names))
            {
                writes.Add(new DmlColumnWrite((uint)(ordinal + 1), ConstraintDomain.Unconstrained));
            }
        }

        return target with { Writes = writes };
    }

    private static bool IsConstant(ScalarExpression value) => value switch
    {
        Literal or VariableReference => true,
        ParenthesisExpression parenthesis => IsConstant(parenthesis.Expression),
        UnaryExpression unary => IsConstant(unary.Expression),
        BinaryExpression binary => IsConstant(binary.FirstExpression) && IsConstant(binary.SecondExpression),
        _ => false,
    };

    private static bool IsColumn(ScalarExpression value, string name, StringComparer comparer) =>
        value is ColumnReferenceExpression { MultiPartIdentifier: { Count: > 0 } identifier } && comparer.Equals(identifier.Identifiers[^1].Value, name);

    private static bool IsFixedColumn(ScalarExpression value, HashSet<string> fixedColumns) =>
        value is ColumnReferenceExpression { MultiPartIdentifier: { Count: > 0 } identifier } && fixedColumns.Contains(identifier.Identifiers[^1].Value);

    private static HashSet<string> FixedByPredicate(CatalogTable table, BooleanExpression? condition, List<CatalogColumn> columns, StringComparer comparer)
    {
        var equalities = new List<(string Column, ScalarExpression Value)>();
        CollectLocatorEqualities(condition, table.Name, columns, comparer, equalities);
        var fixedColumns = new HashSet<string>(comparer);
        foreach (var (column, value) in equalities)
        {
            if (columns.Find(candidate => comparer.Equals(candidate.Name, column)) is { Type: { } type } && ConvertsToColumn(value, type))
            {
                fixedColumns.Add(column);
            }
        }

        return fixedColumns;
    }

    private static bool ConvertsToColumn(ScalarExpression value, SqlType column) => value switch
    {
        StringLiteral => true,
        IntegerLiteral => !column.IsStringFamily,
        _ => false,
    };

    private static ConstraintDomain NewValue(ScalarExpression value) => value switch
    {
        ParenthesisExpression parenthesis => NewValue(parenthesis.Expression),
        NullLiteral => ConstraintDomain.NullOnly,
        IntegerLiteral or NumericLiteral when value is Literal literal
            && decimal.TryParse(literal.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) => ConstraintDomain.FromEquals(number),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral or NumericLiteral } negative
            when decimal.TryParse(((Literal)negative.Expression).Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) => ConstraintDomain.FromEquals(-number),
        _ => ConstraintDomain.Unconstrained,
    };

    internal static bool ReferencesAny(string definition, HashSet<string> names)
    {
        var parsed = SqlScriptParser.ParseText("computed column", "SELECT " + definition);
        if (parsed.HasErrors || parsed.Fragment is null)
        {
            return true;
        }

        var references = new ColumnNames();
        parsed.Fragment.Accept(references);
        return references.Names.Exists(names.Contains);
    }

    private sealed class ColumnNames : TSqlFragmentVisitor
    {
        public List<string> Names { get; } = [];

        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier is { Count: > 0 } identifier)
            {
                Names.Add(identifier.Identifiers[^1].Value);
            }
        }
    }

    private static DmlTarget? Resolve(
        HalloweenStatementType statement,
        TableReference target,
        DatabaseCatalog catalog,
        ReadShape shape,
        WithCtesAndXmlNamespaces? withClause,
        int reads) =>
        target is NamedTableReference named && Find(catalog, named) is { } table
            ? new DmlTarget(statement, table, reads, withClause is not null ? "a common table expression is not ported" : shape.Unsupported)
            : null;

    private static CatalogTable? Find(DatabaseCatalog catalog, NamedTableReference named) =>
        catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject)));

    private sealed class ReadShape(DatabaseCatalog catalog) : TSqlFragmentVisitor
    {
        public int References { get; private set; }

        public string? Unsupported { get; private set; }

        public override void Visit(BinaryQueryExpression node) => Unsupported ??= "a set operator is not ported";

        public override void Visit(FunctionCall node)
        {
            if (node.CallTarget is not null)
            {
                Unsupported ??= "a user function call is not ported";
            }
        }

        public override void Visit(TableReference node)
        {
            switch (node)
            {
                case NamedTableReference named:
                    References++;
                    if (Find(catalog, named) is not { Kind: CatalogTableKind.Table })
                    {
                        Unsupported ??= "a read of something other than a base table is not ported";
                    }

                    break;
                case QualifiedJoin or UnqualifiedJoin or JoinParenthesisTableReference or QueryDerivedTable:
                    break;
                default:
                    Unsupported ??= "a table source other than a base table is not ported";
                    break;
            }
        }
    }
}
