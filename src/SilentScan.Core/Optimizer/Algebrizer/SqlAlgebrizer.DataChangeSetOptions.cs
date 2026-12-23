using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static partial class SqlAlgebrizer
{
    private static bool ModuleHasIncorrectSetOptions(AlgebrizerContext ctx) =>
        ctx.ModuleName is { } module
        && ((ctx.Catalog.TryGetModuleUsesQuotedIdentifier(module, out var quoted) && !quoted)
            || (ctx.Catalog.TryGetModuleUsesAnsiNulls(module, out var ansiNulls) && !ansiNulls));

    private static void CheckDataChangeSetOptions(TSqlStatement statement, AlgebrizerContext ctx)
    {
        if (!ModuleHasIncorrectSetOptions(ctx))
        {
            return;
        }

        var (target, from) = statement switch
        {
            InsertStatement insert => (insert.InsertSpecification.Target, (FromClause?)null),
            UpdateStatement update => (update.UpdateSpecification.Target, update.UpdateSpecification.FromClause),
            DeleteStatement delete => (delete.DeleteSpecification.Target, delete.DeleteSpecification.FromClause),
            MergeStatement merge => (merge.MergeSpecification.Target, null),
            _ => (null, null),
        };
        if (target is not NamedTableReference named)
        {
            return;
        }

        var written = from is null ? named : TargetInFromClause(from, named) ?? named;
        var name = ctx.Catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(written.SchemaObject));
        if (ctx.Catalog.Find(name) is { IsMemoryOptimized: false } table
            && DataChangeNeedsSetOptions(table, ChangedColumns(statement, table, ctx.Catalog.IdentifierComparer), ctx.Catalog))
        {
            ctx.ColRefs.HintError ??= IncorrectSetOptionsError;
        }
    }

    private static HashSet<string>? ChangedColumns(TSqlStatement statement, CatalogTable table, StringComparer comparer)
    {
        IEnumerable<SetClause>? clauses = statement switch
        {
            UpdateStatement update => update.UpdateSpecification.SetClauses,
            MergeStatement merge when merge.MergeSpecification.ActionClauses.All(static clause => clause.Action is UpdateMergeAction) =>
                merge.MergeSpecification.ActionClauses.SelectMany(static clause => ((UpdateMergeAction)clause.Action).SetClauses),
            _ => null,
        };
        if (clauses is null)
        {
            return null;
        }

        var written = new HashSet<string>(comparer);
        foreach (var clause in clauses)
        {
            var identifier = clause switch
            {
                AssignmentSetClause assignment => assignment.Column?.MultiPartIdentifier,
                FunctionCallSetClause { MutatorFunction.CallTarget: MultiPartIdentifierCallTarget call } => call.MultiPartIdentifier,
                _ => null,
            };
            if (identifier is { Count: > 0 })
            {
                written.Add(identifier.Identifiers[^1].Value);
            }
        }

        var computed = table.Columns
            .Where(column => column is { IsComputed: true, ComputedDefinitionText: { } definition } && DmlTarget.ReferencesAny(definition, written))
            .Select(static column => column.Name)
            .ToList();
        written.UnionWith(computed);
        var writesColumnSet = table.Columns.Any(column => column.IsColumnSet && written.Contains(column.Name));
        var writesSparse = table.Columns.Any(column => column.IsSparse && written.Contains(column.Name));
        written.UnionWith(table.Columns
            .Where(column => (writesColumnSet && column.IsSparse) || (writesSparse && column.IsColumnSet))
            .Select(static column => column.Name)
            .ToList());
        return written;
    }

    private static bool DataChangeNeedsSetOptions(CatalogTable table, HashSet<string>? changed, DatabaseCatalog catalog)
    {
        var comparer = catalog.IdentifierComparer;
        return table.Indexes.Any(static index => index.IsFiltered && !index.IsDisabled)
            || table.Columns.Any(static column => column is { IsComputed: true, IsPersisted: true })
            || table.Indexes.Any(index => !index.IsDisabled
                && HoldsComputedColumn(table, index, comparer)
                && IsMaintained(table, index, changed, comparer))
            || catalog.GetIndexedViewsReferencing(table.QualifiedName).Any(view => changed is null || ViewUsesAny(view, table, changed, catalog));
    }

    private static bool HoldsComputedColumn(CatalogTable table, CatalogIndex index, StringComparer comparer) =>
        table.Columns.Any(column => column.IsComputed
            && (index.KeyColumns.Contains(column.Name, comparer) || index.IncludedColumns.Contains(column.Name, comparer)));

    private static bool IsMaintained(CatalogTable table, CatalogIndex index, HashSet<string>? changed, StringComparer comparer) =>
        changed is null
        || index.IsClustered
        || index.KeyColumns.Concat(index.IncludedColumns)
            .Concat(table.Indexes.Where(static other => other.IsClustered).SelectMany(static other => other.KeyColumns))
            .Any(column => changed.Contains(column, comparer));

    private static bool ViewUsesAny(string view, CatalogTable table, HashSet<string> changed, DatabaseCatalog catalog)
    {
        if (!catalog.TryGetViewDefinitionText(view, out var definition)
            || SqlScriptParser.ParseText(view, definition) is not { HasErrors: false, Fragment: { } fragment })
        {
            return false;
        }

        var used = new ViewColumnUse(catalog, table);
        fragment.Accept(used);
        return used.Columns.Any(reference => changed.Contains(reference.Name)
            && (reference.Qualifier is null || used.TargetNames.Contains(reference.Qualifier)));
    }

    private sealed class ViewColumnUse(DatabaseCatalog catalog, CatalogTable table) : TSqlFragmentVisitor
    {
        public List<(string? Qualifier, string Name)> Columns { get; } = [];

        public HashSet<string> TargetNames { get; } = new(catalog.IdentifierComparer);

        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier is { Count: > 0 } identifier)
            {
                Columns.Add((identifier.Count > 1 ? identifier.Identifiers[^2].Value : null, identifier.Identifiers[^1].Value));
            }
        }

        public override void Visit(NamedTableReference node)
        {
            var name = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(node.SchemaObject));
            if (catalog.IdentifierComparer.Equals(name, table.QualifiedName))
            {
                TargetNames.Add(node.Alias?.Value ?? node.SchemaObject.BaseIdentifier.Value);
            }
        }
    }
}
