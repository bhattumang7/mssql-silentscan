using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class DateTimeEqualityScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    private const int MillisecondScale = 3;

    private const int FinestScale = 7;

    public static IReadOnlyList<DateTimeEqualityFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<DateTimeEqualityFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private readonly record struct Pair(ScalarExpression DateTimeSide, ScalarExpression FinerSide, SqlType FinerType, bool DateTimeIsFirst);

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : VariableTrackingModuleRule(catalog), IModuleRule
    {
        private readonly Knowledge _atBoundary = OptimizerEnvironment.From(catalog).LanguageAtLeast(LevelSemantics.BoundaryLevel);

        public List<DateTimeEqualityFinding> Findings { get; } = [];

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker)
        {
            if (Kind(node.ComparisonType) is not { } kind)
            {
                return;
            }

            Inspect(node, [(node.FirstExpression, node.SecondExpression, kind)], ComparisonText(kind), walker);
        }

        public void OnBooleanTernaryExpression(BooleanTernaryExpression node, ModuleWalker walker)
        {
            if (node.TernaryExpressionType is not (BooleanTernaryExpressionType.Between or BooleanTernaryExpressionType.NotBetween))
            {
                return;
            }

            Inspect(
                node,
                [
                    (node.FirstExpression, node.SecondExpression, ComparisonKind.GreaterOrEqual),
                    (node.FirstExpression, node.ThirdExpression, ComparisonKind.LessOrEqual),
                ],
                "BETWEEN",
                walker);
        }

        public void OnInPredicate(InPredicate node, ModuleWalker walker) =>
            Inspect(node, [.. node.Values.Select(value => (node.Expression, value, ComparisonKind.Equal))], "IN", walker);

        public void OnDistinctPredicate(DistinctPredicate node, ModuleWalker walker)
        {
            var kind = node.IsNot ? ComparisonKind.Equal : ComparisonKind.NotEqual;
            var text = node.IsNot ? "IS NOT DISTINCT FROM" : "IS DISTINCT FROM";
            Inspect(node, [(node.FirstExpression, node.SecondExpression, kind)], text, walker);
        }

        private void Inspect(
            TSqlFragment node, IReadOnlyList<(ScalarExpression First, ScalarExpression Second, ComparisonKind Kind)> comparisons, string text, ModuleWalker walker)
        {
            var chain = walker.CurrentScopeChain();
            foreach (var (first, second, kind) in comparisons)
            {
                if (_atBoundary != Knowledge.No && kind is not (ComparisonKind.Equal or ComparisonKind.NotEqual))
                {
                    continue;
                }

                if (Classify(first, second, chain) is { } pair && HasColumn(first, second) && Differs(pair, kind))
                {
                    Findings.Add(new DateTimeEqualityFinding(
                        Display(pair.DateTimeSide), Display(pair.FinerSide), pair.FinerType.ToString(), text, Advisory: _atBoundary == Knowledge.No,
                        Catalog.CompatibilityLevel, sourcePath, node.StartLine, node.StartColumn));
                    return;
                }
            }
        }

        private Pair? Classify(ScalarExpression first, ScalarExpression second, ScopeChain chain)
        {
            var firstType = TypeOf(first, chain);
            var secondType = TypeOf(second, chain);
            if (firstType?.Category == SqlTypeCategory.DateTime && IsFiner(secondType))
            {
                return new Pair(first, second, secondType!, DateTimeIsFirst: true);
            }

            return secondType?.Category == SqlTypeCategory.DateTime && IsFiner(firstType)
                ? new Pair(second, first, firstType!, DateTimeIsFirst: false)
                : null;
        }

        private static bool IsFiner(SqlType? type) =>
            type is { Category: SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset }
            && (type.Scale ?? FinestScale) >= MillisecondScale;

        private static bool Differs(Pair pair, ComparisonKind kind)
        {
            var seenFromDateTime = pair.DateTimeIsFirst ? kind : Mirror(kind);
            return FinerLiteralFraction(pair) is not { } fraction || LevelSemantics.ComparisonDiffers(seenFromDateTime, fraction);
        }

        private static long? FinerLiteralFraction(Pair pair)
        {
            var side = pair.FinerSide;
            while (side is ParenthesisExpression paren)
            {
                side = paren.Expression;
            }

            var literal = side switch
            {
                CastCall { Parameter: StringLiteral text } => text.Value,
                TryCastCall { Parameter: StringLiteral text } => text.Value,
                ConvertCall { Parameter: StringLiteral text } => text.Value,
                TryConvertCall { Parameter: StringLiteral text } => text.Value,
                _ => null,
            };
            return literal is not null && LevelSemantics.TryFractionWithinTenMilliseconds(literal, pair.FinerType.Scale ?? FinestScale, out var fraction)
                ? fraction
                : null;
        }

        private static ComparisonKind Mirror(ComparisonKind kind) => kind switch
        {
            ComparisonKind.Less => ComparisonKind.Greater,
            ComparisonKind.LessOrEqual => ComparisonKind.GreaterOrEqual,
            ComparisonKind.Greater => ComparisonKind.Less,
            ComparisonKind.GreaterOrEqual => ComparisonKind.LessOrEqual,
            _ => kind,
        };

        private static ComparisonKind? Kind(BooleanComparisonType type) => type switch
        {
            BooleanComparisonType.Equals or BooleanComparisonType.IsNotDistinctFrom => ComparisonKind.Equal,
            BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation or BooleanComparisonType.IsDistinctFrom => ComparisonKind.NotEqual,
            BooleanComparisonType.LessThan => ComparisonKind.Less,
            BooleanComparisonType.LessThanOrEqualTo => ComparisonKind.LessOrEqual,
            BooleanComparisonType.GreaterThan => ComparisonKind.Greater,
            BooleanComparisonType.GreaterThanOrEqualTo => ComparisonKind.GreaterOrEqual,
            _ => null,
        };

        private static string ComparisonText(ComparisonKind kind) => kind switch
        {
            ComparisonKind.Equal => "=",
            ComparisonKind.NotEqual => "<>",
            ComparisonKind.Less => "<",
            ComparisonKind.LessOrEqual => "<=",
            ComparisonKind.Greater => ">",
            _ => ">=",
        };

        private static bool HasColumn(ScalarExpression first, ScalarExpression second)
        {
            var probe = new ColumnProbe();
            first.Accept(probe);
            second.Accept(probe);
            return probe.Found;
        }

        private static string Display(ScalarExpression expression) =>
            FragmentTextRenderer.SourceText(expression, expression.LastTokenIndex) ?? FragmentTextRenderer.Render(expression);

        private SqlType? TypeOf(ScalarExpression expression, ScopeChain chain) =>
            ScalarExpressionResolver.ResolveScalarType(
                expression, chain, sourcePath, new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, Catalog.TypeAliases, Catalog, VariableTypes));

        private sealed class ColumnProbe : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(ColumnReferenceExpression node) => Found = true;
        }
    }

    public static IReadOnlyList<DateTimeEqualityFinding> ScanSchemaExpressions(DatabaseCatalog catalog)
    {
        var findings = new List<DateTimeEqualityFinding>();
        foreach (var (sourcePath, line, wrappedSql) in LevelSemanticsScanner.EnumerateSchemaQueries(catalog))
        {
            var parsed = SqlScriptParser.ParseText(sourcePath, wrappedSql, initialQuotedIdentifiers: true, catalog.CompatibilityLevel);
            if (parsed.HasErrors)
            {
                continue;
            }

            foreach (var finding in Scan(parsed, catalog))
            {
                findings.Add(finding with { SourcePath = sourcePath, Line = line, Column = 0 });
            }
        }

        return findings;
    }
}
