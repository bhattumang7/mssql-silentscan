using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;

namespace SilentScan.Core.Predicates;

internal sealed class TableHintMap
{
    private readonly List<HintedReference> _references = [];

    private readonly bool _unresolvedOptionHintPreventsSeek;

    private TableHintMap(TSqlFragment scope, IReadOnlyList<TableHintsOptimizerHint> optionHints)
    {
        var collector = new ReferenceCollector(_references);
        scope.Accept(collector);

        foreach (var optionHint in optionHints)
        {
            var targets = _references.Where(reference => reference.IsNamedBy(optionHint.ObjectName)).ToList();
            if (targets.Count == 0)
            {
                _unresolvedOptionHintPreventsSeek |= optionHint.TableHints.Any(PreventsSeek);
                continue;
            }

            foreach (var target in targets)
            {
                target.Hints.AddRange(optionHint.TableHints);
            }
        }
    }

    public static TableHintMap Build(TSqlFragment scope, IReadOnlyList<TableHintsOptimizerHint> optionHints) => new(scope, optionHints);

    public static IReadOnlyList<TableHintsOptimizerHint> OptionHintsOf(IList<OptimizerHint> hints) =>
        [.. hints.OfType<TableHintsOptimizerHint>().Where(hint => hint.TableHints.Any(PreventsSeek))];

    public bool SeekReachable(CatalogTable table, string columnName, StringComparer identifierComparer)
    {
        if (_unresolvedOptionHintPreventsSeek)
        {
            return false;
        }

        var matches = _references.Where(reference => reference.Names(table, identifierComparer)).ToList();
        if (matches.Count == 0)
        {
            return !_references.Any(reference => reference.Hints.Any(PreventsSeek));
        }

        if (matches.Count > 1)
        {
            return !matches.Any(reference => reference.Hints.Any(PreventsSeek));
        }

        return SingleReferenceReachable(matches[0].Hints, table, columnName, identifierComparer);
    }

    private static bool SingleReferenceReachable(List<TableHint> hints, CatalogTable table, string columnName, StringComparer identifierComparer)
    {
        if (hints.Any(hint => hint.HintKind is TableHintKind.ForceScan or TableHintKind.NoExpand))
        {
            return false;
        }

        var references = hints.SelectMany(IndexReferences).Distinct().ToList();
        if (references.Count == 0)
        {
            return true;
        }

        return references is [var only]
            && ResolveForcedIndex(table, only, identifierComparer) is { } forced
            && !forced.IsFiltered && !forced.IsColumnstore && !forced.IsDisabled && !forced.IsJsonIndex
            && forced.KeyColumns.Count > 0
            && identifierComparer.Equals(forced.KeyColumns[0], columnName);
    }

    private readonly record struct IndexReference(string? Name, string? Number);

    private static IEnumerable<IndexReference> IndexReferences(TableHint hint) => hint switch
    {
        IndexTableHint index => index.IndexValues.Select(AsReference),
        ForceSeekTableHint { IndexValue: { } value } => [AsReference(value)],
        _ => [],
    };

    private static IndexReference AsReference(IdentifierOrValueExpression value) =>
        value.Identifier is { } identifier
            ? new IndexReference(identifier.Value, null)
            : new IndexReference(null, (value.ValueExpression as IntegerLiteral)?.Value);

    private static CatalogIndex? ResolveForcedIndex(CatalogTable table, IndexReference reference, StringComparer identifierComparer) =>
        reference switch
        {
            { Name: { } name } => table.Indexes.FirstOrDefault(index => index.Name is not null && identifierComparer.Equals(index.Name, name)),
            { Number: "1" } => table.Indexes.FirstOrDefault(index => index.IsClustered),
            _ => null,
        };

    private static bool PreventsSeek(TableHint hint) =>
        hint.HintKind is TableHintKind.ForceScan or TableHintKind.Index or TableHintKind.NoExpand
        || hint is ForceSeekTableHint { IndexValue: not null };

    private sealed class HintedReference(string? schema, string name, string? alias, List<TableHint> hints)
    {
        public List<TableHint> Hints { get; } = hints;

        public bool Names(CatalogTable table, StringComparer identifierComparer) =>
            identifierComparer.Equals(name, table.Name)
            && (schema is null || table.SchemaName is null || identifierComparer.Equals(schema, table.SchemaName));

        public bool IsNamedBy(SchemaObjectName objectName)
        {
            var target = objectName.BaseIdentifier?.Value;
            if (target is null)
            {
                return false;
            }

            if (objectName.SchemaIdentifier is null && alias is not null)
            {
                return string.Equals(alias, target, StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(name, target, StringComparison.OrdinalIgnoreCase)
                && (objectName.SchemaIdentifier is null || schema is null
                    || string.Equals(schema, objectName.SchemaIdentifier.Value, StringComparison.OrdinalIgnoreCase));
        }
    }

    private sealed class ReferenceCollector(List<HintedReference> references) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(NamedTableReference node)
        {
            if (node.SchemaObject.BaseIdentifier?.Value is { } name)
            {
                references.Add(new HintedReference(node.SchemaObject.SchemaIdentifier?.Value, name, node.Alias?.Value, [.. node.TableHints]));
            }

            base.ExplicitVisit(node);
        }
    }
}
