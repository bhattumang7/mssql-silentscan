using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class WindowPartitionVariableScanner
{
    private const int FirstCompatibilityLevelThatPushesVariables = 160;

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<WindowPartitionVariableFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    private static readonly SqlTypeCategory[] IntegersByWidth = [SqlTypeCategory.TinyInt, SqlTypeCategory.SmallInt, SqlTypeCategory.Int, SqlTypeCategory.BigInt];

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<WindowPartitionVariableFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private sealed record StatementContext(SelectStatement Statement, IList<OptimizerHint> Hints, IReadOnlyDictionary<string, WindowedQuery> Ctes, TableHintMap TableHints);

    private sealed record WindowedQuery(QuerySpecification Query, IList<Identifier> Columns)
    {
        public string? OutputNameOf(int index)
        {
            if (Columns.Count > 0)
            {
                return index < Columns.Count ? Columns[index].Value : null;
            }

            var element = Query.SelectElements[index] as SelectScalarExpression;
            return element?.ColumnName?.Value
                ?? (element?.Expression as ColumnReferenceExpression)?.MultiPartIdentifier.Identifiers[^1].Value;
        }
    }

    private sealed record Pushdown(string OuterColumn, VariableReference Variable, string? Qualifier);

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : VariableTrackingModuleRule(catalog), IModuleRule
    {
        private readonly Stack<StatementContext> _statements = new();

        public List<WindowPartitionVariableFinding> Findings { get; } = [];

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker) =>
            _statements.Push(new StatementContext(node, node.OptimizerHints, CtesOf(node), TableHintMap.Build(node, [])));

        public void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker) => _statements.Pop();

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_statements.Count == 0 || SoleSource(node.FromClause) is not { } source || SourceQuery(source) is not { } windowed)
            {
                return;
            }

            var pushdowns = PredicateTreeWalker.FlattenAnd(node.WhereClause?.SearchCondition)
                .Select(PushdownOf)
                .OfType<Pushdown>()
                .Where(pushdown => pushdown.Qualifier is null || Catalog.IdentifierComparer.Equals(pushdown.Qualifier, AliasOf(source)))
                .Where(pushdown => !IsAlsoBoundByLiterals(node.WhereClause?.SearchCondition, pushdown.OuterColumn))
                .ToList();
            if (pushdowns.Count == 0)
            {
                return;
            }

            var ctx = _statements.Peek();
            var model = (_environment ??= OptimizerEnvironment.From(Catalog)).ForStatement(ctx.Statement, ctx.Hints, walker.CurrentProcScope);
            if (model.OptimizerLevel is { } level
                && model.GatedAtLeast(FirstCompatibilityLevelThatPushesVariables) == Knowledge.No
                && !PreventsReading(model.EffectiveHints))
            {
                InspectWindowedSource(node, windowed, pushdowns, level, walker);
            }
        }

        private static TableReference? SoleSource(FromClause? from) =>
            from is { TableReferences: [var only] } ? WithoutConstantRows(only) : null;

        private static TableReference WithoutConstantRows(TableReference reference) => reference switch
        {
            UnqualifiedJoin { UnqualifiedJoinType: UnqualifiedJoinType.CrossJoin } join when IsConstantRow(join.SecondTableReference) => WithoutConstantRows(join.FirstTableReference),
            UnqualifiedJoin { UnqualifiedJoinType: UnqualifiedJoinType.CrossJoin } join when IsConstantRow(join.FirstTableReference) => WithoutConstantRows(join.SecondTableReference),
            _ => reference,
        };

        private static bool IsConstantRow(TableReference reference) =>
            reference is QueryDerivedTable { QueryExpression: QuerySpecification { FromClause: null, WhereClause: null, TopRowFilter: null, GroupByClause: null, HavingClause: null } row }
            && row.SelectElements.All(element => element is SelectScalarExpression { Expression: Literal });

        private static string? AliasOf(TableReference source) => source switch
        {
            QueryDerivedTable derived => derived.Alias?.Value,
            NamedTableReference named => named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value,
            _ => null,
        };

        private static Dictionary<string, WindowedQuery> CtesOf(SelectStatement node) =>
            (node.WithCtesAndXmlNamespaces?.CommonTableExpressions ?? [])
                .Where(cte => cte.QueryExpression is QuerySpecification)
                .ToDictionary(cte => cte.ExpressionName.Value, cte => new WindowedQuery((QuerySpecification)cte.QueryExpression, cte.Columns), StringComparer.OrdinalIgnoreCase);

        private WindowedQuery? SourceQuery(TableReference source) => source switch
        {
            QueryDerivedTable { QueryExpression: QuerySpecification inner } derived => new WindowedQuery(inner, derived.Columns),
            NamedTableReference { SchemaObject: { SchemaIdentifier: null, BaseIdentifier.Value: var name }, TableHints.Count: 0 } when _statements.Peek().Ctes.TryGetValue(name, out var cte) => cte,
            _ => null,
        };

        private OptimizerEnvironment? _environment;

        private static bool PreventsReading(IList<OptimizerHint> hints) =>
            hints.Any(h => h.HintKind is OptimizerHintKind.Recompile || h is TableHintsOptimizerHint);

        private bool IsAlsoBoundByLiterals(BooleanExpression? condition, string column) =>
            PredicateTreeWalker.FlattenAnd(condition).Any(conjunct => conjunct switch
            {
                BooleanComparisonExpression comparison =>
                    (IsColumnNamed(comparison.FirstExpression, column) && comparison.SecondExpression is Literal)
                    || (IsColumnNamed(comparison.SecondExpression, column) && comparison.FirstExpression is Literal),
                BooleanTernaryExpression { FirstExpression: var tested, SecondExpression: Literal, ThirdExpression: Literal } => IsColumnNamed(tested, column),
                InPredicate { Subquery: null, NotDefined: false } list => IsColumnNamed(list.Expression, column) && list.Values.All(value => value is Literal),
                _ => false,
            });

        private bool IsColumnNamed(ScalarExpression expression, string column) =>
            expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., var last] }
            && Catalog.IdentifierComparer.Equals(last.Value, column);

        private static Pushdown? PushdownOf(BooleanExpression conjunct)
        {
            if (conjunct is not BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } comparison)
            {
                return null;
            }

            return (comparison.FirstExpression, comparison.SecondExpression) switch
            {
                (ColumnReferenceExpression { ColumnType: ColumnType.Regular } column, VariableReference variable) => PushdownOn(column, variable),
                (VariableReference variable, ColumnReferenceExpression { ColumnType: ColumnType.Regular } column) => PushdownOn(column, variable),
                _ => null,
            };
        }

        private static Pushdown PushdownOn(ColumnReferenceExpression column, VariableReference variable)
        {
            var identifiers = column.MultiPartIdentifier.Identifiers;
            return new Pushdown(identifiers[^1].Value, variable, identifiers.Count > 1 ? identifiers[^2].Value : null);
        }

        private void InspectWindowedSource(QuerySpecification outer, WindowedQuery windowed, IReadOnlyList<Pushdown> pushdowns, int level, ModuleWalker walker)
        {
            var inner = windowed.Query;
            if (!IsPlainSingleTableSelect(inner) || LiveWindowsOf(outer, windowed) is not { Count: > 0 } windows || TableOf(inner, walker) is not { } table)
            {
                return;
            }

            foreach (var pushdown in pushdowns)
            {
                if (BaseColumnOf(windowed, pushdown.OuterColumn) is { } baseColumn
                    && windows.All(w => PartitionsBy(w, baseColumn))
                    && _statements.Peek().TableHints.Reach(table, Catalog.IdentifierComparer) is { Restricted: false, ForcesSeek: false }
                    && IndexLedBy(table, baseColumn) is { } index
                    && TypesAgree(table, baseColumn, pushdown.Variable))
                {
                    Findings.Add(new WindowPartitionVariableFinding(
                        table.QualifiedName, baseColumn, index.Name ?? baseColumn, pushdown.Variable.Name, level, sourcePath, pushdown.Variable.StartLine, pushdown.Variable.StartColumn));
                }
            }
        }

        private static bool IsPlainSingleTableSelect(QuerySpecification inner) =>
            SoleSource(inner.FromClause) is NamedTableReference
            && inner is { TopRowFilter: null, GroupByClause: null, HavingClause: null, WindowClause: null }
            && inner.UniqueRowFilter == UniqueRowFilter.NotSpecified;

        private List<OverClause> LiveWindowsOf(QuerySpecification outer, WindowedQuery windowed)
        {
            var references = new OuterReferences(Catalog.IdentifierComparer);
            foreach (var element in outer.SelectElements)
            {
                element.Accept(references);
            }

            outer.WhereClause?.Accept(references);
            outer.OrderByClause?.Accept(references);
            var windows = new List<OverClause>();
            for (var index = 0; index < windowed.Query.SelectElements.Count; index++)
            {
                if (windowed.Query.SelectElements[index] is not SelectScalarExpression element)
                {
                    continue;
                }

                var collector = new WindowCollector();
                element.Expression.Accept(collector);
                if (collector.Windows.Count > 0 && (references.HasStar || (windowed.OutputNameOf(index) is { } name && references.Names.Contains(name))))
                {
                    windows.AddRange(collector.Windows);
                }
            }

            return windows;
        }

        private CatalogTable? TableOf(QuerySpecification inner, ModuleWalker walker)
        {
            var (_, ordered) = FromScopeResolver.Resolve(inner.FromClause, Catalog, EmptyResolvedViews, sourcePath, ledger: null, walker.CurrentCteRelations(), procScope: null);
            return ordered.Where(entry => entry.Relation.QualifiedName is not null).ToList() is [{ IsViewLayer: false, Relation.QualifiedName: { } name }]
                && Catalog.Find(name, walker.CurrentProcScope) is { Kind: CatalogTableKind.Table, IsMemoryOptimized: false } table
                    ? table
                    : null;
        }

        private string? BaseColumnOf(WindowedQuery windowed, string outputName)
        {
            var matches = Enumerable.Range(0, windowed.Query.SelectElements.Count)
                .Where(index => Catalog.IdentifierComparer.Equals(windowed.OutputNameOf(index), outputName))
                .Select(index => windowed.Query.SelectElements[index])
                .ToList();
            return matches is [SelectScalarExpression { Expression: ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null } column }]
                ? column.MultiPartIdentifier.Identifiers[^1].Value
                : null;
        }

        private bool PartitionsBy(OverClause window, string column) =>
            window.Partitions.Any(p => p is ColumnReferenceExpression { ColumnType: ColumnType.Regular } reference
                && Catalog.IdentifierComparer.Equals(reference.MultiPartIdentifier.Identifiers[^1].Value, column));

        private CatalogIndex? IndexLedBy(CatalogTable table, string column) =>
            table.FindColumn(column, Catalog.IdentifierComparer) is { IsComputed: false } found
                ? table.FindIndexedColumn(found.Name, Catalog.IdentifierComparer)
                : null;

        private bool TypesAgree(CatalogTable table, string column, VariableReference variable) =>
            table.FindColumn(column, Catalog.IdentifierComparer)?.Type is { } columnType
            && VariableTypes.TryGetValue(variable.Name, out var variableType)
            && variableType is not null
            && (variableType.Category == columnType.Category || IsNarrowerInteger(variableType.Category, columnType.Category));

        private static bool IsNarrowerInteger(SqlTypeCategory variable, SqlTypeCategory column) =>
            Array.IndexOf(IntegersByWidth, variable) is var narrow and >= 0 && narrow < Array.IndexOf(IntegersByWidth, column);
    }

    private sealed class OuterReferences(StringComparer comparer) : TSqlFragmentVisitor
    {
        public HashSet<string> Names { get; } = new(comparer);

        public bool HasStar { get; private set; }

        public override void ExplicitVisit(SelectStarExpression node) => HasStar = true;

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (node.ColumnType == ColumnType.Wildcard)
            {
                HasStar = true;
            }
            else if (node.MultiPartIdentifier is { Identifiers.Count: > 0 } identifiers)
            {
                Names.Add(identifiers[^1].Value);
            }
        }
    }

    private sealed class WindowCollector : TSqlFragmentVisitor
    {
        private int _subqueryDepth;

        public List<OverClause> Windows { get; } = [];

        public override void ExplicitVisit(OverClause node)
        {
            if (_subqueryDepth == 0)
            {
                Windows.Add(node);
            }
        }

        public override void ExplicitVisit(ScalarSubquery node)
        {
            _subqueryDepth++;
            base.ExplicitVisit(node);
            _subqueryDepth--;
        }
    }
}
