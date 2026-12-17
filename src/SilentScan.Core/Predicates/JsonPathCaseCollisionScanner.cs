using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class JsonPathCaseCollisionScanner
{
    private static readonly HashSet<string> PathFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "JSON_VALUE",
        "JSON_QUERY",
        "JSON_PATH_EXISTS",
        "JSON_MODIFY",
    };

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<JsonPathCaseCollisionFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<JsonPathCaseCollisionFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column)
                .ThenBy(f => f.PathText, StringComparer.Ordinal),
        ];

    internal static bool EqualIgnoringAsciiCase(string first, string second)
    {
        if (first.Length != second.Length)
        {
            return false;
        }

        for (var i = 0; i < first.Length; i++)
        {
            var a = first[i];
            var b = second[i];
            if (a != b && !(a < 128 && b < 128 && char.ToUpperInvariant(a) == char.ToUpperInvariant(b)))
            {
                return false;
            }
        }

        return true;
    }

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<JsonPathCaseCollisionFinding> Findings { get; } = [];

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var collector = new JsonReturningCalls.Collector(node, PathFunctions);
            node.Accept(collector);
            var context = new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog);
            var seen = new List<(FunctionCall Call, StringLiteral Path)>();
            foreach (var call in collector.Calls.OrderBy(c => c.StartOffset))
            {
                if (!IsJsonColumnCall(call, scopeChain, context, out var path))
                {
                    continue;
                }

                if (seen.FirstOrDefault(s => s.Path.Value != path.Value && EqualIgnoringAsciiCase(s.Path.Value, path.Value)) is { Path: { } first }
                    && JsonReturningCalls.CallTextsWithPath(call, path, "lax " + path.Value) is { } texts)
                {
                    Findings.Add(new JsonPathCaseCollisionFinding(
                        call.FunctionName.Value.ToUpperInvariant(), path.Value, first.Value, texts.Call, texts.Replaced,
                        sourcePath, call.StartLine, call.StartColumn));
                }

                seen.Add((call, path));
            }
        }

        private bool IsJsonColumnCall(
            FunctionCall call, ScopeChain scopeChain, ScalarExpressionResolver.ScalarTypeContext context, out StringLiteral path)
        {
            path = null!;
            if (call.Parameters.Count < 2
                || call.Parameters[1] is not StringLiteral literal
                || !ContainsColumnReference(call.Parameters[0])
                || ScalarExpressionResolver.ResolveScalarType(call.Parameters[0], scopeChain, sourcePath, context) is not { Category: SqlTypeCategory.Json })
            {
                return false;
            }

            path = literal;
            return true;
        }

        private static bool ContainsColumnReference(ScalarExpression expression)
        {
            var finder = new ColumnFinder();
            expression.Accept(finder);
            return finder.Found;
        }

        private sealed class ColumnFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void Visit(ColumnReferenceExpression node)
            {
                if (node.ColumnType == ColumnType.Regular)
                {
                    Found = true;
                }
            }
        }
    }
}
