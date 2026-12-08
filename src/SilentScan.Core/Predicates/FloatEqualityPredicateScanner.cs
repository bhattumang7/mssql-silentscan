using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class FloatEqualityPredicateScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<FloatEqualityFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }
    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<FloatEqualityFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];


    private sealed class AssignedVariableCollector : TSqlFragmentVisitor
    {
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        public override void Visit(SetVariableStatement node) => Names.Add(node.Variable.Name);

        public override void Visit(SelectSetVariable node) => Names.Add(node.Variable.Name);

        public override void Visit(AssignmentSetClause node)
        {
            if (node.Variable is { } variable)
            {
                Names.Add(variable.Name);
            }
        }

        public override void Visit(FetchCursorStatement node)
        {
            foreach (var variable in node.IntoVariables)
            {
                Names.Add(variable.Name);
            }
        }

        public override void Visit(ExecuteParameter node)
        {
            if (node.IsOutput && node.ParameterValue is VariableReference variable)
            {
                Names.Add(variable.Name);
            }
        }
    }

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        private readonly ExtremumCopyTracker _extremumCopies = new(sourcePath, catalog);
        private readonly List<(FloatEqualityFinding Finding, ColumnProvenance.BaseColumn Column, ColumnProvenance.BaseColumn? Other)> _candidates = [];

        private readonly Dictionary<string, SqlTypeCategory> _parameters = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<FloatEqualityFinding> Findings =>
            [.. _candidates.Where(c => !_extremumCopies.AreExactCopies(c.Column, c.Other)).Select(c => c.Finding)];

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _parameters.Clear();
            var assigned = new AssignedVariableCollector();
            node.Accept(assigned);
            foreach (var parameter in node.Parameters.Where(p => !assigned.Names.Contains(p.VariableName.Value)))
            {
                if (SqlTypeReferenceResolver.Resolve(parameter.DataType, columnCollation: null, catalog.TypeAliases) is { } type)
                {
                    _parameters[parameter.VariableName.Value] = type.Category;
                }
            }
        }

        public void OnLeaveProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker) => _parameters.Clear();

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            _extremumCopies.OnQuerySpecification(node, scopeChain);
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, Inspect);
        }

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker) =>
            _extremumCopies.OnInsert(node, walker);

        public void OnEnterAssignmentSetClause(AssignmentSetClause node, ModuleWalker walker) =>
            _extremumCopies.OnAssignment(node);

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            _extremumCopies.OnMerge(node);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, Inspect);

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, Inspect);

        private void Inspect(BooleanExpression searchCondition, ScopeChain scopeChain)
        {
            var collector = new EqualityCollector();
            searchCondition.Accept(collector);
            foreach (var comparison in collector.Comparisons)
            {
                InspectEquality(comparison, scopeChain);
            }
        }

        private void InspectEquality(BooleanComparisonExpression comparison, ScopeChain scopeChain)
        {
            foreach (var side in new[] { comparison.FirstExpression, comparison.SecondExpression })
            {
                if (side is not ColumnReferenceExpression columnRef
                    || BaseColumnResolver.ResolveBaseColumn(columnRef, sourcePath, scopeChain, catalog) is not { } resolved
                    || resolved.Type?.Category is not (SqlTypeCategory.Real or SqlTypeCategory.Float))
                {
                    continue;
                }

                var otherSide = ReferenceEquals(side, comparison.FirstExpression) ? comparison.SecondExpression : comparison.FirstExpression;
                if (ComparesStoredValuesAsTheyAre(resolved, otherSide, scopeChain))
                {
                    return;
                }

                var finding = new FloatEqualityFinding(
                    resolved.TableQualifiedName,
                    resolved.ColumnName,
                    resolved.Type!.ToString(),
                    sourcePath,
                    comparison.StartLine,
                    comparison.StartColumn);
                _candidates.Add((finding, resolved, BaseColumnResolver.ResolveBaseColumn(otherSide, sourcePath, scopeChain, catalog)));

                return;
            }
        }

        private bool ComparesStoredValuesAsTheyAre(ColumnProvenance.BaseColumn column, ScalarExpression other, ScopeChain scopeChain) =>
            IsStoredColumn(column)
            && other switch
            {
                ColumnReferenceExpression reference =>
                    BaseColumnResolver.ResolveBaseColumn(reference, sourcePath, scopeChain, catalog) is { } compared
                    && compared.Type?.Category == column.Type?.Category
                    && IsStoredColumn(compared),
                VariableReference variable => _parameters.TryGetValue(variable.Name, out var type) && type == column.Type?.Category,
                _ => false,
            };

        private bool IsStoredColumn(ColumnProvenance.BaseColumn column) =>
            catalog.Find(column.TableQualifiedName) is { Kind: CatalogTableKind.Table } table
            && table.FindColumn(column.ColumnName, catalog.IdentifierComparer) is { IsComputed: false };

        private sealed class EqualityCollector : TSqlFragmentVisitor
        {
            public List<BooleanComparisonExpression> Comparisons { get; } = [];

            public override void ExplicitVisit(BooleanComparisonExpression node)
            {
                if (node.ComparisonType is BooleanComparisonType.Equals
                    or BooleanComparisonType.NotEqualToBrackets
                    or BooleanComparisonType.NotEqualToExclamation)
                {
                    Comparisons.Add(node);
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(QuerySpecification node)
            {
                _ = node;
            }
        }
    }
}
