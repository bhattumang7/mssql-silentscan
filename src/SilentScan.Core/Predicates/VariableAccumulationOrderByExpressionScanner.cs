using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class VariableAccumulationOrderByExpressionScanner
{
    private static readonly HashSet<string> NonPreservingFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "UPPER", "LOWER", "LTRIM", "RTRIM", "LEN", "DATALENGTH", "ABS", "SIGN", "SQRT", "POWER", "ROUND",
        "SUBSTRING", "LEFT", "RIGHT", "REPLACE", "REVERSE",
    };

    public static IReadOnlyList<VariableAccumulationOrderByExpressionFinding> Scan(SqlParseResult parseResult, DatabaseCatalog? catalog = null)
    {
        catalog ??= new DatabaseCatalog();
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<VariableAccumulationOrderByExpressionFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        private readonly HashSet<string> commonTableExpressionNames = new(catalog.IdentifierComparer);

        public List<VariableAccumulationOrderByExpressionFinding> Findings { get; } = [];

        public void OnEnterTSqlBatch(TSqlBatch node, ModuleWalker walker) =>
            node.Accept(new CommonTableExpressionNameCollector(commonTableExpressionNames));

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (Evaluate(node) is { } finding)
            {
                Findings.Add(finding);
            }
        }

        private VariableAccumulationOrderByExpressionFinding? Evaluate(QuerySpecification node)
        {
            if (node.OrderByClause is not { OrderByElements: { Count: > 0 } orderBy }
                || node.TopRowFilter is not null
                || node.UniqueRowFilter != UniqueRowFilter.NotSpecified
                || node.GroupByClause is not null
                || node.HavingClause is not null
                || node.OffsetClause is not null
                || node.SelectElements.Count == 0
                || !node.SelectElements.All(element => element is SelectSetVariable)
                || node.FromClause is not { TableReferences: [NamedTableReference { TableSampleClause: null } reference] })
            {
                return null;
            }

            var assignments = node.SelectElements.Cast<SelectSetVariable>().ToList();
            if (assignments.Any(a => ContainsUnsupportedConstruct(a.Expression)) || !AssignmentAccumulates(assignments))
            {
                return null;
            }

            if (Common.CteNameHelper.IsCteReference(reference.SchemaObject, commonTableExpressionNames)
                || reference.TableHints.Any(hint => hint.HintKind == TableHintKind.Index)
                || catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(reference.SchemaObject))) is not { Kind: CatalogTableKind.Table } table
                || table.Columns.Any(column => column.IsComputed))
            {
                return null;
            }

            var first = orderBy[0];
            var expression = AstUnwrap.Scalar(first.Expression);
            var aliases = new HashSet<string>(catalog.IdentifierComparer) { SchemaObjectNameHelper.AliasOf(reference), reference.SchemaObject.BaseIdentifier.Value };
            var columns = new ColumnCollector();
            expression.Accept(columns);
            if (columns.Unsupported
                || columns.Columns.Count == 0
                || !columns.Columns.All(c => (c.Qualifier is null || aliases.Contains(c.Qualifier)) && table.FindColumn(c.Name, catalog.IdentifierComparer) is not null)
                || WhereReadsAny(node.WhereClause, columns.Columns.Select(c => c.Name)))
            {
                return null;
            }

            if (NonPreservingShape(expression, table) is not { } shape)
            {
                return null;
            }

            var assigned = assignments.First(a => a.AssignmentKind != AssignmentKind.Equals || ReadsAssigned(a.Expression, assignments)).Variable.Name;
            return new VariableAccumulationOrderByExpressionFinding(
                table.QualifiedName,
                assigned,
                SourceText(first.Expression),
                columns.Columns[0].Name,
                shape,
                sourcePath,
                first.Expression.StartLine,
                first.Expression.StartColumn);
        }

        private string? NonPreservingShape(ScalarExpression expression, CatalogTable table)
        {
            switch (expression)
            {
                case BinaryExpression binary:
                    return BinaryShape(binary, table);
                case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } negative
                    when AstUnwrap.Scalar(negative.Expression) is not Literal:
                    return "unary-minus";
                case FunctionCall { CallTarget: null, OverClause: null } call when NonPreservingFunctions.Contains(call.FunctionName.Value):
                    return "scalar-function";
                case CoalesceExpression:
                    return "coalesce";
                case NullIfExpression:
                    return "nullif";
                case SearchedCaseExpression or SimpleCaseExpression:
                    return "case";
                case IIfCall:
                    return "iif";
                default:
                    return null;
            }
        }

        private string? BinaryShape(BinaryExpression binary, CatalogTable table)
        {
            var left = AstUnwrap.Scalar(binary.FirstExpression);
            var right = AstUnwrap.Scalar(binary.SecondExpression);
            switch (binary.BinaryExpressionType)
            {
                case BinaryExpressionType.Divide or BinaryExpressionType.Modulo:
                    return "division-or-modulo";
                case BinaryExpressionType.Subtract when left is Literal and (IntegerLiteral or NumericLiteral) && right is ColumnReferenceExpression:
                    return "constant-minus-column";
            }

            if (binary.BinaryExpressionType is not (BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Multiply))
            {
                return null;
            }

            if (left is ColumnReferenceExpression && right is ColumnReferenceExpression)
            {
                return IsStringConcatenation(binary, left, right, table) ? "string-concatenation" : "two-column-operands";
            }

            if (binary.BinaryExpressionType == BinaryExpressionType.Add && IsStringConcatenation(binary, left, right, table))
            {
                return "string-concatenation";
            }

            if (binary.BinaryExpressionType == BinaryExpressionType.Multiply
                && (left is ColumnReferenceExpression && NonPositiveIntegerLiteral(right) || right is ColumnReferenceExpression && NonPositiveIntegerLiteral(left)))
            {
                return "multiply-by-non-positive-constant";
            }

            return null;
        }

        private bool IsStringConcatenation(BinaryExpression binary, ScalarExpression left, ScalarExpression right, CatalogTable table) =>
            binary.BinaryExpressionType == BinaryExpressionType.Add
            && IsStringOperand(left, table) && IsStringOperand(right, table)
            && (left is ColumnReferenceExpression || right is ColumnReferenceExpression);

        private bool IsStringOperand(ScalarExpression expression, CatalogTable table) =>
            expression switch
            {
                StringLiteral => true,
                ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } identifiers } =>
                    table.FindColumn(identifiers[^1].Value, catalog.IdentifierComparer) is { Type.IsStringFamily: true },
                _ => false,
            };

        private static bool NonPositiveIntegerLiteral(ScalarExpression expression) =>
            expression switch
            {
                IntegerLiteral literal => long.TryParse(literal.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value == 0,
                UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral } => true,
                _ => false,
            };

        private static bool AssignmentAccumulates(List<SelectSetVariable> assignments) =>
            assignments.Any(a => a.AssignmentKind != AssignmentKind.Equals || ReadsAssigned(a.Expression, assignments));

        private static bool ReadsAssigned(ScalarExpression expression, List<SelectSetVariable> assignments)
        {
            var finder = new VariableReadFinder(assignments.Select(a => a.Variable.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
            expression.Accept(finder);
            return finder.Found;
        }

        private static bool ContainsUnsupportedConstruct(ScalarExpression expression)
        {
            var visitor = new UnsupportedConstructFinder();
            expression.Accept(visitor);
            return visitor.Found;
        }

        private static bool WhereReadsAny(WhereClause? where, IEnumerable<string> columnNames)
        {
            if (where is null)
            {
                return false;
            }

            var names = columnNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var reads = new WhereColumnReader(names);
            where.Accept(reads);
            return reads.Found;
        }

        private static string SourceText(TSqlFragment fragment) =>
            string.Concat(Enumerable.Range(fragment.FirstTokenIndex, fragment.LastTokenIndex - fragment.FirstTokenIndex + 1).Select(i => fragment.ScriptTokenStream[i].Text));

        private sealed class CommonTableExpressionNameCollector(HashSet<string> names) : TSqlFragmentVisitor
        {
            public override void Visit(CommonTableExpression node) => names.Add(node.ExpressionName.Value);
        }

        private sealed class VariableReadFinder(HashSet<string> names) : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(VariableReference node) => Found |= names.Contains(node.Name);
        }

        private sealed class UnsupportedConstructFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(ScalarSubquery node) => Found = true;

            public override void Visit(OverClause node) => Found = true;

            public override void Visit(FunctionCall node) => Found |= node.OverClause is not null || node.WithinGroupClause is not null;
        }

        private sealed class ColumnCollector : TSqlFragmentVisitor
        {
            public List<(string? Qualifier, string Name)> Columns { get; } = [];

            public bool Unsupported { get; private set; }

            public override void Visit(ColumnReferenceExpression node)
            {
                if (node.MultiPartIdentifier is not { Identifiers: { Count: > 0 and <= 2 } identifiers })
                {
                    Unsupported = true;
                    return;
                }

                Columns.Add((identifiers.Count == 2 ? identifiers[0].Value : null, identifiers[^1].Value));
            }

            public override void Visit(VariableReference node) => Unsupported = true;

            public override void Visit(GlobalVariableExpression node) => Unsupported = true;

            public override void Visit(ScalarSubquery node) => Unsupported = true;

            public override void Visit(OverClause node) => Unsupported = true;

            public override void Visit(FunctionCall node)
            {
                if (node.CallTarget is not null || node.OverClause is not null)
                {
                    Unsupported = true;
                }
            }

            public override void Visit(CastCall node) => Unsupported = true;

            public override void Visit(ConvertCall node) => Unsupported = true;

            public override void Visit(TryCastCall node) => Unsupported = true;

            public override void Visit(TryConvertCall node) => Unsupported = true;
        }

        private sealed class WhereColumnReader(HashSet<string> names) : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(ColumnReferenceExpression node) =>
                Found |= node.MultiPartIdentifier is { Identifiers: { Count: > 0 } identifiers } && names.Contains(identifiers[^1].Value);
        }
    }
}
