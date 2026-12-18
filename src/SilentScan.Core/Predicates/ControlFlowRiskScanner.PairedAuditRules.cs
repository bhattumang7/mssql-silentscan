using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private static readonly HashSet<string> SilentNullCryptoFunctions = new(StringComparer.OrdinalIgnoreCase)
        {
            "ENCRYPTBYCERT", "ENCRYPTBYASYMKEY", "ENCRYPTBYKEY", "DECRYPTBYCERT", "DECRYPTBYASYMKEY", "DECRYPTBYKEY",
            "SIGNBYCERT", "SIGNBYASYMKEY",
        };

        private static ScalarExpression? UnwrapParens(ScalarExpression? expression)
        {
            while (expression is ParenthesisExpression parenthesis)
            {
                expression = parenthesis.Expression;
            }

            return expression;
        }

        private void EmitRewritable(
            ControlFlowRiskFindingKind kind, TSqlFragment node, string detail, ModuleWalker walker,
            TSqlFragment rewritten, string replacement) =>
            Findings.Add(new ControlFlowRiskFinding(
                kind, CurrentModule(walker), sourcePath, node.StartLine, node.StartColumn, detail, FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(rewritten, rewritten),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(rewritten),
                ReplacementFragmentText: replacement));

        private void InspectProcOutputKeywordOmitted(ExecuteStatement node, ModuleWalker walker)
        {
            if (node.ExecuteSpecification?.ExecutableEntity is not ExecutableProcedureReference
                {
                    ProcedureReference.ProcedureReference.Name: { } name,
                } reference
                || name.BaseIdentifier.Value.Equals("sp_executesql", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var qualified = catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(name));
            if (!catalog.TryGetProcedureParameters(qualified, out var formals))
            {
                return;
            }

            var byName = formals.ToDictionary(f => f.Name, catalog.IdentifierComparer);
            var cursor = 0;
            foreach (var actual in reference.Parameters)
            {
                ProcedureParameterInfo? formal = null;
                if (actual.Variable is { } named)
                {
                    byName.TryGetValue(named.Name, out formal);
                }
                else if (cursor < formals.Count)
                {
                    formal = formals[cursor++];
                }

                if (formal is { IsOutput: true } && !actual.IsOutput && actual.ParameterValue is VariableReference variable)
                {
                    EmitRewritable(
                        ControlFlowRiskFindingKind.ProcOutputKeywordOmitted,
                        node,
                        $"Argument {variable.Name} for OUTPUT parameter {formal.Name} of {qualified} is passed without OUTPUT, so the caller's variable keeps its old value.",
                        walker,
                        actual,
                        GlobalReadAfterResetDetector.TextOf(actual, actual) + " OUTPUT");
                    return;
                }
            }
        }

        private void InspectColumnsUpdatedByteOrder(BinaryExpression node, ModuleWalker walker)
        {
            if (node.BinaryExpressionType != BinaryExpressionType.BitwiseAnd
                || UnwrapParens(node.FirstExpression) is not FunctionCall { CallTarget: null, FunctionName.Value: var name }
                || !name.Equals("COLUMNS_UPDATED", StringComparison.OrdinalIgnoreCase)
                || UnwrapParens(node.SecondExpression) is not IntegerLiteral { Value: var mask }
                || !int.TryParse(mask, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var maskValue)
                || maskValue is < 1 or > 255
                || walker.CurrentProcScope is not { } trigger
                || catalog.TriggerEvents.FirstOrDefault(t => catalog.IdentifierComparer.Equals(t.TriggerQualifiedName, trigger)) is not { } triggerEvent
                || catalog.Find(triggerEvent.TableQualifiedName, null) is not { Columns.Count: > 8 })
            {
                return;
            }

            var maskText = GlobalReadAfterResetDetector.TextOf(node.SecondExpression, node.SecondExpression);
            EmitRewritable(
                ControlFlowRiskFindingKind.ColumnsUpdatedByteOrder,
                node,
                "COLUMNS_UPDATED() is read as a big-endian integer, so on a table with more than 8 columns a mask of 255 or less tests the last byte of the bitmask (the highest columns), not columns 1 to 8.",
                walker,
                node,
                $"(CAST(SUBSTRING(COLUMNS_UPDATED(), 1, 1) AS INT) & {maskText})");
        }

        private void InspectCryptoNullOverwrite(AssignmentSetClause node, ModuleWalker walker)
        {
            if (node.Column is null
                || UnwrapParens(node.NewValue) is not FunctionCall { CallTarget: null, FunctionName.Value: var function }
                || !SilentNullCryptoFunctions.Contains(function)
                || walker.ResolveCatalogColumn(node.Column, walker.CurrentScopeChain())?.Column is not { IsNullable: true } column)
            {
                return;
            }

            EmitRewritable(
                ControlFlowRiskFindingKind.CryptoFunctionNullOverwritesColumn,
                node,
                $"{function.ToUpperInvariant()} returns NULL instead of raising an error when it fails, so this UPDATE can overwrite nullable column {column.Name} with NULL.",
                walker,
                node.NewValue,
                $"ISNULL({GlobalReadAfterResetDetector.TextOf(node.NewValue, node.NewValue)}, {GlobalReadAfterResetDetector.TextOf(node.Column, node.Column)})");
        }
    }
}
