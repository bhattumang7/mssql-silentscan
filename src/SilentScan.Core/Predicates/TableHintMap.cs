using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;

namespace SilentScan.Core.Predicates;

internal sealed record IndexReach(IReadOnlyList<CatalogIndex> Indexes, bool Restricted, bool ForcesSeek);

internal sealed class TableHintMap
{
    private readonly List<HintedReference> _references = [];

    private readonly bool _unresolvedOptionHintPreventsSeek;

    private TableHintMap(IEnumerable<NamedTableReference> references, IReadOnlyList<TableHintsOptimizerHint> optionHints)
    {
        foreach (var reference in references.Where(reference => reference.SchemaObject.BaseIdentifier?.Value is not null))
        {
            _references.Add(new HintedReference(reference.SchemaObject.SchemaIdentifier?.Value, reference.SchemaObject.BaseIdentifier.Value, reference.Alias?.Value, [.. reference.TableHints]));
        }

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

    public static TableHintMap Build(TSqlFragment scope, IReadOnlyList<TableHintsOptimizerHint> optionHints)
    {
        var collector = new ReferenceCollector();
        scope.Accept(collector);
        return new TableHintMap(collector.References, optionHints);
    }

    public static TableHintMap Of(IEnumerable<NamedTableReference> references, IReadOnlyList<TableHintsOptimizerHint> optionHints) => new(references, optionHints);

    public static IReadOnlyList<TableHintsOptimizerHint> OptionHintsOf(IList<OptimizerHint> hints) =>
        [.. hints.OfType<TableHintsOptimizerHint>().Where(hint => hint.TableHints.Any(PreventsSeek))];

    public IndexReach Reach(CatalogTable table, StringComparer identifierComparer)
    {
        var matches = _references.Where(reference => reference.Names(table, identifierComparer)).ToList();
        var forcesSeek = matches.Any(reference => reference.Hints.Any(IsForceSeek));
        if (_unresolvedOptionHintPreventsSeek)
        {
            return new IndexReach([], Restricted: true, forcesSeek);
        }

        if (matches.Count == 0)
        {
            return Unrestricted(table, !_references.Any(reference => reference.Hints.Any(PreventsSeek)), forcesSeek);
        }

        if (matches.Count > 1)
        {
            return Unrestricted(table, !matches.Any(reference => reference.Hints.Any(hint => PreventsSeekOn(table, hint))), forcesSeek);
        }

        return SingleReferenceReach(matches[0].Hints, table, identifierComparer, forcesSeek);
    }

    public bool SeekReachable(CatalogTable table, string columnName, StringComparer identifierComparer)
    {
        var reach = Reach(table, identifierComparer);
        return !reach.Restricted
            || (reach.Indexes.Count > 0 && reach.Indexes.All(index => SeekPrefixWalker.Seeks(index, columnName, identifierComparer)));
    }

    private static IndexReach Unrestricted(CatalogTable table, bool reachable, bool forcesSeek) =>
        reachable ? new IndexReach(table.Indexes, Restricted: false, forcesSeek) : new IndexReach([], Restricted: true, forcesSeek);

    private static IndexReach SingleReferenceReach(List<TableHint> hints, CatalogTable table, StringComparer identifierComparer, bool forcesSeek)
    {
        if (hints.Any(hint => hint.HintKind == TableHintKind.ForceScan
            || (hint.HintKind == TableHintKind.NoExpand && table.Kind != CatalogTableKind.IndexedView)))
        {
            return new IndexReach([], Restricted: true, forcesSeek);
        }

        var references = hints.SelectMany(IndexReferences).Distinct().ToList();
        if (references.Count == 0)
        {
            return new IndexReach(table.Indexes, Restricted: false, forcesSeek);
        }

        var forced = references.Select(reference => ResolveForcedIndex(table, reference, identifierComparer)).ToList();
        return forced.Exists(index => index is null || !SeekPrefixWalker.IsSeekStructure(index))
            ? new IndexReach([], Restricted: true, forcesSeek)
            : new IndexReach([.. forced.OfType<CatalogIndex>().Distinct()], Restricted: true, forcesSeek);
    }

    private static bool IsForceSeek(TableHint hint) => hint.HintKind == TableHintKind.ForceSeek;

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

    private static bool PreventsSeekOn(CatalogTable table, TableHint hint) =>
        PreventsSeek(hint) && (hint.HintKind != TableHintKind.NoExpand || table.Kind != CatalogTableKind.IndexedView);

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

    private sealed class ReferenceCollector : TSqlFragmentVisitor
    {
        public List<NamedTableReference> References { get; } = [];

        public override void ExplicitVisit(NamedTableReference node)
        {
            References.Add(node);
            base.ExplicitVisit(node);
        }
    }
}
