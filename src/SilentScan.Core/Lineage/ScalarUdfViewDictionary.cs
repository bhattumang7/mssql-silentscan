using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Lineage;

public sealed partial class ScalarUdfViewDictionary : IReadOnlyDictionary<string, ScalarUdfOrigin>
{
    private enum ExistsInput
    {
        None,
        Top,
        UnderFilter,
        Quantified,
    }

    private readonly Dictionary<string, ViewDefinition> _views;
    private readonly DatabaseCatalog? _catalog;
    private readonly Func<ScalarUdfInfo, bool> _isInlined;
    private readonly Dictionary<string, ScalarUdfOrigin> _whole;
    private readonly Dictionary<(string View, string Columns, ExistsInput Exists), ScalarUdfOrigin?> _summaries = [];
    private readonly Dictionary<string, IReadOnlyList<string>?> _columnNames;
    private readonly HashSet<(string View, string Columns, ExistsInput Exists)> _inProgress = [];
    private readonly Lock _gate = new();

    public static ScalarUdfViewDictionary Empty { get; } = new([], null, static _ => false);

    internal ScalarUdfViewDictionary(IReadOnlyList<ViewDefinition> views, DatabaseCatalog? catalog, Func<ScalarUdfInfo, bool> isInlined)
    {
        var comparer = catalog?.IdentifierComparer ?? StringComparer.OrdinalIgnoreCase;
        _views = new Dictionary<string, ViewDefinition>(comparer);
        foreach (var view in views)
        {
            _views[view.QualifiedName] = view;
        }

        _catalog = catalog;
        _isInlined = isInlined;
        _columnNames = new Dictionary<string, IReadOnlyList<string>?>(comparer);
        _whole = new Dictionary<string, ScalarUdfOrigin>(comparer);
        foreach (var view in _views.Values)
        {
            if (Summarize(view, needed: null) is { } origin)
            {
                _whole[view.QualifiedName] = origin;
            }
        }
    }

    public ScalarUdfOrigin this[string key] => _whole[key];

    public IEnumerable<string> Keys => _whole.Keys;

    public IEnumerable<ScalarUdfOrigin> Values => _whole.Values;

    public int Count => _whole.Count;

    public bool ContainsKey(string key) => _whole.ContainsKey(key);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out ScalarUdfOrigin value) => _whole.TryGetValue(key, out value);

    public IEnumerator<KeyValuePair<string, ScalarUdfOrigin>> GetEnumerator() => _whole.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal IReadOnlyDictionary<TableReference, ScalarUdfOrigin> EvaluatedReferences(TSqlFragment fragment)
    {
        var sink = new Dictionary<TableReference, ScalarUdfOrigin>();
        if (_catalog is not null && _whole.Count > 0)
        {
            lock (_gate)
            {
                fragment.Accept(new Walker(this, new Run(sink, string.Empty, InView: false), scope: null, ScalarUdfContext.SelectList));
            }
        }

        return sink;
    }

    private ScalarUdfOrigin? Summarize(ViewDefinition view, HashSet<int>? needed, ExistsInput exists = ExistsInput.None)
    {
        var key = (view.QualifiedName, needed is null ? "*" : string.Join(',', needed.Order()), exists);
        if (_summaries.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (!_inProgress.Add(key))
        {
            return null;
        }

        var run = new Run(Sink: null, view.SourcePath, InView: true);
        var ctes = CtesOf(view.SelectStatement.WithCtesAndXmlNamespaces, parent: null);
        var found = Evaluate(view.SelectStatement.QueryExpression, needed, new Scope(Parent: null, ctes), run, exists);

        _inProgress.Remove(key);
        _summaries[key] = found;
        return found;
    }

    private sealed record Run(Dictionary<TableReference, ScalarUdfOrigin>? Sink, string SourcePath, bool InView)
    {
        public ScalarUdfOrigin? Found { get; set; }

        public HashSet<CommonTableExpression> OpenCtes { get; } = [];
    }

    private sealed class Source(string? exposedName, IReadOnlyList<string>? columns, TableReference reference, StringComparer comparer)
    {
        public string? ExposedName { get; } = exposedName;

        public IReadOnlyList<string>? Columns { get; } = columns;

        public TableReference Reference { get; } = reference;

        public HashSet<string> Needed { get; } = new(comparer);

        public bool NeedsAll { get; set; }

        public CommonTableExpression? Cte { get; init; }

        public ExistsInput Exists { get; set; }

        public ViewDefinition? View { get; init; }

        public CatalogTable? Table { get; init; }

        public bool IsReferenced => NeedsAll || Needed.Count > 0;

        public HashSet<int>? NeededOrdinals()
        {
            if (NeedsAll || (Columns is null && Needed.Count > 0))
            {
                return null;
            }

            return Columns is null
                ? []
                : Enumerable.Range(0, Columns.Count).Where(i => Needed.Contains(Columns[i])).ToHashSet();
        }
    }

    private sealed record Scope(Scope? Parent, IReadOnlyDictionary<string, CommonTableExpression> Ctes)
    {
        public List<Source> Sources { get; } = [];

        public void Require(ColumnReferenceExpression column, StringComparer comparer)
        {
            var identifiers = column.MultiPartIdentifier?.Identifiers;
            if (identifiers is null || identifiers.Count == 0)
            {
                return;
            }

            var name = identifiers[^1].Value;
            var qualifier = identifiers.Count > 1 ? identifiers[^2].Value : null;
            for (var scope = this; scope is not null; scope = scope.Parent)
            {
                var matches = scope.Sources
                    .Where(s => qualifier is null
                        ? s.Columns is null || s.Columns.Contains(name, comparer)
                        : comparer.Equals(s.ExposedName, qualifier))
                    .ToList();
                foreach (var match in matches)
                {
                    match.Needed.Add(name);
                }

                if (matches.Count > 0)
                {
                    return;
                }
            }
        }
    }

    private StringComparer Comparer => _catalog?.IdentifierComparer ?? StringComparer.OrdinalIgnoreCase;

    private Dictionary<string, CommonTableExpression> CtesOf(
        WithCtesAndXmlNamespaces? with, IReadOnlyDictionary<string, CommonTableExpression>? parent)
    {
        var ctes = parent is null
            ? new Dictionary<string, CommonTableExpression>(Comparer)
            : new Dictionary<string, CommonTableExpression>(parent, Comparer);
        foreach (var cte in with?.CommonTableExpressions ?? [])
        {
            ctes[cte.ExpressionName.Value] = cte;
        }

        return ctes;
    }

    private IReadOnlyDictionary<string, CommonTableExpression> CtesInScope(Scope? scope) =>
        scope?.Ctes ?? CtesOf(with: null, parent: null);

    private ScalarUdfOrigin? Evaluate(
        QueryExpression query, HashSet<int>? needed, Scope outer, Run run, ExistsInput exists = ExistsInput.None)
    {
        var before = run.Found;
        run.Found = null;
        switch (query)
        {
            case QueryParenthesisExpression parenthesis:
                run.Found = Evaluate(parenthesis.QueryExpression, needed, outer, run, exists);
                break;

            case BinaryQueryExpression binary:
                var union = binary.BinaryQueryExpressionType == BinaryQueryExpressionType.Union;
                var unionAll = union && (binary.All || exists != ExistsInput.None);
                var inner = union && exists == ExistsInput.Top ? ExistsInput.Top : ExistsInput.None;
                var first = Evaluate(binary.FirstQueryExpression, unionAll ? needed : null, outer, run, inner);
                var second = Evaluate(binary.SecondQueryExpression, unionAll ? needed : null, outer, run, inner);
                run.Found = Worse(first, second);
                break;

            case QuerySpecification specification:
                EvaluateSpecification(specification, needed, outer, run, exists);
                break;
        }

        var found = run.Found;
        run.Found = Worse(before, found);
        return found;
    }

    private void EvaluateSpecification(QuerySpecification query, HashSet<int>? needed, Scope outer, Run run, ExistsInput exists)
    {
        if (exists == ExistsInput.Top && IsTopZero(query))
        {
            return;
        }

        var scope = new Scope(outer, outer.Ctes);
        var joins = new List<QualifiedJoin>();
        foreach (var reference in query.FromClause?.TableReferences ?? [])
        {
            AddSources(reference, scope, joins, run);
        }

        var quantifiedRemoves = exists == ExistsInput.Quantified && IsGroupingOnTop(query, run);
        var removedForExists = exists == ExistsInput.Top && !StopsExistsSimplification(query);
        var distinctRemoved = removedForExists || (quantifiedRemoves && query.UniqueRowFilter == UniqueRowFilter.Distinct);
        var groupingRemoved = removedForExists || (quantifiedRemoves && query.UniqueRowFilter != UniqueRowFilter.Distinct);
        PassExistsInput(query, scope, exists, run);

        var keyedByGrouping = query.GroupByClause is { } groupBy
            && groupBy.GroupingSpecifications.All(g => g is ExpressionGroupingSpecification)
            && CoversAKeyOfEverySource(
                scope, groupBy.GroupingSpecifications.OfType<ExpressionGroupingSpecification>().Select(g => g.Expression));
        var distinctNeedsAll = !distinctRemoved
            && query.UniqueRowFilter == UniqueRowFilter.Distinct
            && !CoversAKeyOfEverySource(scope, query.SelectElements.OfType<SelectScalarExpression>().Select(e => e.Expression));
        var orderRuns = query.OrderByClause is not null
            && !removedForExists
            && !(run.InView && IsTopHundredPercent(query.TopRowFilter));
        var orderNames = orderRuns
            ? query.OrderByClause!.OrderByElements
                .Select(e => e.Expression)
                .OfType<ColumnReferenceExpression>()
                .Where(c => c.MultiPartIdentifier?.Identifiers.Count == 1)
                .Select(c => c.MultiPartIdentifier.Identifiers[0].Value)
                .ToHashSet(Comparer)
            : [];

        var selectWalker = new Walker(this, run, scope, ScalarUdfContext.SelectList);
        var ordinal = 0;
        var ordinalsKnown = true;
        foreach (var element in query.SelectElements)
        {
            var all = needed is null || distinctNeedsAll || !ordinalsKnown;
            switch (element)
            {
                case SelectStarExpression star:
                    var qualifier = star.Qualifier?.Identifiers[^1].Value;
                    foreach (var source in scope.Sources.Where(s => qualifier is null || Comparer.Equals(s.ExposedName, qualifier)))
                    {
                        if (source.Columns is null)
                        {
                            source.NeedsAll |= all || needed!.Count > 0;
                            ordinalsKnown = false;
                            continue;
                        }

                        foreach (var column in source.Columns)
                        {
                            if (all || needed!.Contains(ordinal))
                            {
                                source.Needed.Add(column);
                            }

                            ordinal++;
                        }
                    }

                    break;

                case SelectScalarExpression scalar:
                    var name = OutputName(scalar);
                    if (all || needed!.Contains(ordinal) || (name is not null && orderNames.Contains(name)))
                    {
                        scalar.Expression.Accept(selectWalker);
                    }

                    ordinal++;
                    break;

                default:
                    element.Accept(selectWalker);
                    ordinal++;
                    break;
            }
        }

        query.TopRowFilter?.Accept(selectWalker);
        query.WhereClause?.Accept(new Walker(this, run, scope, ScalarUdfContext.Where));
        query.HavingClause?.Accept(new Walker(this, run, scope, ScalarUdfContext.Having));
        query.WindowClause?.Accept(selectWalker);
        if (query.GroupByClause is { } grouping && !groupingRemoved)
        {
            var groupWalker = new Walker(this, run, scope, ScalarUdfContext.GroupBy);
            foreach (var specification in grouping.GroupingSpecifications)
            {
                if (!keyedByGrouping || specification is ExpressionGroupingSpecification { Expression: ColumnReferenceExpression })
                {
                    specification.Accept(groupWalker);
                }
            }
        }

        if (orderRuns)
        {
            query.OrderByClause!.Accept(new Walker(this, run, scope, ScalarUdfContext.OrderBy));
        }

        var joinWalker = new Walker(this, run, scope, ScalarUdfContext.JoinOn);
        var removed = new HashSet<TableReference>();
        var unioned = exists == ExistsInput.Top ? UnionedFullJoins(query) : [];
        foreach (var source in scope.Sources.Where(s => unioned.Exists(u => u.Sides.Contains(s.Reference))))
        {
            source.Exists = ExistsInput.Top;
        }

        foreach (var join in joins.Where(j => !unioned.Exists(u => ReferenceEquals(u.Join, j))))
        {
            if (RemovableInnerSide(join, scope) is { } inner)
            {
                removed.Add(inner.Reference);
                continue;
            }

            join.SearchCondition.Accept(joinWalker);
        }

        for (var i = scope.Sources.Count - 1; i >= 0; i--)
        {
            if (!removed.Contains(scope.Sources[i].Reference))
            {
                EvaluateSource(scope.Sources[i], scope, run);
            }
        }
    }

    private static bool IsTopZero(QuerySpecification query) =>
        query.TopRowFilter is { } top && IntegerLiteral(top.Expression) == 0;

    private static List<(QualifiedJoin Join, TableReference[] Sides)> UnionedFullJoins(QuerySpecification query)
    {
        var found = new List<(QualifiedJoin, TableReference[])>();
        if (query.WhereClause is null
            && !StopsExistsSimplification(query)
            && query.FromClause?.TableReferences is [var only])
        {
            Collect(only);
        }

        return found;

        void Collect(TableReference reference)
        {
            switch (reference)
            {
                case JoinParenthesisTableReference parenthesis:
                    Collect(parenthesis.Join);
                    break;

                case QualifiedJoin { QualifiedJoinType: QualifiedJoinType.FullOuter } join:
                    found.Add((join, [join.FirstTableReference, join.SecondTableReference]));
                    Collect(join.FirstTableReference);
                    Collect(join.SecondTableReference);
                    break;
            }
        }
    }

    private static bool IsGroupingOnTop(QuerySpecification query, Run run)
    {
        if (query.HavingClause is not null || query.OffsetClause is not null || HasTop(query, run))
        {
            return false;
        }

        return query.UniqueRowFilter == UniqueRowFilter.Distinct
            || (query.GroupByClause is not null && !HasAggregate(query) && SelectsOnlyColumns(query));
    }

    private static bool HasTop(QuerySpecification query, Run run) =>
        query.TopRowFilter is not null && !(run.InView && IsTopHundredPercent(query.TopRowFilter));

    private static bool SelectsOnlyColumns(QuerySpecification query) =>
        query.SelectElements.All(e => e is SelectStarExpression or SelectScalarExpression { Expression: ColumnReferenceExpression });

    private static ExistsInput QuantifiedInput(QuerySpecification query, Run run)
    {
        if (IsGroupingOnTop(query, run))
        {
            return ExistsInput.UnderFilter;
        }

        if (HasTop(query, run)
            || query.HavingClause is not null
            || query.OffsetClause is not null
            || query.GroupByClause is not null
            || HasAggregate(query))
        {
            return ExistsInput.None;
        }

        return query.WhereClause is null && SelectsOnlyColumns(query) ? ExistsInput.Quantified : ExistsInput.UnderFilter;
    }

    private static void PassExistsInput(QuerySpecification query, Scope scope, ExistsInput exists, Run run)
    {
        if (exists == ExistsInput.None
            || scope.Sources.Count != 1
            || query.FromClause.TableReferences[0] is JoinTableReference or JoinParenthesisTableReference)
        {
            return;
        }

        if (exists == ExistsInput.Quantified)
        {
            scope.Sources[0].Exists = QuantifiedInput(query, run);
            return;
        }

        if ((exists == ExistsInput.UnderFilter && query.TopRowFilter is not null)
            || StopsExistsSimplification(query)
            || (query.GroupByClause is null && HasAggregate(query)))
        {
            return;
        }

        var filtered = query.WhereClause is not null;
        var deduplicates = query.GroupByClause is not null || query.UniqueRowFilter == UniqueRowFilter.Distinct;
        scope.Sources[0].Exists = exists == ExistsInput.Top
            ? filtered ? ExistsInput.UnderFilter : ExistsInput.Top
            : filtered || deduplicates ? ExistsInput.None : ExistsInput.UnderFilter;
    }

    private static bool StopsExistsSimplification(QuerySpecification query) =>
        query.HavingClause is not null
        || (query.OffsetClause is { } offset && IntegerLiteral(offset.OffsetExpression) != 0)
        || query.TopRowFilter is { WithTies: true }
        || (query.TopRowFilter is { } top && Unparenthesized(top.Expression) is not Literal);

    private static ScalarExpression Unparenthesized(ScalarExpression expression)
    {
        while (expression is ParenthesisExpression parenthesis)
        {
            expression = parenthesis.Expression;
        }

        return expression;
    }

    private static bool HasAggregate(QuerySpecification query)
    {
        var finder = new AggregateFinder();
        foreach (var element in query.SelectElements)
        {
            element.Accept(finder);
        }

        query.HavingClause?.Accept(finder);
        return finder.Found;
    }

    private void EvaluateSource(Source source, Scope scope, Run run)
    {
        if (source.View is { } view)
        {
            if (Summarize(view, source.NeededOrdinals(), source.Exists) is not { } origin)
            {
                return;
            }

            if (run.Sink is { } sink)
            {
                sink[source.Reference] = sink.TryGetValue(source.Reference, out var existing) ? Worse(existing, origin)! : origin;
            }

            run.Found = Worse(run.Found, origin with { Depth = origin.Depth + 1 });
        }
        else if (source.Cte is { } cte)
        {
            if (run.OpenCtes.Add(cte))
            {
                var recursive = TvfReferenceWalker.CollectFromClauses(cte.QueryExpression, Comparer).NamedRefs
                    .Exists(n => Comparer.Equals(n.SchemaObject.BaseIdentifier.Value, cte.ExpressionName.Value));
                Evaluate(cte.QueryExpression, recursive ? null : source.NeededOrdinals(), new Scope(scope.Parent, scope.Ctes), run, source.Exists);
                run.OpenCtes.Remove(cte);
            }
        }
        else if (source.Reference is QueryDerivedTable derived)
        {
            Evaluate(derived.QueryExpression, source.NeededOrdinals(), scope, run, source.Exists);
        }
    }

    private void AddSources(TableReference reference, Scope scope, List<QualifiedJoin> joins, Run run)
    {
        switch (reference)
        {
            case QualifiedJoin join:
                joins.Add(join);
                AddSources(join.FirstTableReference, scope, joins, run);
                AddSources(join.SecondTableReference, scope, joins, run);
                break;

            case JoinTableReference join:
                AddSources(join.FirstTableReference, scope, joins, run);
                AddSources(join.SecondTableReference, scope, joins, run);
                break;

            case JoinParenthesisTableReference parenthesis:
                AddSources(parenthesis.Join, scope, joins, run);
                break;

            case NamedTableReference named:
                scope.Sources.Add(NamedSource(named, scope));
                break;

            case SchemaObjectFunctionTableReference function:
                var walker = new Walker(this, run, scope, ScalarUdfContext.SelectList);
                foreach (var parameter in function.Parameters)
                {
                    parameter.Accept(walker);
                }

                var functionName = _catalog!.ResolveSynonymName(SchemaObjectNameHelper.Qualify(function.SchemaObject));
                var inlineFunction = _views.GetValueOrDefault(functionName);
                scope.Sources.Add(new Source(
                    function.Alias?.Value ?? function.SchemaObject.BaseIdentifier.Value,
                    inlineFunction is null ? null : ColumnNamesOf(inlineFunction),
                    function,
                    Comparer)
                { View = inlineFunction });
                break;

            case QueryDerivedTable derived:
                IReadOnlyList<string>? derivedColumns = derived.Columns.Count > 0
                    ? derived.Columns.Select(c => c.Value).ToList()
                    : ColumnNamesOf(derived.QueryExpression, scope.Ctes);
                scope.Sources.Add(new Source(derived.Alias?.Value, derivedColumns, derived, Comparer));
                break;

            default:
                reference.AcceptChildren(new Walker(this, run, scope, ScalarUdfContext.SelectList));
                break;
        }
    }

    private Source NamedSource(NamedTableReference named, Scope scope)
    {
        var exposed = named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value;
        if (named.SchemaObject.Identifiers.Count == 1 && scope.Ctes.TryGetValue(named.SchemaObject.BaseIdentifier.Value, out var cte))
        {
            IReadOnlyList<string>? cteColumns = cte.Columns.Count > 0
                ? cte.Columns.Select(c => c.Value).ToList()
                : ColumnNamesOf(cte.QueryExpression, scope.Ctes);
            return new Source(exposed, cteColumns, named, Comparer) { Cte = cte };
        }

        var qualifiedName = _catalog!.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject));
        if (_views.TryGetValue(qualifiedName, out var view))
        {
            return new Source(exposed, ColumnNamesOf(view), named, Comparer) { View = view };
        }

        var table = _catalog.Find(qualifiedName);
        return new Source(exposed, table?.Columns.Select(c => c.Name).ToList(), named, Comparer) { Table = table };
    }

    private IReadOnlyList<string>? ColumnNamesOf(ViewDefinition view)
    {
        if (view.ExplicitColumnNames is { Count: > 0 } explicitNames)
        {
            return explicitNames;
        }

        if (_columnNames.TryGetValue(view.QualifiedName, out var cached))
        {
            return cached;
        }

        _columnNames[view.QualifiedName] = null;
        var names = ColumnNamesOf(view.SelectStatement.QueryExpression, CtesOf(view.SelectStatement.WithCtesAndXmlNamespaces, parent: null));
        _columnNames[view.QualifiedName] = names;
        return names;
    }

    private IReadOnlyList<string>? ColumnNamesOf(QueryExpression query, IReadOnlyDictionary<string, CommonTableExpression> ctes)
    {
        switch (query)
        {
            case QueryParenthesisExpression parenthesis:
                return ColumnNamesOf(parenthesis.QueryExpression, ctes);

            case BinaryQueryExpression binary:
                return ColumnNamesOf(binary.FirstQueryExpression, ctes);
        }

        if (query is not QuerySpecification specification)
        {
            return null;
        }

        var names = new List<string>();
        foreach (var element in specification.SelectElements)
        {
            if (element is SelectScalarExpression scalar)
            {
                names.Add(OutputName(scalar) ?? string.Empty);
                continue;
            }

            if (element is not SelectStarExpression star)
            {
                return null;
            }

            var scope = new Scope(Parent: null, ctes);
            foreach (var reference in specification.FromClause?.TableReferences ?? [])
            {
                AddSources(reference, scope, [], new Run(Sink: null, string.Empty, InView: true));
            }

            var qualifier = star.Qualifier?.Identifiers[^1].Value;
            foreach (var source in scope.Sources.Where(s => qualifier is null || Comparer.Equals(s.ExposedName, qualifier)))
            {
                if (source.Columns is null)
                {
                    return null;
                }

                names.AddRange(source.Columns);
            }
        }

        return names;
    }

    private static string? OutputName(SelectScalarExpression scalar) =>
        scalar.ColumnName?.Value
        ?? (scalar.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers[^1].Value;

    private static bool IsTopHundredPercent(TopRowFilter? top)
    {
        if (top is not { Percent: true })
        {
            return false;
        }

        return Unparenthesized(top.Expression) is Literal { Value: "100" };
    }

    private bool CoversAKeyOfEverySource(Scope scope, IEnumerable<ScalarExpression> expressions)
    {
        var columns = expressions.OfType<ColumnReferenceExpression>()
            .Select(c => c.MultiPartIdentifier?.Identifiers)
            .Where(i => i is { Count: > 0 })
            .Select(i => (Name: i![^1].Value, Qualifier: i.Count > 1 ? i[^2].Value : null))
            .ToList();

        return scope.Sources.Count > 0 && scope.Sources.All(source => HasUniqueKeyWithin(
            source, columns.Where(c => c.Qualifier is null || Comparer.Equals(c.Qualifier, source.ExposedName)).Select(c => c.Name)));
    }

    private bool HasUniqueKeyWithin(Source source, IEnumerable<string> columns)
    {
        var available = columns.ToHashSet(Comparer);
        return source.Table?.Indexes.Any(index =>
            index is { IsUnique: true, IsFiltered: false, IsDisabled: false }
            && index.KeyColumns.Count > 0
            && index.KeyColumns.All(available.Contains)) == true;
    }

    private Source? RemovableInnerSide(QualifiedJoin join, Scope scope)
    {
        var innerReference = join.QualifiedJoinType switch
        {
            QualifiedJoinType.LeftOuter => join.SecondTableReference,
            QualifiedJoinType.RightOuter => join.FirstTableReference,
            _ => null,
        };
        var inner = scope.Sources.Find(s => ReferenceEquals(s.Reference, innerReference));
        if (inner is null || inner.IsReferenced)
        {
            return null;
        }

        var joined = Conjuncts(join.SearchCondition)
            .OfType<BooleanComparisonExpression>()
            .Where(c => c.ComparisonType == BooleanComparisonType.Equals)
            .SelectMany(c => new[] { c.FirstExpression, c.SecondExpression })
            .OfType<ColumnReferenceExpression>()
            .Where(c => c.MultiPartIdentifier?.Identifiers.Count > 1
                && Comparer.Equals(c.MultiPartIdentifier.Identifiers[^2].Value, inner.ExposedName))
            .Select(c => c.MultiPartIdentifier.Identifiers[^1].Value);

        return HasUniqueKeyWithin(inner, joined) ? inner : null;
    }

    private static IEnumerable<BooleanExpression> Conjuncts(BooleanExpression condition) => condition switch
    {
        BooleanParenthesisExpression parenthesis => Conjuncts(parenthesis.Expression),
        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and =>
            Conjuncts(and.FirstExpression).Concat(Conjuncts(and.SecondExpression)),
        _ => [condition],
    };

    private static ScalarUdfOrigin? Worse(ScalarUdfOrigin? first, ScalarUdfOrigin? second)
    {
        if (first is null)
        {
            return second;
        }

        if (second is null)
        {
            return first;
        }

        if (first.IsInlined != second.IsInlined)
        {
            return first.IsInlined ? second : first;
        }

        return second.OriginContext.IsPredicate() && !first.OriginContext.IsPredicate() ? second : first;
    }

    private sealed class Walker(ScalarUdfViewDictionary map, Run run, Scope? scope, ScalarUdfContext context) : TSqlFragmentVisitor
    {
        private Scope Current => scope ?? new Scope(Parent: null, map.CtesOf(with: null, parent: null));

        public override void ExplicitVisit(ColumnReferenceExpression node) => scope?.Require(node, map.Comparer);

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.CallTarget is MultiPartIdentifierCallTarget)
            {
                var name = map._catalog!.ResolveSynonymName(SchemaObjectNameHelper.QualifyFunctionCall(node));
                if (map._catalog.TryGetScalarUdfInfo(name, out var info) && info is not null)
                {
                    run.Found = Worse(
                        run.Found,
                        new ScalarUdfOrigin(name, info.Kind, context, run.SourcePath, node.StartLine, Depth: 1, IsInlined: map._isInlined(info)));
                }
            }

            node.AcceptChildren(this);
        }

        public override void ExplicitVisit(QuerySpecification node) => map.Evaluate(node, needed: null, Current, run);

        public override void ExplicitVisit(BinaryQueryExpression node) => map.Evaluate(node, needed: null, Current, run);

        public override void ExplicitVisit(QueryParenthesisExpression node) => map.Evaluate(node, needed: null, Current, run);

        public override void ExplicitVisit(ExistsPredicate node)
        {
            var query = node.Subquery.QueryExpression;
            if (map.MinimumRows(query, map.CtesInScope(scope), []) >= 1)
            {
                return;
            }

            map.Evaluate(query, [], Current, run, ExistsInput.Top);
        }

        public override void ExplicitVisit(InPredicate node)
        {
            node.Expression.Accept(this);
            foreach (var value in node.Values)
            {
                value.Accept(this);
            }

            if (node.Subquery is { } subquery)
            {
                map.Evaluate(subquery.QueryExpression, needed: null, Current, run, ExistsInput.Quantified);
            }
        }

        public override void ExplicitVisit(SubqueryComparisonPredicate node)
        {
            node.Expression.Accept(this);
            map.Evaluate(node.Subquery.QueryExpression, needed: null, Current, run, ExistsInput.Quantified);
        }

        public override void ExplicitVisit(SelectStatement node)
        {
            var inner = new Scope(scope, map.CtesOf(node.WithCtesAndXmlNamespaces, scope?.Ctes));
            map.Evaluate(node.QueryExpression, needed: null, inner, run);
        }

        public override void ExplicitVisit(InsertStatement node)
        {
            var inner = new Scope(scope, map.CtesOf(node.WithCtesAndXmlNamespaces, scope?.Ctes));
            node.InsertSpecification.Accept(new Walker(map, run, inner, context));
        }

        public override void ExplicitVisit(UpdateStatement node)
        {
            var specification = node.UpdateSpecification;
            var (walker, dml) = DataChange(node.WithCtesAndXmlNamespaces, specification.FromClause?.TableReferences);
            foreach (var clause in specification.SetClauses)
            {
                if (clause is AssignmentSetClause assignment)
                {
                    assignment.NewValue.Accept(walker);
                }
                else
                {
                    clause.Accept(walker);
                }
            }

            specification.WhereClause?.Accept(walker);
            specification.TopRowFilter?.Accept(walker);
            specification.OutputClause?.Accept(walker);
            specification.OutputIntoClause?.Accept(walker);
            Finish(dml, specification.FromClause?.TableReferences);
        }

        public override void ExplicitVisit(DeleteStatement node)
        {
            var specification = node.DeleteSpecification;
            var (walker, dml) = DataChange(node.WithCtesAndXmlNamespaces, specification.FromClause?.TableReferences);
            specification.WhereClause?.Accept(walker);
            specification.TopRowFilter?.Accept(walker);
            specification.OutputClause?.Accept(walker);
            specification.OutputIntoClause?.Accept(walker);
            Finish(dml, specification.FromClause?.TableReferences);
        }

        public override void ExplicitVisit(MergeStatement node)
        {
            var specification = node.MergeSpecification;
            TableReference[] sources = [specification.TableReference];
            var (walker, dml) = DataChange(node.WithCtesAndXmlNamespaces, sources);
            specification.SearchCondition?.Accept(walker);
            foreach (var clause in specification.ActionClauses)
            {
                clause.Accept(walker);
            }

            specification.OutputClause?.Accept(walker);
            specification.OutputIntoClause?.Accept(walker);
            Finish(dml, sources);
        }

        private (Walker Walker, Scope Scope) DataChange(WithCtesAndXmlNamespaces? with, IEnumerable<TableReference>? references)
        {
            var dml = new Scope(scope, map.CtesOf(with, scope?.Ctes));
            foreach (var reference in references ?? [])
            {
                map.AddSources(reference, dml, [], run);
            }

            return (new Walker(map, run, dml, ScalarUdfContext.Where), dml);
        }

        private void Finish(Scope dml, IEnumerable<TableReference>? references)
        {
            var joinWalker = new Walker(map, run, dml, ScalarUdfContext.JoinOn);
            foreach (var reference in references ?? [])
            {
                reference.Accept(new JoinConditionVisitor(joinWalker));
            }

            for (var i = dml.Sources.Count - 1; i >= 0; i--)
            {
                map.EvaluateSource(dml.Sources[i], dml, run);
            }
        }
    }

    private sealed class AggregateFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.CallTarget is null && node.OverClause is null && AggregateFunctions.Names.Contains(node.FunctionName.Value))
            {
                Found = true;
            }

            node.AcceptChildren(this);
        }

        public override void ExplicitVisit(ScalarSubquery node)
        {
        }
    }

    private sealed class JoinConditionVisitor(Walker walker) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(QualifiedJoin node)
        {
            node.SearchCondition.Accept(walker);
            node.FirstTableReference.Accept(this);
            node.SecondTableReference.Accept(this);
        }

        public override void ExplicitVisit(QueryDerivedTable node)
        {
        }
    }
}
