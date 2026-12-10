using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class StringConcatNullScanner
{
    private static readonly HashSet<SqlTypeCategory> StringCategories =
    [
        SqlTypeCategory.Char, SqlTypeCategory.VarChar, SqlTypeCategory.NChar, SqlTypeCategory.NVarChar,
        SqlTypeCategory.Text, SqlTypeCategory.NText,
    ];

    public static IReadOnlyList<StringConcatNullFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog, parseResult.Fragment);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }
    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog, TSqlFragment fragment) =>
        new(sourcePath, catalog, SetOptionByStatementResolver.Resolve(fragment, SetOptions.ConcatNullYieldsNull, setting: false), NullReplacedSubqueryCollector.Collect(fragment));

    internal static IReadOnlyList<StringConcatNullFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];


    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    private enum LeafKind
    {
        Unknown,

        String,

        Guarded,
    }

    private readonly record struct Leaf(LeafKind Kind, bool IsNullableColumn, string? TableQualifiedName, string? ColumnName, string? ReferenceKey = null, IReadOnlyList<string>? FallbackKeys = null, bool IsAccumulator = false);

    private sealed class NullReplacedSubqueryCollector : TSqlFragmentVisitor
    {
        private readonly HashSet<QuerySpecification> _specifications = [];

        public static HashSet<QuerySpecification> Collect(TSqlFragment fragment)
        {
            var collector = new NullReplacedSubqueryCollector();
            fragment.Accept(collector);
            return collector._specifications;
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (string.Equals(node.FunctionName.Value, "ISNULL", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count == 2)
            {
                Add(node.Parameters[0]);
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(CoalesceExpression node)
        {
            foreach (var expression in node.Expressions.Take(node.Expressions.Count - 1))
            {
                Add(expression);
            }

            base.ExplicitVisit(node);
        }

        private void Add(ScalarExpression expression)
        {
            while (expression is ParenthesisExpression parenthesis)
            {
                expression = parenthesis.Expression;
            }

            if (expression is ScalarSubquery { QueryExpression: QuerySpecification specification })
            {
                _specifications.Add(specification);
            }
        }
    }

    internal sealed class Rule(
        string sourcePath, DatabaseCatalog catalog, IReadOnlyDictionary<TSqlStatement, bool> concatNullYieldsNullOffByStatement,
        IReadOnlySet<QuerySpecification> nullReplacedSubqueries) : IModuleRule
    {
        public List<StringConcatNullFinding> Findings { get; } = [];

        private bool _concatNullYieldsNullOff;

        private readonly HashSet<string> _stringVariables = new(StringComparer.OrdinalIgnoreCase);

        private string? _accumulator;

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker) => _stringVariables.Clear();

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _stringVariables.Clear();
            foreach (var parameter in node.Parameters)
            {
                RecordVariable(parameter.VariableName.Value, parameter.DataType);
            }
        }

        public void OnEnterDeclareVariableStatement(DeclareVariableStatement node, ModuleWalker walker)
        {
            foreach (var declaration in node.Declarations)
            {
                RecordVariable(declaration.VariableName.Value, declaration.DataType);
            }
        }

        private void RecordVariable(string name, DataTypeReference dataType)
        {
            if (SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, catalog.TypeAliases) is { } type && StringCategories.Contains(type.Category))
            {
                _stringVariables.Add(name);
            }
        }

        private readonly Stack<QueryScope> _enclosingQueries = new();

        private readonly Dictionary<string, List<string>> _cteFilteredColumns = new(catalog.IdentifierComparer);

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            UpdateCurrentState(node);
            _cteFilteredColumns.Clear();
            foreach (var cte in node.WithCtesAndXmlNamespaces?.CommonTableExpressions ?? [])
            {
                _cteFilteredColumns[cte.ExpressionName.Value] = FilteredOutputColumns(cte.QueryExpression, cte.Columns);
            }
        }

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker) => UpdateCurrentState(node);

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) => UpdateCurrentState(node);

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) => UpdateCurrentState(node);

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var nullRejected = CollectNullRejectedColumns(
                [node.WhereClause?.SearchCondition, node.HavingClause?.SearchCondition, .. NullRejection.PreservedInnerJoinConditions(node.FromClause)]);
            nullRejected.UnionWith((node.FromClause?.TableReferences ?? []).SelectMany(KeysFilteredByDefiningQuery));
            _enclosingQueries.Push(new QueryScope(nullRejected, DeclaredAliases(node.FromClause)));

            if (nullReplacedSubqueries.Contains(node))
            {
                return;
            }

            if (node.ForClause is XmlForClause { Options: { } xmlOptions }
                && xmlOptions.Any(o => o.OptionKind == XmlForClauseOptions.Path))
            {
                return;
            }

            foreach (var element in node.SelectElements.OfType<SelectScalarExpression>())
            {
                InspectTopLevel(element.Expression, scopeChain, nullRejected);
            }

            if (node.FromClause is not null)
            {
                foreach (var assignment in node.SelectElements.OfType<SelectSetVariable>())
                {
                    InspectAccumulation(assignment, scopeChain, nullRejected);
                }
            }
        }

        private void InspectAccumulation(
            SelectSetVariable assignment,
            IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
            IReadOnlySet<string> nullRejected)
        {
            if (assignment.Expression is not { } value || !_stringVariables.Contains(assignment.Variable.Name))
            {
                return;
            }

            var leaves = new List<Leaf>();
            _accumulator = assignment.Variable.Name;
            FlattenAddChain(value, scopeChain, leaves);
            _accumulator = null;

            var accumulates = assignment.AssignmentKind is AssignmentKind.AddEquals or AssignmentKind.ConcatEquals
                || (assignment.AssignmentKind == AssignmentKind.Equals && leaves.Exists(leaf => leaf.IsAccumulator));
            if (accumulates)
            {
                if (_concatNullYieldsNullOff
                    && assignment.AssignmentKind != AssignmentKind.ConcatEquals
                    && !ContainsConcatOperator(value))
                {
                    return;
                }

                InspectLeaves(leaves, value, nullRejected, []);
            }
        }

        public void OnLeaveQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) =>
            _enclosingQueries.Pop();

        public void OnLeaveUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            _enclosingQueries.Pop();

        private HashSet<string> DeclaredAliases(FromClause? fromClause)
        {
            var collector = new DeclaredAliasCollector(catalog.IdentifierComparer);
            fromClause?.Accept(collector);
            return collector.Aliases;
        }

        private IEnumerable<string> KeysFilteredByDefiningQuery(TableReference reference) => reference switch
        {
            QueryDerivedTable { Alias.Value: var alias } derived =>
                QualifiedKeys(alias, FilteredOutputColumns(derived.QueryExpression, derived.Columns)),
            NamedTableReference { SchemaObject: { SchemaIdentifier: null, BaseIdentifier.Value: var name } } named
                when _cteFilteredColumns.TryGetValue(name, out var columns) => QualifiedKeys(named.Alias?.Value ?? name, columns),
            JoinParenthesisTableReference parenthesis => KeysFilteredByDefiningQuery(parenthesis.Join),
            QualifiedJoin { QualifiedJoinType: QualifiedJoinType.Inner } join =>
                KeysFilteredByDefiningQuery(join.FirstTableReference).Concat(KeysFilteredByDefiningQuery(join.SecondTableReference)),
            QualifiedJoin { QualifiedJoinType: QualifiedJoinType.LeftOuter } join => KeysFilteredByDefiningQuery(join.FirstTableReference),
            _ => [],
        };

        private static IEnumerable<string> QualifiedKeys(string alias, List<string> columns) =>
            columns.SelectMany(column => new[] { column.ToUpperInvariant(), $"{alias}.{column}".ToUpperInvariant() });

        private static List<string> FilteredOutputColumns(QueryExpression query, IList<Identifier> declaredColumns)
        {
            if (query is not QuerySpecification spec)
            {
                return [];
            }

            var rejected = CollectNullRejectedColumns(
                [spec.WhereClause?.SearchCondition, spec.HavingClause?.SearchCondition, .. NullRejection.PreservedInnerJoinConditions(spec.FromClause)]);
            return [.. spec.SelectElements
                .Select((element, index) => element is SelectScalarExpression { Expression: ColumnReferenceExpression column } scalar
                    && rejected.Contains(ReferenceKeyOf(column))
                    ? OutputColumnName(declaredColumns, index, scalar, column)
                    : null)
                .OfType<string>()];
        }

        private static string OutputColumnName(
            IList<Identifier> declaredColumns, int index, SelectScalarExpression scalar, ColumnReferenceExpression column)
        {
            if (index < declaredColumns.Count)
            {
                return declaredColumns[index].Value;
            }

            return scalar.ColumnName?.Value ?? column.MultiPartIdentifier.Identifiers[^1].Value;
        }

        private bool IsRejectedByAnEnclosingQuery(string referenceKey)
        {
            var parts = referenceKey.Split('.');
            if (parts.Length < 2)
            {
                return false;
            }

            var qualifier = parts[^2];
            var declaring = _enclosingQueries.FirstOrDefault(scope => scope.Aliases.Contains(qualifier));
            return declaring is not null && declaring.NullRejected.Contains(referenceKey);
        }

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            UpdateCurrentState(node);

            var spec = node.UpdateSpecification;
            var nullRejected = CollectNullRejectedColumns(
                [spec.WhereClause?.SearchCondition, .. NullRejection.PreservedInnerJoinConditions(spec.FromClause)]);
            var aliases = DeclaredAliases(spec.FromClause);
            if (spec.Target is NamedTableReference target)
            {
                aliases.Add(target.Alias?.Value ?? target.SchemaObject.BaseIdentifier.Value);
            }

            _enclosingQueries.Push(new QueryScope(nullRejected, aliases));

            foreach (var setClause in spec.SetClauses.OfType<AssignmentSetClause>())
            {
                if (setClause.NewValue is ScalarExpression newValue)
                {
                    InspectTopLevel(newValue, scopeChain, nullRejected);
                }
            }
        }

        private void UpdateCurrentState(TSqlStatement statement) =>
            _concatNullYieldsNullOff = concatNullYieldsNullOffByStatement.GetValueOrDefault(statement);

        private void InspectTopLevel(
            ScalarExpression root,
            IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
            IReadOnlySet<string> nullRejected)
        {
            var collector = new ConcatChainRootCollector();
            root.Accept(collector);
            foreach (var (chainRoot, nonNullColumns) in collector.Roots)
            {
                InspectChain(chainRoot, scopeChain, nullRejected, ResolveColumns(nonNullColumns, scopeChain));
            }
        }

        private List<(string Table, string Column)> ResolveColumns(
            IEnumerable<ColumnReferenceExpression> columns,
            IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain) =>
            [.. columns
                .Select(column => BaseColumnResolver.ResolveBaseColumn(column, sourcePath, scopeChain, catalog))
                .Where(resolved => resolved is not null)
                .Select(resolved => (resolved!.TableQualifiedName, resolved.ColumnName))];

        private bool IsProvenNonNull(Leaf leaf, List<(string Table, string Column)> proven) =>
            proven.Exists(p => catalog.IdentifierComparer.Equals(p.Table, leaf.TableQualifiedName)
                && catalog.IdentifierComparer.Equals(p.Column, leaf.ColumnName));

        private void InspectChain(
            BinaryExpression chainRoot,
            IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
            IReadOnlySet<string> nullRejected,
            List<(string Table, string Column)> provenNonNull)
        {
            if (_concatNullYieldsNullOff)
            {
                if (!ContainsConcatOperator(chainRoot))
                {
                    return;
                }

                var eval = EvaluateNullPropagation(chainRoot, scopeChain, nullRejected, provenNonNull);
                if (!eval.HasUnknown && eval.HasString && eval.PropagatingNullableLeaf is { TableQualifiedName: not null } culprit)
                {
                    Findings.Add(new StringConcatNullFinding(
                        culprit.TableQualifiedName, culprit.ColumnName!, sourcePath, chainRoot.StartLine, chainRoot.StartColumn));
                }

                return;
            }

            var leaves = new List<Leaf>();
            FlattenAddChain(chainRoot, scopeChain, leaves);
            InspectLeaves(leaves, chainRoot, nullRejected, provenNonNull);
        }

        private (bool HasUnknown, bool HasString, Leaf? PropagatingNullableLeaf) EvaluateNullPropagation(
            ScalarExpression expression,
            IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
            IReadOnlySet<string> nullRejected,
            List<(string Table, string Column)> provenNonNull)
        {
            var unwrapped = Unwrap(expression);
            if (unwrapped is BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Concat } bin)
            {
                var left = EvaluateNullPropagation(bin.FirstExpression, scopeChain, nullRejected, provenNonNull);
                var right = EvaluateNullPropagation(bin.SecondExpression, scopeChain, nullRejected, provenNonNull);
                var hasUnknown = left.HasUnknown || right.HasUnknown;
                var hasString = left.HasString || right.HasString;
                if (bin.BinaryExpressionType == BinaryExpressionType.Concat)
                {
                    return (hasUnknown, hasString, left.PropagatingNullableLeaf ?? right.PropagatingNullableLeaf);
                }

                var propagated = left.PropagatingNullableLeaf is not null && right.PropagatingNullableLeaf is not null
                    ? left.PropagatingNullableLeaf
                    : null;
                return (hasUnknown, hasString, propagated);
            }

            var leaf = ClassifyLeaf(unwrapped, scopeChain);
            if (leaf.Kind == LeafKind.Unknown)
            {
                return (true, false, null);
            }

            var isString = leaf.Kind == LeafKind.String;
            var isNullable = isString && leaf.IsNullableColumn
                && !IsProvenNonNull(leaf, provenNonNull)
                && !KeysOf(leaf).Any(key => nullRejected.Contains(key) || IsRejectedByAnEnclosingQuery(key));
            return (false, isString, isNullable ? leaf : null);
        }

        private static bool ContainsConcatOperator(ScalarExpression expression)
        {
            var unwrapped = Unwrap(expression);
            if (unwrapped is BinaryExpression { BinaryExpressionType: BinaryExpressionType.Concat })
            {
                return true;
            }

            return unwrapped is BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } add
                && (ContainsConcatOperator(add.FirstExpression) || ContainsConcatOperator(add.SecondExpression));
        }

        private void InspectLeaves(List<Leaf> leaves, ScalarExpression site, IReadOnlySet<string> nullRejected, List<(string Table, string Column)> provenNonNull)
        {
            if (leaves.Any(l => l.Kind == LeafKind.Unknown))
            {

                return;
            }

            if (!leaves.Any(l => l.Kind == LeafKind.String))
            {

                return;
            }

            var nullableLeaf = leaves.FirstOrDefault(l => l.Kind == LeafKind.String && l.IsNullableColumn
                && !IsProvenNonNull(l, provenNonNull)
                && !KeysOf(l).Any(key => nullRejected.Contains(key) || IsRejectedByAnEnclosingQuery(key)));
            if (nullableLeaf.TableQualifiedName is null)
            {
                return;
            }

            Findings.Add(new StringConcatNullFinding(
                nullableLeaf.TableQualifiedName, nullableLeaf.ColumnName!, sourcePath, site.StartLine, site.StartColumn));
        }

        private void FlattenAddChain(
            ScalarExpression expression,
            IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
            List<Leaf> sink)
        {
            var unwrapped = Unwrap(expression);
            if (unwrapped is BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Concat } add)
            {
                FlattenAddChain(add.FirstExpression, scopeChain, sink);
                FlattenAddChain(add.SecondExpression, scopeChain, sink);
                return;
            }

            sink.Add(ClassifyLeaf(unwrapped, scopeChain));
        }

        private Leaf ClassifyLeaf(
            ScalarExpression expression,
            IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain)
        {
            switch (expression)
            {
                case VariableReference variable when string.Equals(variable.Name, _accumulator, StringComparison.OrdinalIgnoreCase):
                    return new Leaf(LeafKind.String, IsNullableColumn: false, TableQualifiedName: null, ColumnName: null, IsAccumulator: true);

                case StringLiteral:
                    return new Leaf(LeafKind.String, IsNullableColumn: false, TableQualifiedName: null, ColumnName: null);

                case ColumnReferenceExpression columnRef:
                    var resolved = BaseColumnResolver.ResolveBaseColumn(columnRef, sourcePath, scopeChain, catalog);
                    if (resolved is not { } r || r.Type is not { } columnType || !StringCategories.Contains(columnType.Category))
                    {

                        return new Leaf(LeafKind.Unknown, false, null, null);
                    }

                    var isNullable = r.IsNullableSide
                        || (catalog.Find(r.TableQualifiedName)?.FindColumn(r.ColumnName, catalog.IdentifierComparer)?.IsNullable ?? false);
                    return new Leaf(LeafKind.String, isNullable, r.TableQualifiedName, r.ColumnName, ReferenceKeyOf(columnRef));

                case FunctionCall { FunctionName.Value: var name } call
                    when string.Equals(name, "ISNULL", StringComparison.OrdinalIgnoreCase):
                    return ClassifyGuarded(call.Parameters, scopeChain);

                case CoalesceExpression coalesce:
                    return ClassifyGuarded(coalesce.Expressions, scopeChain);

                default:
                    return new Leaf(LeafKind.Unknown, false, null, null);
            }
        }

        private Leaf ClassifyGuarded(
            IEnumerable<ScalarExpression> arguments,
            IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain)
        {
            var leaves = arguments.Select(argument => ClassifyLeaf(Unwrap(argument), scopeChain)).ToList();
            if (leaves.Count == 0 || leaves.Any(leaf => leaf.Kind == LeafKind.Unknown))
            {
                return new Leaf(LeafKind.Unknown, false, null, null);
            }

            return leaves.All(leaf => leaf is { Kind: LeafKind.String, IsNullableColumn: true })
                ? leaves[0] with { FallbackKeys = [.. leaves.Skip(1).SelectMany(KeysOf)] }
                : new Leaf(LeafKind.Guarded, false, null, null);
        }

        private static IEnumerable<string> KeysOf(Leaf leaf) =>
            (leaf.FallbackKeys ?? []).Concat(leaf.ReferenceKey is { } key ? [key] : []);

        private static string ReferenceKeyOf(ColumnReferenceExpression columnRef) =>
            columnRef.MultiPartIdentifier is { } parts
                ? string.Join('.', parts.Identifiers.Select(i => i.Value)).ToUpperInvariant()
                : string.Empty;

        private static HashSet<string> CollectNullRejectedColumns(IEnumerable<BooleanExpression?> filters) =>
            [.. filters.SelectMany(PredicateTreeWalker.FlattenAnd).SelectMany(NullRejection.Columns).Select(ReferenceKeyOf)];

        private static ScalarExpression Unwrap(ScalarExpression expression) =>
            expression is ParenthesisExpression parenthesis ? Unwrap(parenthesis.Expression) : expression;

        private sealed record QueryScope(HashSet<string> NullRejected, HashSet<string> Aliases);

        private sealed class DeclaredAliasCollector(StringComparer comparer) : TSqlFragmentVisitor
        {
            public HashSet<string> Aliases { get; } = new(comparer);

            public override void ExplicitVisit(NamedTableReference node) =>
                Aliases.Add(node.Alias?.Value ?? node.SchemaObject.BaseIdentifier.Value);

            public override void ExplicitVisit(QueryDerivedTable node)
            {
                if (node.Alias is { } alias)
                {
                    Aliases.Add(alias.Value);
                }
            }
        }

        private sealed class ConcatChainRootCollector : TSqlFragmentVisitor
        {
            private readonly List<ColumnReferenceExpression> _nonNull = [];

            public List<(BinaryExpression Root, IReadOnlyList<ColumnReferenceExpression> NonNullColumns)> Roots { get; } = [];

            public override void ExplicitVisit(BinaryExpression node)
            {
                if (node.BinaryExpressionType is BinaryExpressionType.Add or BinaryExpressionType.Concat)
                {
                    Roots.Add((node, [.. _nonNull]));

                    return;
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SearchedCaseExpression node)
            {
                var priorFalse = new List<ColumnReferenceExpression>();
                foreach (var clause in node.WhenClauses)
                {
                    VisitUnder(priorFalse, clause.WhenExpression);
                    VisitUnder([.. priorFalse, .. NullImplication.NonNullWhenTrue(clause.WhenExpression)], clause.ThenExpression);
                    priorFalse.AddRange(NullImplication.NonNullWhenFalse(clause.WhenExpression));
                }

                if (node.ElseExpression is not null)
                {
                    VisitUnder(priorFalse, node.ElseExpression);
                }
            }

            public override void ExplicitVisit(FunctionCall node)
            {
                var name = node.FunctionName.Value;
                if (string.Equals(name, "ISNULL", StringComparison.OrdinalIgnoreCase))
                {
                    if (node.Parameters.Count > 1)
                    {
                        node.Parameters[1].Accept(this);
                    }

                    return;
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CoalesceExpression node)
            {
                _ = node;
            }

            public override void ExplicitVisit(QuerySpecification node)
            {
                _ = node;
            }

            private void VisitUnder(List<ColumnReferenceExpression> facts, TSqlFragment fragment)
            {
                var added = facts.Count;
                _nonNull.AddRange(facts);
                fragment.Accept(this);
                _nonNull.RemoveRange(_nonNull.Count - added, added);
            }
        }
    }
}
