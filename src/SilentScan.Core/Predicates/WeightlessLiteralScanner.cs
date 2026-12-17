using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class WeightlessLiteralScanner
{
    public static IReadOnlyList<WeightlessLiteralFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath) => new(sourcePath);

    internal static IReadOnlyList<WeightlessLiteralFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath) : IModuleRule
    {
        public List<WeightlessLiteralFinding> Findings { get; } = [];

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker)
        {
            var comparison = node.ComparisonType switch
            {
                BooleanComparisonType.Equals => "=",
                BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => "<>",
                _ => null,
            };
            if (comparison is null)
            {
                return;
            }

            Inspect(comparison, node.FirstExpression, [node.SecondExpression], node, walker);
            Inspect(comparison, node.SecondExpression, [node.FirstExpression], node, walker);
        }

        public void OnBooleanTernaryExpression(BooleanTernaryExpression node, ModuleWalker walker)
        {
            if (node.TernaryExpressionType is BooleanTernaryExpressionType.Between or BooleanTernaryExpressionType.NotBetween)
            {
                Inspect("BETWEEN", node.FirstExpression, [node.SecondExpression, node.ThirdExpression], node, walker);
            }
        }

        public void OnLikePredicate(LikePredicate node, ModuleWalker walker) =>
            Inspect("LIKE", node.FirstExpression, [node.SecondExpression], node, walker);

        public void OnInPredicate(InPredicate node, ModuleWalker walker) =>
            Inspect("IN", node.Expression, [.. node.Values], node, walker);

        private static ColumnReferenceExpression WithoutCollate(ColumnReferenceExpression columnRef)
        {
            if (columnRef.Collation is null)
            {
                return columnRef;
            }

            var bare = new ColumnReferenceExpression { ColumnType = columnRef.ColumnType, MultiPartIdentifier = columnRef.MultiPartIdentifier };
            bare.ScriptTokenStream = columnRef.ScriptTokenStream;
            bare.FirstTokenIndex = columnRef.FirstTokenIndex;
            bare.LastTokenIndex = columnRef.LastTokenIndex;
            return bare;
        }

        private static int WeightlessUnits(string value, int version, bool variationSelectorAware)
        {
            var count = 0;
            for (var i = 0; i < value.Length; i++)
            {
                var isVariationSelector = version >= 140 && value[i] == '\uDB40' && i + 1 < value.Length && value[i + 1] is >= '\uDD00' and <= '\uDDEF';
                if (isVariationSelector)
                {
                    if (!variationSelectorAware)
                    {
                        count += 2;
                    }

                    i++;
                    continue;
                }

                if (WeightlessCodeUnits.Contains(version, value[i]))
                {
                    count++;
                }
            }

            return count;
        }

        private static bool IsColumnOperand(ScalarExpression expression) => expression is ColumnReferenceExpression;

        private void Inspect(string comparison, ScalarExpression subject, IReadOnlyList<ScalarExpression> operands, TSqlFragment node, ModuleWalker walker)
        {
            if (subject is not ColumnReferenceExpression columnRef || operands.Any(IsColumnOperand))
            {
                return;
            }

            var literals = operands.OfType<StringLiteral>().Where(literal => literal.IsNational).ToList();
            if (literals.Count == 0)
            {
                return;
            }

            var resolved = walker.ResolveCatalogColumn(WithoutCollate(columnRef), walker.CurrentScopeChain());
            var collation = columnRef.Collation is { } explicitCollation
                ? new Collation(explicitCollation.Value, CollationSource.ExplicitCollateClause)
                : resolved?.Column.Type?.Collation;
            if (resolved is not { } r || collation is null || collation.IsBinary)
            {
                return;
            }

            var version = collation.SortVersion;
            var confidence = FindingConfidence.Medium;
            var fires = false;
            foreach (var literal in literals)
            {
                var weightless = WeightlessUnits(literal.Value, version, collation.IsVariationSelectorAware);
                if (weightless == 0)
                {
                    continue;
                }

                fires = true;
                if (weightless == literal.Value.Length)
                {
                    confidence = FindingConfidence.High;
                    break;
                }
            }

            if (fires)
            {
                Findings.Add(new WeightlessLiteralFinding(comparison, r.TableQualifiedName, r.Column.Name, collation.Name, sourcePath, node.StartLine, node.StartColumn, confidence));
            }
        }
    }
}
