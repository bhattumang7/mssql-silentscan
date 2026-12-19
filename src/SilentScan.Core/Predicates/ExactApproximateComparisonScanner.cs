using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class ExactApproximateComparisonScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<ExactApproximateComparisonFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<ExactApproximateComparisonFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    internal static bool ExceedsApproximateType(SqlType exact, SqlType approximate)
    {
        var digits = approximate.Category == SqlTypeCategory.Real || approximate.Precision is <= 24
            ? SqlType.RealPrecisionDigits
            : SqlType.FloatPrecisionDigits;
        return exact.ExactNumericDigits() > digits;
    }

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        private readonly Dictionary<string, SqlType?> _variables = new(StringComparer.OrdinalIgnoreCase);

        public List<ExactApproximateComparisonFinding> Findings { get; } = [];

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker) => _variables.Clear();

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            _variables.Clear();
            foreach (var parameter in node.Parameters)
            {
                _variables[parameter.VariableName.Value] = SqlTypeReferenceResolver.Resolve(parameter.DataType, null, catalog.TypeAliases);
            }
        }

        public void OnEnterDeclareVariableStatement(DeclareVariableStatement node, ModuleWalker walker)
        {
            foreach (var declaration in node.Declarations)
            {
                _variables[declaration.VariableName.Value] = SqlTypeReferenceResolver.Resolve(declaration.DataType, null, catalog.TypeAliases);
            }
        }

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, Inspect);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, Inspect);

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, Inspect);

        private void Inspect(BooleanExpression searchCondition, ScopeChain scopeChain)
        {
            var collector = new ComparisonCollector();
            searchCondition.Accept(collector);
            foreach (var comparison in collector.Comparisons)
            {
                InspectComparison(comparison, scopeChain);
            }
        }

        private void InspectComparison(BooleanComparisonExpression comparison, ScopeChain scopeChain)
        {
            var left = comparison.FirstExpression is ColumnReferenceExpression first
                ? BaseColumnResolver.ResolveBaseColumn(first, sourcePath, scopeChain, catalog)
                : null;
            var right = comparison.SecondExpression is ColumnReferenceExpression second
                ? BaseColumnResolver.ResolveBaseColumn(second, sourcePath, scopeChain, catalog)
                : null;

            if (right?.Type is { } rightType && IsApproximate(rightType)
                && ResolveOperandType(comparison.FirstExpression, scopeChain) is { } firstType
                && ExceedsApproximateType(firstType, rightType))
            {
                Add(DescribeExact(comparison.FirstExpression, left), firstType, right, rightType, comparison);
            }
            else if (left?.Type is { } leftType && IsApproximate(leftType)
                && ResolveOperandType(comparison.SecondExpression, scopeChain) is { } secondType
                && ExceedsApproximateType(secondType, leftType))
            {
                Add(DescribeExact(comparison.SecondExpression, right), secondType, left, leftType, comparison);
            }
        }

        private SqlType? ResolveOperandType(ScalarExpression expression, ScopeChain scopeChain) =>
            ExpressionTypeInferencer.Resolve(
                expression,
                leaf => leaf switch
                {
                    ColumnReferenceExpression col => BaseColumnResolver.ResolveBaseColumn(col, sourcePath, scopeChain, catalog)?.Type,
                    VariableReference variable when _variables.TryGetValue(variable.Name, out var variableType) => variableType,
                    _ => null,
                },
                catalog.TypeAliases);

        private static string DescribeExact(ScalarExpression expression, ColumnProvenance.BaseColumn? column) =>
            column is not null
                ? $"{column.TableQualifiedName}.{column.ColumnName}"
                : expression switch
                {
                    VariableReference variable => variable.Name,
                    Literal literal => literal.Value,
                    _ => expression.GetType().Name,
                };

        private static bool IsApproximate(SqlType type) => type.Category is SqlTypeCategory.Real or SqlTypeCategory.Float;

        private void Add(string exactColumn, SqlType exactType, ColumnProvenance.BaseColumn approximate, SqlType approximateType, BooleanComparisonExpression comparison) =>
            Findings.Add(new ExactApproximateComparisonFinding(
                exactColumn,
                exactType.ToString(),
                $"{approximate.TableQualifiedName}.{approximate.ColumnName}",
                approximateType.ToString(),
                sourcePath,
                comparison.StartLine,
                comparison.StartColumn));

        private sealed class ComparisonCollector : TSqlFragmentVisitor
        {
            public List<BooleanComparisonExpression> Comparisons { get; } = [];

            public override void ExplicitVisit(BooleanComparisonExpression node)
            {
                Comparisons.Add(node);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(QuerySpecification node)
            {
                _ = node;
            }
        }
    }
}
