using System.Runtime.CompilerServices;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class CheckConstraintPredicateContradictionScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<CheckConstraintPredicateContradictionFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<CheckConstraintPredicateContradictionFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    internal sealed class Rule : IModuleRule
    {
        private readonly Dictionary<(string Table, string Column), List<(string ConstraintName, NumericValueRangeSet Domain)>> _domains;
        private readonly DatabaseCatalog _catalog;

        private static readonly ConditionalWeakTable<DatabaseCatalog, Dictionary<(string Table, string Column), List<(string ConstraintName, NumericValueRangeSet Domain)>>> DomainsByCatalog = [];

        public List<CheckConstraintPredicateContradictionFinding> Findings { get; } = [];

        public Rule(string sourcePath, DatabaseCatalog catalog)
        {
            SourcePath = sourcePath;
            _catalog = catalog;
            _domains = DomainsByCatalog.GetValue(catalog, BuildDomains);
        }

        private string SourcePath { get; }

        private int _moduleDepth;

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker) => _moduleDepth++;

        public void OnLeaveProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker) => _moduleDepth--;

        public void OnEnterTriggerBody(TriggerStatementBody node, ModuleWalker walker) => _moduleDepth++;

        public void OnLeaveTriggerBody(TriggerStatementBody node, ModuleWalker walker) => _moduleDepth--;

        public void OnEnterCreateViewStatement(CreateViewStatement node, ModuleWalker walker) => _moduleDepth++;

        public void OnLeaveCreateViewStatement(CreateViewStatement node, ModuleWalker walker) => _moduleDepth--;

        public void OnEnterAlterViewStatement(AlterViewStatement node, ModuleWalker walker) => _moduleDepth++;

        public void OnLeaveAlterViewStatement(AlterViewStatement node, ModuleWalker walker) => _moduleDepth--;

        public void OnEnterCreateOrAlterViewStatement(CreateOrAlterViewStatement node, ModuleWalker walker) => _moduleDepth++;

        public void OnLeaveCreateOrAlterViewStatement(CreateOrAlterViewStatement node, ModuleWalker walker) => _moduleDepth--;

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) =>
            Inspect(node.WhereClause?.SearchCondition, scopeChain, walker, node);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            Inspect(node.UpdateSpecification.WhereClause?.SearchCondition, scopeChain, walker, querySpec: null);

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            Inspect(node.DeleteSpecification.WhereClause?.SearchCondition, scopeChain, walker, querySpec: null);

        private void Inspect(BooleanExpression? searchCondition, ScopeChain scopeChain, ModuleWalker walker, QuerySpecification? querySpec)
        {
            if (searchCondition is null)
            {
                return;
            }

            if ((Classify(searchCondition, scopeChain, walker) ?? TryClassifyViaConstraintProperty(searchCondition, scopeChain, walker, querySpec)) is not { } evidence)
            {
                return;
            }

            if (evidence.Kind == CheckConstraintPredicateContradictionKind.CheckConstraintInterval && _moduleDepth == 0)
            {
                return;
            }

            Findings.Add(new CheckConstraintPredicateContradictionFinding(
                evidence.Kind, evidence.TableQualifiedName, evidence.ColumnName, evidence.ConstraintName,
                SourcePath, evidence.Node.StartLine, evidence.Node.StartColumn));
        }

        private Evidence? TryClassifyViaConstraintProperty(
            BooleanExpression searchCondition,
            ScopeChain scopeChain,
            ModuleWalker walker,
            QuerySpecification? querySpec)
        {
            if (_moduleDepth == 0 || _catalog.CheckConstraints.Count == 0)
            {
                return null;
            }

            if (querySpec is not null && (HasOuterJoin(querySpec.FromClause) || HasGroupingSets(querySpec.GroupByClause)))
            {
                return null;
            }

            var baseTableNames = querySpec is not null ? CollectDirectBaseTableNames(querySpec.FromClause) : null;

            var refs = new ColumnReferenceCollector();
            searchCondition.Accept(refs);
            CatalogTable? targetTable = null;
            var colTable = new ColRefTable();
            var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);

            foreach (var colExpr in refs.Columns)
            {
                if (walker.ResolveCatalogColumn(colExpr, scopeChain) is not { } resolved)
                {
                    continue;
                }

                if (baseTableNames is not null && !baseTableNames.Contains(resolved.TableQualifiedName))
                {
                    return null;
                }

                var table = _catalog.Find(resolved.TableQualifiedName);
                if (table is null)
                {
                    continue;
                }

                targetTable ??= table;
                if (!string.Equals(targetTable.QualifiedName, table.QualifiedName, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (!colMap.ContainsKey(resolved.Column.Name))
                {
                    colMap[resolved.Column.Name] = colTable.AllocateBaseColumn(targetTable, resolved.Column, targetTable.Name);
                }
            }

            if (targetTable is null || colMap.Count == 0)
            {
                return null;
            }

            var bindings = colMap.Select(kv => new ColumnBinding(kv.Key, kv.Value)).ToList();
            var tableProp = ConstraintProperty.ExtractFromTableConstraints(_catalog, targetTable, bindings, colTable);
            if (tableProp.Domains.Count == 0)
            {
                return null;
            }

            var pred = SqlAlgebrizer.BindStandaloneFilter(searchCondition, colMap, colTable);
            var predProp = ConstraintProperty.ExtractFromScalar(pred, ColRefSet.From(colMap.Values), ColRefEquivalenceClasses.Empty, colTable);
            if (!tableProp.Intersect(predProp).IsContradiction)
            {
                return null;
            }

            var firstCol = colMap.Keys.First();
            var constraintName = _catalog.CheckConstraints
                .FirstOrDefault(c => !c.IsDisabled && !c.IsNotTrusted && string.Equals(c.TableQualifiedName, targetTable.QualifiedName, StringComparison.OrdinalIgnoreCase))
                ?.ConstraintName ?? "CK_Constraint";
            return new Evidence(
                targetTable.QualifiedName,
                firstCol,
                constraintName,
                CheckConstraintPredicateContradictionKind.CheckConstraintInterval,
                searchCondition);
        }

        private static bool HasOuterJoin(FromClause? from) =>
            from?.TableReferences.Any(HasOuterJoinInRef) == true;

        private static bool HasOuterJoinInRef(TableReference tr) => tr switch
        {
            QualifiedJoin qj => qj.QualifiedJoinType is QualifiedJoinType.LeftOuter or QualifiedJoinType.RightOuter or QualifiedJoinType.FullOuter
                || HasOuterJoinInRef(qj.FirstTableReference)
                || HasOuterJoinInRef(qj.SecondTableReference),
            JoinParenthesisTableReference p => HasOuterJoinInRef(p.Join),
            _ => false,
        };

        private static bool HasGroupingSets(GroupByClause? gb) =>
            gb?.GroupingSpecifications.Any(gs => gs is GroupingSetsGroupingSpecification or RollupGroupingSpecification or CubeGroupingSpecification) == true;

        private static HashSet<string> CollectDirectBaseTableNames(FromClause? from)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (from is null)
            {
                return names;
            }

            foreach (var tr in from.TableReferences)
            {
                CollectTableNames(tr, names);
            }

            return names;
        }

        private static void CollectTableNames(TableReference tr, HashSet<string> names)
        {
            switch (tr)
            {
                case NamedTableReference n:
                    names.Add(SilentScan.Core.Common.SchemaObjectNameHelper.Qualify(n.SchemaObject));
                    break;
                case QualifiedJoin qj:
                    CollectTableNames(qj.FirstTableReference, names);
                    CollectTableNames(qj.SecondTableReference, names);
                    break;
                case JoinParenthesisTableReference p:
                    CollectTableNames(p.Join, names);
                    break;
            }
        }

        private sealed class ColumnReferenceCollector : TSqlFragmentVisitor
        {
            public List<ColumnReferenceExpression> Columns { get; } = [];

            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                Columns.Add(node);
                base.ExplicitVisit(node);
            }
        }

        private Evidence? Classify(BooleanExpression node, ScopeChain scopeChain, ModuleWalker walker)
        {
            switch (node)
            {
                case BooleanParenthesisExpression paren:
                    return Classify(paren.Expression, scopeChain, walker);

                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and:
                    return Classify(and.FirstExpression, scopeChain, walker) ?? Classify(and.SecondExpression, scopeChain, walker);

                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or_:
                {
                    var left = Classify(or_.FirstExpression, scopeChain, walker);
                    if (left is null)
                    {
                        return null;
                    }

                    var right = Classify(or_.SecondExpression, scopeChain, walker);
                    return right is null ? null : left;
                }

                case BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between:
                    return ClassifyBetween(between, scopeChain, walker);

                case BooleanComparisonExpression cmp:
                    return ClassifyComparison(cmp, scopeChain, walker);

                case BooleanIsNullExpression { IsNot: false } isNull:
                    return ClassifyIsNull(isNull, scopeChain, walker);

                default:
                    return null;
            }
        }

        private Evidence? ClassifyComparison(BooleanComparisonExpression cmp, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (TryClassifyColumnSide(cmp.FirstExpression, cmp.SecondExpression, literalOnRight: true, cmp.ComparisonType, cmp, scopeChain, walker) is { } fromFirst)
            {
                return fromFirst;
            }

            return TryClassifyColumnSide(cmp.SecondExpression, cmp.FirstExpression, literalOnRight: false, cmp.ComparisonType, cmp, scopeChain, walker);
        }

        private Evidence? TryClassifyColumnSide(
            ScalarExpression columnSide, ScalarExpression literalSide, bool literalOnRight, BooleanComparisonType comparisonType,
            TSqlFragment locationNode, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (columnSide is not ColumnReferenceExpression columnRef)
            {
                return null;
            }

            if (walker.ResolveCatalogColumn(columnRef, scopeChain) is not { } resolved)
            {
                return null;
            }

            if (!_domains.TryGetValue((resolved.TableQualifiedName, resolved.Column.Name), out var domains))
            {
                return null;
            }

            var leafRange = CheckConstraintDomainFolder.TryRangeSet(comparisonType, literalSide, literalOnRight);
            if (leafRange is null)
            {
                return null;
            }

            foreach (var (constraintName, domain) in domains)
            {
                if (leafRange.Intersect(domain).IsEmpty)
                {
                    return new Evidence(
                        resolved.TableQualifiedName, resolved.Column.Name, constraintName,
                        CheckConstraintPredicateContradictionKind.CheckConstraintInterval, locationNode);
                }
            }

            return null;
        }

        private Evidence? ClassifyBetween(BooleanTernaryExpression between, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (between.FirstExpression is not ColumnReferenceExpression columnRef)
            {
                return null;
            }

            if (walker.ResolveCatalogColumn(columnRef, scopeChain) is not { } resolved)
            {
                return null;
            }

            if (!_domains.TryGetValue((resolved.TableQualifiedName, resolved.Column.Name), out var domains))
            {
                return null;
            }

            if (CheckConstraintDomainFolder.TryGetNumericLiteral(between.SecondExpression) is not { } lower
                || CheckConstraintDomainFolder.TryGetNumericLiteral(between.ThirdExpression) is not { } upper)
            {
                return null;
            }

            var leafRange = NumericValueRangeSet.ForGreaterThanOrEqual(lower).Intersect(NumericValueRangeSet.ForLessThanOrEqual(upper));
            foreach (var (constraintName, domain) in domains)
            {
                if (leafRange.Intersect(domain).IsEmpty)
                {
                    return new Evidence(
                        resolved.TableQualifiedName, resolved.Column.Name, constraintName,
                        CheckConstraintPredicateContradictionKind.CheckConstraintInterval, between);
                }
            }

            return null;
        }

        private static Evidence? ClassifyIsNull(BooleanIsNullExpression isNull, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (isNull.Expression is not ColumnReferenceExpression columnRef)
            {
                return null;
            }

            if (walker.ResolveCatalogColumn(columnRef, scopeChain) is not { } resolved)
            {
                return null;
            }

            if (resolved.Column.IsComputed || walker.ResolveColumnFacts(columnRef, scopeChain).IsNotNull != true)
            {
                return null;
            }

            return new Evidence(
                resolved.TableQualifiedName, resolved.Column.Name, ConstraintName: null,
                CheckConstraintPredicateContradictionKind.NotNullConstraint, isNull);
        }

        internal static Dictionary<(string Table, string Column), List<(string ConstraintName, NumericValueRangeSet Domain)>> BuildDomains(DatabaseCatalog catalog)
        {
            var domains = new Dictionary<(string, string), List<(string, NumericValueRangeSet)>>(TableColumnKeyComparer.For(catalog));

            foreach (var check in catalog.CheckConstraints)
            {
                if (check.IsDisabled || check.IsNotTrusted || string.IsNullOrWhiteSpace(check.DefinitionText))
                {
                    continue;
                }

                var condition = CheckConstraintScanner.TryParse(catalog, check.DefinitionText);
                if (condition is null)
                {
                    continue;
                }

                var referencedColumns = new HashSet<string>(catalog.IdentifierComparer);
                condition.Accept(new ColumnNameCollector(referencedColumns));
                if (referencedColumns.Count != 1)
                {
                    continue;
                }

                var columnName = referencedColumns.Single();
                if (catalog.Find(check.TableQualifiedName)?.FindColumn(columnName, catalog.IdentifierComparer)?.Type is not { } columnType
                    || !ComparesExactly(columnType))
                {
                    continue;
                }

                var range = CheckConstraintDomainFolder.TryBuildRangeSet(condition, columnName, catalog.IdentifierComparer);
                if (range is null)
                {
                    continue;
                }

                var key = (check.TableQualifiedName, columnName);
                if (!domains.TryGetValue(key, out var list))
                {
                    list = [];
                    domains[key] = list;
                }

                list.Add((check.ConstraintName, range));
            }

            return domains;
        }

        private static bool ComparesExactly(SqlType type) =>
            type.Category == SqlTypeCategory.Bit
            || type.IsNumericFamily && type.Category is not (SqlTypeCategory.Real or SqlTypeCategory.Float);

        private readonly record struct Evidence(
            string TableQualifiedName, string ColumnName, string? ConstraintName,
            CheckConstraintPredicateContradictionKind Kind, TSqlFragment Node);

        private sealed class ColumnNameCollector(HashSet<string> names) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                var identifiers = node.MultiPartIdentifier?.Identifiers;
                if (identifiers is { Count: > 0 })
                {
                    names.Add(identifiers[^1].Value);
                }

                base.ExplicitVisit(node);
            }
        }
    }
}
