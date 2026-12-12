using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class NonSargablePredicateScanner
{
    private const string XmlValueMethod = "value";

    [GeneratedRegex(@"^\(\s*(?<path>(?:/(?:[A-Za-z_][\w.\-]*:)?[A-Za-z_][\w.\-]*)+(?:/(?:@(?:[A-Za-z_][\w.\-]*:)?[A-Za-z_][\w.\-]*|text\(\)))?)\s*\)\[1\]$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SimpleSingletonPath();

    private sealed partial class Rule
    {
        private readonly HashSet<FunctionCall> _reportedSelectiveXmlCalls = [];

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (catalog.SelectiveXmlPaths.Count == 0 || _reportedSelectiveXmlCalls.Contains(node))
            {
                return;
            }

            TryAddSelectiveXmlCall(node, node, walker.CurrentScopeChain(), walker);
        }

        private bool TryAddSelectiveXmlFinding(BooleanComparisonExpression node, ScopeChain scopeChain, ModuleWalker walker) =>
            TryAddSelectiveXmlSide(node.FirstExpression, node, scopeChain, walker)
            || TryAddSelectiveXmlSide(node.SecondExpression, node, scopeChain, walker);

        private bool TryAddSelectiveXmlSide(ScalarExpression side, BooleanComparisonExpression node, ScopeChain scopeChain, ModuleWalker walker) =>
            catalog.SelectiveXmlPaths.Count != 0
            && UnwrapParentheses(side) is FunctionCall call
            && TryAddSelectiveXmlCall(call, node, scopeChain, walker);

        private bool TryAddSelectiveXmlCall(FunctionCall call, TSqlFragment findingNode, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (call is not { Parameters: [StringLiteral path, StringLiteral type], CallTarget: MultiPartIdentifierCallTarget target }
                || call.FunctionName.Value != XmlValueMethod
                || SimpleSingletonPath().Match(path.Value.Trim()) is not { Success: true } match)
            {
                return false;
            }

            var column = new ColumnReferenceExpression { MultiPartIdentifier = target.MultiPartIdentifier };
            if (scopeChain.Count == 0 || ResolveIndexInfo(column, scopeChain, walker).TableQualifiedName is not { } table)
            {
                return false;
            }

            var columnName = ColumnName(column)!;
            var promoted = catalog.SelectiveXmlPaths
                .Where(p => catalog.IdentifierComparer.Equals(p.TableQualifiedName, table)
                    && catalog.IdentifierComparer.Equals(p.ColumnName, columnName)
                    && string.Equals(p.Path, match.Groups["path"].Value, StringComparison.Ordinal))
                .ToList();
            if (promoted.Count == 0
                || MethodCallTypeResolver.ParseXmlValueType(type.Value, typeAliases: null) is not { } requested
                || !promoted.TrueForAll(p => MethodCallTypeResolver.ParseXmlValueType(p.SqlTypeText, typeAliases: null) is { } indexed && KeepsPathOut(requested, indexed)))
            {
                return false;
            }

            _reportedSelectiveXmlCalls.Add(call);
            Add(SargabilityFindingKind.SelectiveXmlIndexTypeMismatch, columnName, $"'{type.Value}' -> '{promoted[0].SqlTypeText}'", findingNode, column, scopeChain, walker);
            return true;
        }

        private static bool KeepsPathOut(SqlType requested, SqlType indexed)
        {
            if (requested.Category == SqlTypeCategory.Decimal && indexed.Category == SqlTypeCategory.Decimal)
            {
                return requested.Precision != indexed.Precision || requested.Scale != indexed.Scale;
            }

            if (IsIntegerCategory(requested.Category) && IsIntegerCategory(indexed.Category))
            {
                return false;
            }

            if (IsCharacterCategory(requested.Category) && IsCharacterCategory(indexed.Category))
            {
                return requested.Category != indexed.Category;
            }

            if (requested.Category != indexed.Category)
            {
                return true;
            }

            if (requested.Category is SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset)
            {
                return requested.Scale != indexed.Scale;
            }

            if (requested.Category is SqlTypeCategory.Binary or SqlTypeCategory.VarBinary)
            {
                return requested.Length != indexed.Length;
            }

            return false;
        }

        private static bool IsIntegerCategory(SqlTypeCategory category) =>
            category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt;

        private static bool IsCharacterCategory(SqlTypeCategory category) =>
            category is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar;
    }
}
