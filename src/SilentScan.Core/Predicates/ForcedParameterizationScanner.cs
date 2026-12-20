using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class ForcedParameterizationScanner
{
    public static IReadOnlyList<ForcedParameterizationFinding> ScanDynamicStatements(
        SqlParseResult inner, IReadOnlyList<PlaceholderOccurrence> placeholders, string moduleName, FindingConfidence confidence)
    {
        var changing = placeholders
            .Where(p => p.ChangesPerExecution)
            .ToDictionary(p => p, p => "__silentscan_sym_L" + p.Origin.Line.ToString(CultureInfo.InvariantCulture) + "C" + p.Origin.Column.ToString(CultureInfo.InvariantCulture) + "__");
        if (changing.Count == 0)
        {
            return [];
        }

        var rule = new Rule(inner, new ChangingValues(changing), moduleName, confidence);
        var walker = new ModuleWalker(inner.SourcePath, new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        inner.Fragment.Accept(walker);
        inner.Fragment.Accept(new ConstructVisitor(rule));
        var specificSites = rule.Findings
            .Where(f => !CoversWholeClause(f.Kind))
            .Select(f => (f.Line, f.Column))
            .ToHashSet();
        var otherSites = rule.Findings
            .Where(f => f.Kind != ForcedParameterizationFindingKind.ArithmeticOperandLiteral)
            .Select(f => (f.Line, f.Column))
            .ToHashSet();
        return [.. rule.Findings.Where(f =>
            (!CoversWholeClause(f.Kind) || !specificSites.Contains((f.Line, f.Column)))
            && (f.Kind != ForcedParameterizationFindingKind.ArithmeticOperandLiteral || !otherSites.Contains((f.Line, f.Column))))];
    }

    private static bool CoversWholeClause(ForcedParameterizationFindingKind kind) =>
        kind is ForcedParameterizationFindingKind.SelectListLiteral or ForcedParameterizationFindingKind.HavingLiteral;

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    private sealed class ConstructVisitor(Rule rule) : TSqlFragmentVisitor
    {
        public override void Visit(BinaryExpression node) => rule.CheckArithmetic(node);

        public override void Visit(TSEqualCall node) => rule.CheckTsEqual(node);

        public override void Visit(BuiltInFunctionTableReference node) => rule.CheckBuiltInFunctionTable(node);

        public override void Visit(OdbcLiteral node) => rule.CheckOdbcLiteral(node);
    }

    private sealed class ParameterizedComparisonFinder(ChangingValues values) : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(WhereClause node)
        {
            var comparisons = new ComparisonCollector(values);
            node.SearchCondition.Accept(comparisons);
            Found |= comparisons.Found;
        }
    }

    private sealed class ComparisonCollector(ChangingValues values) : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void ExplicitVisit(SelectScalarExpression node)
        {
        }

        public override void ExplicitVisit(LikePredicate node)
        {
        }

        public override void ExplicitVisit(BinaryExpression node)
        {
        }

        public override void Visit(BooleanComparisonExpression node)
        {
            if (IsPlainColumn(node.FirstExpression) && IsConstant(node.SecondExpression)
                || IsPlainColumn(node.SecondExpression) && IsConstant(node.FirstExpression))
            {
                Found = true;
            }
        }

        private bool IsPlainColumn(ScalarExpression expression) =>
            expression is ColumnReferenceExpression && !values.IsBareNonStringValue(expression);

        private bool IsConstant(ScalarExpression expression) =>
            expression is IntegerLiteral or NumericLiteral or RealLiteral or StringLiteral or BinaryLiteral or MoneyLiteral
            || values.IsBareNonStringValue(expression);
    }

    private sealed class ChangingValues(IReadOnlyDictionary<PlaceholderOccurrence, string> tokens)
    {
        public bool IsInLiteral(TSqlFragment fragment) =>
            fragment is Literal literal && literal.Value is { } text && tokens.Values.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));

        public bool IsBareNonStringValue(TSqlFragment fragment) =>
            BareToken(fragment) is { } name
            && tokens.Any(t => string.Equals(t.Value, name, StringComparison.OrdinalIgnoreCase) && t.Key.IsNonTextValue);

        public bool IsValue(TSqlFragment fragment) => IsInLiteral(fragment) || IsBareNonStringValue(fragment);

        public TSqlFragment? FindValue(TSqlFragment root, bool anyBareToken)
        {
            var finder = new Finder(f => IsValue(f) || (anyBareToken && BareToken(f) is { } name && tokens.Values.Contains(name, StringComparer.OrdinalIgnoreCase)));
            root.Accept(finder);
            return finder.Found;
        }

        private static string? BareToken(TSqlFragment fragment) =>
            fragment is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [var identifier] } ? identifier.Value : null;

        private sealed class Finder(Func<TSqlFragment, bool> matches) : TSqlFragmentVisitor
        {
            public TSqlFragment? Found { get; private set; }

            public override void Visit(TSqlFragment fragment)
            {
                if (Found is null && matches(fragment))
                {
                    Found = fragment;
                }
            }
        }
    }

    private sealed class Rule(SqlParseResult inner, ChangingValues values, string moduleName, FindingConfidence confidence) : IModuleRule
    {
        public List<ForcedParameterizationFinding> Findings { get; } = [];

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker) => CheckUnionHint(node);

        public void OnEnterInsertStatementScope(InsertStatement node, ModuleWalker walker) => CheckUnionHint(node);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) => CheckUnionHint(node);

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) => CheckUnionHint(node);

        public void OnEnterMergeStatementScope(MergeStatement node, ScopeChain scopeChain, ModuleWalker walker) => CheckUnionHint(node);

        public void OnLikePredicate(LikePredicate node, ModuleWalker walker)
        {
            AddFirstValue(ForcedParameterizationFindingKind.LikePatternLiteral, node.SecondExpression, "LIKE pattern", anyBareToken: false);
            AddFirstValue(ForcedParameterizationFindingKind.LikePatternLiteral, node.EscapeExpression, "LIKE ESCAPE character", anyBareToken: false);
        }

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters.Count >= 2 && node.FunctionName.Value.Equals("JSON_VALUE", StringComparison.OrdinalIgnoreCase))
            {
                AddFirstValue(ForcedParameterizationFindingKind.JsonValuePathLiteral, node.Parameters[1], "JSON_VALUE path", anyBareToken: false);
            }
        }

        public void OnEnterTopRowFilter(TopRowFilter node, ModuleWalker walker) =>
            AddRowCount(node.Expression, "TOP row count");

        public void OnEnterOffsetClause(OffsetClause node, ModuleWalker walker)
        {
            AddRowCount(node.OffsetExpression, "OFFSET row count");
            AddRowCount(node.FetchExpression, "FETCH row count");
        }

        public void OnEnterSelectScalarExpression(SelectScalarExpression node, ModuleWalker walker)
        {
            if (values.FindValue(node.Expression, anyBareToken: false) is { } value)
            {
                Add(ForcedParameterizationFindingKind.SelectListLiteral, value, "select-list value");
            }
        }

        public void OnEnterHavingClause(HavingClause node, ModuleWalker walker)
        {
            if (values.FindValue(node.SearchCondition, anyBareToken: false) is { } value)
            {
                Add(ForcedParameterizationFindingKind.HavingLiteral, value, "value in a HAVING clause");
            }
        }

        public void OnEnterOrderByClause(OrderByClause node, ModuleWalker walker)
        {
            foreach (var expression in node.OrderByElements.Select(e => e.Expression).Where(e => e is not (Literal or ColumnReferenceExpression)))
            {
                if (values.FindValue(expression, anyBareToken: false) is { } value)
                {
                    Add(ForcedParameterizationFindingKind.OrderByExpressionLiteral, value, "value inside an ORDER BY expression");
                }
            }
        }

        public void OnEnterGroupByClause(GroupByClause node, ModuleWalker walker)
        {
            foreach (var specification in node.GroupingSpecifications
                         .Where(g => g is not ExpressionGroupingSpecification { Expression: ColumnReferenceExpression }))
            {
                if (values.FindValue(specification, anyBareToken: false) is { } value)
                {
                    Add(ForcedParameterizationFindingKind.GroupByExpressionLiteral, value, "value inside a GROUP BY expression");
                }
            }
        }

        public void OnEnterNamedTableReference(NamedTableReference node, ModuleWalker walker)
        {
            AddFirstValue(ForcedParameterizationFindingKind.TableSampleSizeLiteral, node.TableSampleClause?.SampleNumber, "TABLESAMPLE size", anyBareToken: true);
            AddFirstValue(ForcedParameterizationFindingKind.TableSampleSizeLiteral, node.TableSampleClause?.RepeatSeed, "TABLESAMPLE REPEATABLE seed", anyBareToken: true);
        }

        public void OnEnterOutputClause(OutputClause node, ModuleWalker walker) => AddOutputColumns(node.SelectColumns);

        public void OnEnterOutputIntoClause(OutputIntoClause node, ModuleWalker walker) => AddOutputColumns(node.SelectColumns);

        public void CheckArithmetic(BinaryExpression node)
        {
            if (node.BinaryExpressionType is not (BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Multiply or BinaryExpressionType.Divide or BinaryExpressionType.Modulo))
            {
                return;
            }

            foreach (var operand in new[] { node.FirstExpression, node.SecondExpression }.Where(IsFoldable))
            {
                AddFirstValueWhereSimpleParameterizationDoesNotApply(ForcedParameterizationFindingKind.ArithmeticOperandLiteral, operand, "value in an arithmetic operand");
            }
        }

        public void CheckTsEqual(TSEqualCall node)
        {
            AddFirstValueWhereSimpleParameterizationDoesNotApply(ForcedParameterizationFindingKind.TsEqualArgumentLiteral, node.FirstExpression, "TSEQUAL argument");
            AddFirstValueWhereSimpleParameterizationDoesNotApply(ForcedParameterizationFindingKind.TsEqualArgumentLiteral, node.SecondExpression, "TSEQUAL argument");
        }

        public void CheckBuiltInFunctionTable(BuiltInFunctionTableReference node)
        {
            foreach (var parameter in node.Parameters)
            {
                AddFirstValueWhereSimpleParameterizationDoesNotApply(ForcedParameterizationFindingKind.DoubleColonFunctionArgumentLiteral, parameter, "argument of a :: function");
            }
        }

        public void CheckOdbcLiteral(OdbcLiteral node) =>
            AddFirstValueWhereSimpleParameterizationDoesNotApply(ForcedParameterizationFindingKind.OdbcEscapeLiteral, node, "value in an ODBC escape literal");

        private bool IsFoldable(ScalarExpression expression) => expression switch
        {
            Literal => true,
            ColumnReferenceExpression => values.IsBareNonStringValue(expression),
            ParenthesisExpression parenthesis => IsFoldable(parenthesis.Expression),
            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive or UnaryExpressionType.Negative } unary => IsFoldable(unary.Expression),
            BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Multiply or BinaryExpressionType.Divide or BinaryExpressionType.Modulo } binary =>
                IsFoldable(binary.FirstExpression) && IsFoldable(binary.SecondExpression),
            SearchedCaseExpression or SimpleCaseExpression => true,
            CastCall cast => IsFoldable(cast.Parameter),
            ConvertCall { Style: null } convert => IsFoldable(convert.Parameter),
            FunctionCall { CallTarget: null, OverClause: null, WithinGroupClause: null } call => call.Parameters.All(IsFoldable),
            _ => false,
        };

        private void AddFirstValueWhereSimpleParameterizationDoesNotApply(ForcedParameterizationFindingKind kind, TSqlFragment root, string label)
        {
            if (values.FindValue(root, anyBareToken: false) is { } value
                && ForcedParameterizationPosition.EnclosingStatement(inner.Fragment, value.StartOffset) is { } statement
                && (DynamicSqlAutoParameterizationGuard.IsProvablyNotSimpleParameterized(statement) || ForcedParameterizesAnotherValue(statement)))
            {
                Add(kind, value, label);
            }
        }

        private bool ForcedParameterizesAnotherValue(TSqlStatement statement)
        {
            var finder = new ParameterizedComparisonFinder(values);
            statement.Accept(finder);
            return finder.Found;
        }

        public void OnEnterConvertCall(ConvertCall node, ModuleWalker walker) =>
            AddFirstValue(ForcedParameterizationFindingKind.ConvertStyleCodeLiteral, node.Style, "CONVERT style code", anyBareToken: true);

        public void OnEnterTryConvertCall(TryConvertCall node, ModuleWalker walker) =>
            AddFirstValue(ForcedParameterizationFindingKind.ConvertStyleCodeLiteral, node.Style, "TRY_CONVERT style code", anyBareToken: true);

        private void CheckUnionHint(StatementWithCtesAndXmlNamespaces node)
        {
            if (node.OptimizerHints.Any(hint => hint.HintKind is OptimizerHintKind.HashUnion or OptimizerHintKind.MergeUnion or OptimizerHintKind.ConcatUnion))
            {
                AddFirstValue(ForcedParameterizationFindingKind.UnionHintLiteral, node, "value in a statement with a union hint", anyBareToken: false);
            }
        }

        private void AddOutputColumns(IEnumerable<SelectElement> columns)
        {
            foreach (var column in columns.OfType<SelectScalarExpression>())
            {
                AddFirstValue(ForcedParameterizationFindingKind.DmlOutputListLiteral, column.Expression, "OUTPUT clause value", anyBareToken: false);
            }
        }

        private void AddRowCount(ScalarExpression? expression, string label) =>
            AddFirstValue(ForcedParameterizationFindingKind.TopOrPagingLiteral, expression, label, anyBareToken: true);

        private void AddFirstValue(ForcedParameterizationFindingKind kind, TSqlFragment? root, string label, bool anyBareToken)
        {
            if (root is not null && values.FindValue(root, anyBareToken) is { } value)
            {
                Add(kind, value, label);
            }
        }

        private void Add(ForcedParameterizationFindingKind kind, TSqlFragment site, string label)
        {
            if (ForcedParameterizationPosition.EnclosingStatement(inner.Fragment, site.StartOffset) is not { } statement
                || ForcedParameterizationPosition.IsRecompiled(statement)
                || ForcedParameterizationPosition.IsIgnoredByForced(statement)
                || Findings.Exists(f => f.Kind == kind && f.Line == site.StartLine && f.Column == site.StartColumn))
            {
                return;
            }

            Findings.Add(new ForcedParameterizationFinding(
                kind, moduleName, inner.SourcePath, site.StartLine, site.StartColumn,
                $"A changing {label} is spliced into this dynamic SQL string - the engine leaves that position unparameterized even under PARAMETERIZATION FORCED, so each distinct value compiles its own plan.",
                confidence, SourceText(site)));
        }

        private static string SourceText(TSqlFragment fragment) =>
            string.Concat(Enumerable.Range(fragment.FirstTokenIndex, fragment.LastTokenIndex - fragment.FirstTokenIndex + 1).Select(i => fragment.ScriptTokenStream[i].Text));
    }
}
