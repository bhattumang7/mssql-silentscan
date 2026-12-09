using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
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

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : VariableTrackingModuleRule(catalog), IModuleRule
    {
        public List<DateTimeEqualityFinding> Findings { get; } = [];

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker)
        {
            if (OptimizerEnvironment.Compare(Catalog.CompatibilityLevel, WriteLossClassifier.ExactDateTimeConversionCompatibilityLevel) == Knowledge.No
                || node.ComparisonType is not (BooleanComparisonType.Equals
                    or BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation)
                || node.FirstExpression is not ColumnReferenceExpression && node.SecondExpression is not ColumnReferenceExpression)
            {
                return;
            }

            var scopeChain = walker.CurrentScopeChain();
            if (Resolve(node.FirstExpression, scopeChain) is not { } first || Resolve(node.SecondExpression, scopeChain) is not { } second)
            {
                return;
            }

            if (first.Type.Category == SqlTypeCategory.DateTime && IsFiner(second.Type))
            {
                Add(first, second, node);
            }
            else if (second.Type.Category == SqlTypeCategory.DateTime && IsFiner(first.Type))
            {
                Add(second, first, node);
            }
        }

        private static bool IsFiner(SqlType type) =>
            type.Category is SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset
            && (type.Scale ?? FinestScale) >= MillisecondScale;

        private (string Name, SqlType Type)? Resolve(ScalarExpression expression, ScopeChain scopeChain) => expression switch
        {
            VariableReference variable when VariableTypes.GetValueOrDefault(variable.Name) is { } type => (variable.Name, type),
            ColumnReferenceExpression column
                when BaseColumnResolver.ResolveBaseColumn(column, sourcePath, scopeChain, Catalog) is { Type: { } type } =>
                (string.Join('.', column.MultiPartIdentifier.Identifiers.Select(identifier => identifier.Value)), type),
            _ => null,
        };

        private void Add((string Name, SqlType Type) dateTime, (string Name, SqlType Type) finer, BooleanComparisonExpression node) =>
            Findings.Add(new DateTimeEqualityFinding(
                dateTime.Name, finer.Name, finer.Type.ToString(), sourcePath, node.StartLine, node.StartColumn));
    }
}
