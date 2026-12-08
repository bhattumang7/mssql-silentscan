using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class NonSargablePredicateScanner
{
    private const string XmlValueMethod = "value";

    [GeneratedRegex(@"^\(\s*(?<path>(?:/[A-Za-z_][\w.\-]*)+(?:/@[A-Za-z_][\w.\-]*)?)\s*\)\[1\]$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SimpleSingletonPath();

    private sealed partial class Rule
    {
        private bool TryAddSelectiveXmlFinding(BooleanComparisonExpression node, ScopeChain scopeChain, ModuleWalker walker) =>
            TryAddSelectiveXmlSide(node.FirstExpression, node, scopeChain, walker)
            || TryAddSelectiveXmlSide(node.SecondExpression, node, scopeChain, walker);

        private bool TryAddSelectiveXmlSide(ScalarExpression side, BooleanComparisonExpression node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (catalog.SelectiveXmlPaths.Count == 0
                || UnwrapParentheses(side) is not FunctionCall { Parameters: [StringLiteral path, StringLiteral type], CallTarget: MultiPartIdentifierCallTarget target } call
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

            Add(SargabilityFindingKind.SelectiveXmlIndexTypeMismatch, columnName, $"'{type.Value}' -> '{promoted[0].SqlTypeText}'", node, column, scopeChain, walker);
            return true;
        }

        private static bool KeepsPathOut(SqlType requested, SqlType indexed)
        {
            if (IsCharacterCategory(requested.Category) || IsCharacterCategory(indexed.Category))
            {
                return requested.Category != indexed.Category;
            }

            return requested.Category == SqlTypeCategory.Decimal
                && indexed.Category == SqlTypeCategory.Decimal
                && (requested.Precision != indexed.Precision || requested.Scale != indexed.Scale);
        }

        private static bool IsCharacterCategory(SqlTypeCategory category) =>
            category is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar;
    }
}
