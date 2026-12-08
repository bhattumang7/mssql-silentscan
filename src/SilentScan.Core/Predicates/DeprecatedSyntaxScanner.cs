using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class DeprecatedSyntaxScanner
{
    public static IReadOnlyList<DeprecatedSyntaxFinding> Scan(SqlParseResult parseResult, DatabaseCatalog? catalog = null)
    {
        var rule = CreateRule(parseResult, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog ?? new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(parseResult, rule);
    }

    internal static Rule CreateRule(SqlParseResult parseResult, DatabaseCatalog? catalog = null)
    {
        var moduleQualifiedName = TryGetModuleQualifiedName(parseResult.Fragment);
        var ansiNullsIsOff = catalog is not null
            && moduleQualifiedName is { } qualifiedName
            && catalog.TryGetModuleUsesAnsiNulls(qualifiedName, out var usesAnsiNulls)
            && !usesAnsiNulls;

        var isAdHocScript = moduleQualifiedName is null && HasNoModuleDefinition(parseResult.Fragment);

        return new Rule(parseResult.SourcePath, catalog, ansiNullsIsOff, skipComparisonFindings: isAdHocScript);
    }

    internal static IReadOnlyList<DeprecatedSyntaxFinding> Harvest(SqlParseResult parseResult, Rule rule)
    {
        var findings = new List<DeprecatedSyntaxFinding>();

        findings.AddRange(rule.LiveFindings);

        var moduleQualifiedName = TryGetModuleQualifiedName(parseResult.Fragment);
        var isAdHocScript = moduleQualifiedName is null && HasNoModuleDefinition(parseResult.Fragment);
        if (isAdHocScript && parseResult.Fragment is TSqlScript script)
        {
            findings.AddRange(ScanAdHocAnsiNullComparisons(script, parseResult.SourcePath));
        }

        return
        [
            .. findings
                .OrderBy(f => f.Kind)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];
    }

    private static string? TryGetModuleQualifiedName(TSqlFragment fragment)
    {
        if (fragment is not TSqlScript script)
        {
            return null;
        }

        var collector = new ModuleNameCollector();
        script.Accept(collector);
        return collector.Names is [{ } only] ? only : null;
    }

    private static bool HasNoModuleDefinition(TSqlFragment fragment)
    {
        if (fragment is not TSqlScript script)
        {
            return false;
        }

        var collector = new ModuleNameCollector();
        script.Accept(collector);
        return collector.Names.Count == 0;
    }

    private static List<DeprecatedSyntaxFinding> ScanAdHocAnsiNullComparisons(TSqlScript script, string sourcePath)
    {
        var findings = new List<DeprecatedSyntaxFinding>();
        foreach (var (statement, mayBeOff) in SetOptionByStatementResolver.Resolve(script, SetOptions.AnsiNulls, setting: false))
        {
            if (statement is BeginEndBlockStatement or IfStatement or WhileStatement or TryCatchStatement or PredicateSetStatement)
            {
                continue;
            }

            var visitor = new ComparisonFindingVisitor(sourcePath, mayBeOff);
            statement.Accept(visitor);
            findings.AddRange(visitor.Findings);
        }

        return findings;
    }

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    private static bool IsNullLiteral(ScalarExpression expression) =>
        expression is NullLiteral;

    private static (DeprecatedSyntaxFindingKind Kind, string Detail)? ClassifyComparison(
        BooleanComparisonType comparisonType, bool comparesToNull, bool ansiNullsIsOff)
    {
        switch (comparisonType)
        {
            case BooleanComparisonType.Equals when comparesToNull && !ansiNullsIsOff:
                return (DeprecatedSyntaxFindingKind.EqualsNullComparison,
                    "\"= NULL\" never matches any row under the default ANSI_NULLS ON session setting, including a genuinely NULL value - use \"IS NULL\".");

            case BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation
                when comparesToNull && !ansiNullsIsOff:
                return (DeprecatedSyntaxFindingKind.NotEqualsNullComparison,
                    "\"<> NULL\"/\"!= NULL\" never matches any row under the default ANSI_NULLS ON session setting - use \"IS NOT NULL\".");

            default:
                return null;
        }
    }

    private static DeprecatedSyntaxFinding BuildComparisonFinding(DeprecatedSyntaxFindingKind kind, TSqlFragment node, string detail, string sourcePath) =>
        new(kind, sourcePath, sourcePath, node.StartLine, node.StartColumn, detail,
            FindingConfidence.High);

    private sealed class ComparisonFindingVisitor(string sourcePath, bool ansiNullsIsOff) : TSqlFragmentVisitor
    {
        public List<DeprecatedSyntaxFinding> Findings { get; } = [];

        public override void ExplicitVisit(BooleanComparisonExpression node)
        {
            var comparesToNull = IsNullLiteral(node.SecondExpression) || IsNullLiteral(node.FirstExpression);
            if (ClassifyComparison(node.ComparisonType, comparesToNull, ansiNullsIsOff) is { } result)
            {
                Findings.Add(BuildComparisonFinding(result.Kind, node, result.Detail, sourcePath));
            }

            base.ExplicitVisit(node);
        }
    }

    internal sealed class Rule : IModuleRule
    {
        private readonly string sourcePath;
        private readonly bool ansiNullsIsOff;
        private readonly bool skipComparisonFindings;

        private readonly DatabaseCatalog? catalog;
        private readonly HashSet<(int Line, int Column)> deadBranches = [];

        public Rule(string sourcePath, DatabaseCatalog? catalog, bool ansiNullsIsOff, bool skipComparisonFindings = false)
        {
            this.sourcePath = sourcePath;
            this.catalog = catalog;
            this.ansiNullsIsOff = ansiNullsIsOff;
            this.skipComparisonFindings = skipComparisonFindings;
        }

        public List<DeprecatedSyntaxFinding> Findings { get; } = [];

        public IEnumerable<DeprecatedSyntaxFinding> LiveFindings =>
            Findings.Where(f => f.Kind != DeprecatedSyntaxFindingKind.EqualsNullComparison || !deadBranches.Contains((f.Line, f.Column)));

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, CollectDeadBranches);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, CollectDeadBranches);

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            ModuleWalker.InspectAllPredicateLocations(node, scopeChain, CollectDeadBranches);

        private void CollectDeadBranches(BooleanExpression condition, ScopeChain scopeChain)
        {
            foreach (var conjunct in PredicateTreeWalker.FlattenAnd(condition))
            {
                var arms = FlattenOr(conjunct).ToList();
                if (arms.Count < 2)
                {
                    continue;
                }

                foreach (var comparison in arms.OfType<BooleanComparisonExpression>().Where(arm => ComparesANeverNullColumnToNull(arm, scopeChain)))
                {
                    deadBranches.Add((comparison.StartLine, comparison.StartColumn));
                }
            }
        }

        private static IEnumerable<BooleanExpression> FlattenOr(BooleanExpression expression) => expression switch
        {
            BooleanParenthesisExpression parenthesized => FlattenOr(parenthesized.Expression),
            BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or => FlattenOr(or.FirstExpression).Concat(FlattenOr(or.SecondExpression)),
            _ => [expression],
        };

        private bool ComparesANeverNullColumnToNull(BooleanComparisonExpression comparison, ScopeChain scopeChain)
        {
            var other = IsNullLiteral(comparison.SecondExpression) ? comparison.FirstExpression : comparison.SecondExpression;
            return catalog is not null
                && comparison.ComparisonType == BooleanComparisonType.Equals
                && (IsNullLiteral(comparison.FirstExpression) || IsNullLiteral(comparison.SecondExpression))
                && other is ColumnReferenceExpression reference
                && BaseColumnResolver.ResolveBaseColumn(reference, sourcePath, scopeChain, catalog) is { IsNullableSide: false } column
                && catalog.Find(column.TableQualifiedName)?.FindColumn(column.ColumnName, catalog.IdentifierComparer) is { IsNullable: false };
        }

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker)
        {
            var comparesToNull = IsNullLiteral(node.SecondExpression) || IsNullLiteral(node.FirstExpression);
            if (!skipComparisonFindings && ClassifyComparison(node.ComparisonType, comparesToNull, ansiNullsIsOff) is { } result)
            {
                Add(result.Kind, node, result.Detail);
            }
        }

        private void Add(DeprecatedSyntaxFindingKind kind, TSqlFragment node, string detail) =>
            Findings.Add(BuildComparisonFinding(kind, node, detail, sourcePath));
    }
}
