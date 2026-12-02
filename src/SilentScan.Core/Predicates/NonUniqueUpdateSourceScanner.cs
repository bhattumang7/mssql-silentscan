using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using SilentScan.Core.Predicates.Normalization;

namespace SilentScan.Core.Predicates;

public static class NonUniqueUpdateSourceScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<NonUniqueUpdateSourceFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }
    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<NonUniqueUpdateSourceFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];


    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<NonUniqueUpdateSourceFinding> Findings { get; } = [];

        private readonly Dictionary<string, SqlTypeCategory> _variableCategories = new(StringComparer.OrdinalIgnoreCase);

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker) => _variableCategories.Clear();

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _variableCategories.Clear();
            foreach (var parameter in node.Parameters)
            {
                RecordVariable(parameter);
            }
        }

        public void OnEnterDeclareVariableStatement(DeclareVariableStatement node, ModuleWalker walker)
        {
            foreach (var declaration in node.Declarations)
            {
                RecordVariable(declaration);
            }
        }

        private void RecordVariable(DeclareVariableElement declaration)
        {
            if (SqlTypeReferenceResolver.Resolve(declaration.DataType, columnCollation: null, catalog.TypeAliases) is { } type)
            {
                _variableCategories[declaration.VariableName.Value] = type.Category;
            }
        }

        private IList<CommonTableExpression> _ctes = [];

        private sealed record DerivedSource(string Alias, string BaseQualifiedName, CatalogTable Table, Dictionary<string, string> OutputToBase, List<string> InnerPinned);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            _ctes = node.WithCtesAndXmlNamespaces?.CommonTableExpressions ?? [];
            var spec = node.UpdateSpecification;
            if (spec.FromClause is not null)
            {
                Inspect(spec, walker);
            }
        }

        private void Inspect(UpdateSpecification spec, ModuleWalker walker)
        {
            if (spec.Target is not NamedTableReference targetRef)
            {
                return;
            }

            var targetAlias = targetRef.Alias?.Value ?? targetRef.SchemaObject.BaseIdentifier.Value;

            var (byAlias, ordered) = FromScopeResolver.ResolveForDataModification(spec.Target, spec.FromClause, walker.CurrentResolutionContext());
            if (!byAlias.TryGetValue(targetAlias, out var targetEntry) || targetEntry.Relation.QualifiedName is not { } targetQualifiedName)
            {
                return;
            }

            var scopeChain = new List<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)>
            {
                (byAlias, ordered),
            };

            if (PredicateSurvivalAnalyzer.IsUnsatisfiable(spec.WhereClause?.SearchCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
            {
                return;
            }

            foreach (var join in spec.FromClause!.TableReferences.SelectMany(PredicateTreeWalker.FlattenJoinNodes))
            {
                InspectJoin(join, targetAlias, targetQualifiedName, spec, byAlias, scopeChain, walker);
            }
        }

        private static string? AliasOf(TableReference reference) =>
            reference is NamedTableReference named ? named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value : null;

        private void InspectJoin(
            QualifiedJoin join, string targetAlias, string targetQualifiedName,
            UpdateSpecification spec, Dictionary<string, ScopeEntry> byAlias,
            List<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
            ModuleWalker walker)
        {
            var otherSide = OtherSide(join, targetAlias);
            if (otherSide is not null && TryDerive(otherSide) is { } derived)
            {
                InspectDerived(join, derived, targetQualifiedName, spec, scopeChain, walker);
                return;
            }

            if (otherSide is null
                || AliasOf(otherSide) is not { } sourceAlias
                || !byAlias.TryGetValue(sourceAlias, out var sourceEntry)
                || sourceEntry.IsViewLayer
                || sourceEntry.Relation.QualifiedName is not { } sourceQualifiedName)
            {
                InspectSecondHop(join, targetAlias, targetQualifiedName, spec, byAlias, scopeChain, walker);
                return;
            }

            InspectBaseTableSource(join, (sourceAlias, sourceQualifiedName), targetAlias, targetQualifiedName, spec, scopeChain, walker);
        }

        private TableReference? OtherSide(QualifiedJoin join, string targetAlias)
        {
            if (catalog.IdentifierComparer.Equals(AliasOf(join.FirstTableReference), targetAlias))
            {
                return join.SecondTableReference;
            }

            return catalog.IdentifierComparer.Equals(AliasOf(join.SecondTableReference), targetAlias) ? join.FirstTableReference : null;
        }

        private void InspectBaseTableSource(
            QualifiedJoin join, (string Alias, string QualifiedName) source, string targetAlias, string targetQualifiedName,
            UpdateSpecification spec,
            List<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
            ModuleWalker walker)
        {
            var (sourceAlias, sourceQualifiedName) = source;
            var sourceTable = catalog.Find(sourceQualifiedName);
            if (sourceTable is null)
            {
                return;
            }

            var joinColumns = JoinKeyUniqueness.EqualityColumnsQualifiedBy(join.SearchCondition, sourceAlias, catalog.IdentifierComparer);
            if (joinColumns.Count == 0)
            {

                return;
            }

            var whereCondition = spec.WhereClause?.SearchCondition;
            var pinnedByWhere = whereCondition is null
                ? []
                : JoinKeyUniqueness.EqualityColumnsQualifiedBy(whereCondition, sourceAlias, catalog.IdentifierComparer);
            if (JoinKeyUniqueness.IsProvenUniqueOver(sourceTable, [.. joinColumns, .. pinnedByWhere], catalog.IdentifierComparer))
            {
                return;
            }

            if (PredicateSurvivalAnalyzer.IsUnsatisfiable(join.SearchCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
            {
                return;
            }

            var conjuncts = PredicateTreeWalker.FlattenAnd(join.SearchCondition)
                .Concat(PredicateTreeWalker.FlattenAnd(whereCondition));
            var fixedColumns = FixedColumns(conjuncts, sourceAlias, sourceTable, targetAlias, catalog.Find(targetQualifiedName));
            var setColumnNames = SetColumnsReading(spec, sourceAlias, fixedColumns);

            if (setColumnNames.Count == 0)
            {

                return;
            }

            Findings.Add(new NonUniqueUpdateSourceFinding(
                targetQualifiedName, sourceQualifiedName, joinColumns, setColumnNames,
                sourcePath, join.StartLine, join.StartColumn));
        }

        private DerivedSource? TryDerive(TableReference reference)
        {
            QuerySpecification? body;
            string alias;
            switch (reference)
            {
                case QueryDerivedTable { Alias: { } derivedAlias, Columns.Count: 0, QueryExpression: QuerySpecification derivedBody }:
                    (alias, body) = (derivedAlias.Value, derivedBody);
                    break;
                case NamedTableReference { SchemaObject: { SchemaIdentifier: null, DatabaseIdentifier: null, ServerIdentifier: null } cteName } cteReference
                    when _ctes.FirstOrDefault(c => catalog.IdentifierComparer.Equals(c.ExpressionName.Value, cteName.BaseIdentifier.Value))
                        is { Columns.Count: 0, QueryExpression: QuerySpecification cteBody }:
                    (alias, body) = (cteReference.Alias?.Value ?? cteName.BaseIdentifier.Value, cteBody);
                    break;
                default:
                    return null;
            }

            if (body.UniqueRowFilter != UniqueRowFilter.NotSpecified || body.TopRowFilter is not null
                || body.GroupByClause is not null || body.HavingClause is not null || body.OffsetClause is not null
                || body.WindowClause is not null
                || body.FromClause is not { TableReferences: [NamedTableReference inner] }
                || inner.SchemaObject.ServerIdentifier is not null
                || (inner.SchemaObject.SchemaIdentifier is null
                    && _ctes.Any(c => catalog.IdentifierComparer.Equals(c.ExpressionName.Value, inner.SchemaObject.BaseIdentifier.Value))))
            {
                return null;
            }

            var baseQualifiedName = catalog.StripSelfReferencingDatabasePrefix(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(inner.SchemaObject)));
            if (catalog.Find(baseQualifiedName) is not { } table)
            {
                return null;
            }

            var innerAlias = inner.Alias?.Value ?? inner.SchemaObject.BaseIdentifier.Value;
            var outputToBase = new Dictionary<string, string>(catalog.IdentifierComparer);
            foreach (var element in body.SelectElements)
            {
                if (element is not SelectScalarExpression { Expression: ColumnReferenceExpression { ColumnType: ColumnType.Regular, MultiPartIdentifier.Identifiers: { Count: 1 or 2 } parts } } scalar
                    || (parts.Count == 2 && !catalog.IdentifierComparer.Equals(parts[0].Value, innerAlias))
                    || table.FindColumn(parts[^1].Value, catalog.IdentifierComparer) is null)
                {
                    return null;
                }

                outputToBase[scalar.ColumnName?.Value ?? parts[^1].Value] = parts[^1].Value;
            }

            var innerPinned = PredicateTreeWalker.FlattenAnd(body.WhereClause?.SearchCondition)
                .OfType<BooleanComparisonExpression>()
                .Where(c => c.ComparisonType == BooleanComparisonType.Equals)
                .SelectMany(c => new[] { c.FirstExpression, c.SecondExpression })
                .OfType<ColumnReferenceExpression>()
                .Where(c => c.MultiPartIdentifier is { Identifiers: { Count: 1 or 2 } ids }
                    && (ids.Count == 1 || catalog.IdentifierComparer.Equals(ids[0].Value, innerAlias)))
                .Select(c => c.MultiPartIdentifier.Identifiers[^1].Value)
                .Distinct(catalog.IdentifierComparer)
                .ToList();
            return new DerivedSource(alias, baseQualifiedName, table, outputToBase, innerPinned);
        }

        private void InspectDerived(
            QualifiedJoin join, DerivedSource derived, string targetQualifiedName,
            UpdateSpecification spec,
            List<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
            ModuleWalker walker)
        {
            var joinOutputs = JoinKeyUniqueness.EqualityColumnsQualifiedBy(join.SearchCondition, derived.Alias, catalog.IdentifierComparer);
            var pinnedOutputs = JoinKeyUniqueness.EqualityColumnsQualifiedBy(spec.WhereClause?.SearchCondition, derived.Alias, catalog.IdentifierComparer);
            if (joinOutputs.Count == 0 || joinOutputs.Concat(pinnedOutputs).Any(output => !derived.OutputToBase.ContainsKey(output)))
            {
                return;
            }

            var joinColumns = joinOutputs.Select(output => derived.OutputToBase[output]).ToList();
            var pinned = pinnedOutputs.Select(output => derived.OutputToBase[output]).Concat(derived.InnerPinned);
            if (JoinKeyUniqueness.IsProvenUniqueOver(derived.Table, [.. joinColumns, .. pinned], catalog.IdentifierComparer)
                || PredicateSurvivalAnalyzer.IsUnsatisfiable(join.SearchCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
            {
                return;
            }

            var setColumnNames = SetColumnsReading(spec, derived.Alias, joinOutputs);
            if (setColumnNames.Count == 0)
            {
                return;
            }

            Findings.Add(new NonUniqueUpdateSourceFinding(
                targetQualifiedName, derived.BaseQualifiedName, joinColumns, setColumnNames,
                sourcePath, join.StartLine, join.StartColumn));
        }

        private void InspectSecondHop(
            QualifiedJoin join, string targetAlias, string targetQualifiedName,
            UpdateSpecification spec, Dictionary<string, ScopeEntry> byAlias,
            List<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
            ModuleWalker walker)
        {
            var tree = spec.FromClause!.TableReferences.FirstOrDefault(
                reference => PredicateTreeWalker.FlattenJoinNodes(reference).Contains(join));
            var nodes = tree is null ? [] : PredicateTreeWalker.FlattenJoinNodes(tree).ToList();
            if (nodes.Count < 2 || nodes.Exists(node => node.QualifiedJoinType != QualifiedJoinType.Inner))
            {
                return;
            }

            var conjuncts = nodes.SelectMany(node => PredicateTreeWalker.FlattenAnd(node.SearchCondition)).ToList();
            foreach (var sourceAlias in new[] { AliasOf(join.FirstTableReference), AliasOf(join.SecondTableReference) })
            {
                if (sourceAlias is null || catalog.IdentifierComparer.Equals(sourceAlias, targetAlias)
                    || !byAlias.TryGetValue(sourceAlias, out var entry) || entry.IsViewLayer
                    || entry.Relation.QualifiedName is not { } sourceQualifiedName
                    || catalog.Find(sourceQualifiedName) is not { } sourceTable
                    || !JoinsToAnAliasLinkedToTarget(join, sourceAlias, targetAlias, conjuncts))
                {
                    continue;
                }

                var conditions = nodes.Select(node => node.SearchCondition)
                    .Append(spec.WhereClause?.SearchCondition)
                    .OfType<BooleanExpression>();
                var equated = conditions
                    .SelectMany(condition => JoinKeyUniqueness.EqualityColumnsQualifiedBy(condition, sourceAlias, catalog.IdentifierComparer))
                    .Distinct(catalog.IdentifierComparer)
                    .ToList();
                if (JoinKeyUniqueness.IsProvenUniqueOver(sourceTable, equated, catalog.IdentifierComparer)
                    || PredicateSurvivalAnalyzer.IsUnsatisfiable(join.SearchCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
                {
                    continue;
                }

                var setColumnNames = SetColumnsReading(spec, sourceAlias, equated);
                if (setColumnNames.Count > 0)
                {
                    Findings.Add(new NonUniqueUpdateSourceFinding(
                        targetQualifiedName, sourceQualifiedName, equated, setColumnNames,
                        sourcePath, join.StartLine, join.StartColumn));
                }
            }
        }

        private bool JoinsToAnAliasLinkedToTarget(
            QualifiedJoin join, string sourceAlias, string targetAlias, List<BooleanExpression> conjuncts)
        {
            var edges = conjuncts.Select(EquatedAliases).OfType<(string First, string Second)>().ToList();
            var comparer = catalog.IdentifierComparer;
            var linked = new HashSet<string>(comparer) { targetAlias };
            while (edges.Find(edge =>
                !comparer.Equals(edge.First, sourceAlias) && !comparer.Equals(edge.Second, sourceAlias)
                && linked.Contains(edge.First) != linked.Contains(edge.Second)) is { First: { } first, Second: { } second })
            {
                linked.UnionWith([first, second]);
            }

            return PredicateTreeWalker.FlattenAnd(join.SearchCondition)
                .Select(EquatedAliases)
                .OfType<(string First, string Second)>()
                .Any(edge => comparer.Equals(edge.First, sourceAlias) && linked.Contains(edge.Second)
                    || comparer.Equals(edge.Second, sourceAlias) && linked.Contains(edge.First));
        }

        private static (string First, string Second)? EquatedAliases(BooleanExpression conjunct) =>
            conjunct is BooleanComparisonExpression
            {
                ComparisonType: BooleanComparisonType.Equals,
                FirstExpression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., { Value: { } first }, _] },
                SecondExpression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., { Value: { } second }, _] },
            }
                ? (first, second)
                : null;

        private List<string> SetColumnsReading(UpdateSpecification spec, string sourceAlias, List<string> equated) =>
            spec.SetClauses
                .OfType<AssignmentSetClause>()
                .Where(clause => ColumnsReadThrough(clause.NewValue, sourceAlias).Any(column => !equated.Contains(column, catalog.IdentifierComparer)))
                .Select(clause => clause.Column.MultiPartIdentifier.Identifiers[^1].Value)
                .Distinct(catalog.IdentifierComparer)
                .ToList();

        private IEnumerable<string> ColumnsReadThrough(ScalarExpression expression, string alias)
        {
            var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
            expression.Accept(collector);
            return collector.References
                .Select(columnRef => ColumnAliasHelpers.ColumnNameIfQualifiedByAlias(columnRef, alias, catalog.IdentifierComparer))
                .OfType<string>();
        }

        private static readonly HashSet<SqlTypeCategory> ValueIdenticalWhenEqual =
        [
            SqlTypeCategory.TinyInt, SqlTypeCategory.SmallInt, SqlTypeCategory.Int, SqlTypeCategory.BigInt,
            SqlTypeCategory.Bit, SqlTypeCategory.Decimal, SqlTypeCategory.Money, SqlTypeCategory.SmallMoney,
            SqlTypeCategory.Date, SqlTypeCategory.DateTime, SqlTypeCategory.SmallDateTime, SqlTypeCategory.DateTime2,
            SqlTypeCategory.Time, SqlTypeCategory.UniqueIdentifier,
        ];

        private List<string> FixedColumns(
            IEnumerable<BooleanExpression> conjuncts, string sourceAlias, CatalogTable sourceTable,
            string targetAlias, CatalogTable? targetTable)
        {
            var fixedColumns = new List<string>();
            foreach (var comparison in conjuncts.OfType<BooleanComparisonExpression>()
                .Where(c => c.ComparisonType == BooleanComparisonType.Equals))
            {
                foreach (var (columnSide, otherSide) in new[]
                {
                    (comparison.FirstExpression, comparison.SecondExpression),
                    (comparison.SecondExpression, comparison.FirstExpression),
                })
                {
                    if (ColumnAliasHelpers.ColumnNameIfQualifiedByAlias(columnSide, sourceAlias, catalog.IdentifierComparer) is not { } column
                        || sourceTable.FindColumn(column, catalog.IdentifierComparer)?.Type?.Category is not { } category
                        || !ValueIdenticalWhenEqual.Contains(category))
                    {
                        continue;
                    }

                    var fixedByOtherSide = otherSide switch
                    {
                        IntegerLiteral => category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt
                            or SqlTypeCategory.Int or SqlTypeCategory.BigInt,
                        VariableReference variable => _variableCategories.TryGetValue(variable.Name, out var declared) && declared == category,
                        _ => ColumnAliasHelpers.ColumnNameIfQualifiedByAlias(otherSide, targetAlias, catalog.IdentifierComparer) is { } target
                            && targetTable?.FindColumn(target, catalog.IdentifierComparer)?.Type?.Category == category,
                    };
                    if (fixedByOtherSide)
                    {
                        fixedColumns.Add(column);
                    }
                }
            }

            return fixedColumns;
        }
    }
}
