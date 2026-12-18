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

        private void OnBatch10EnterScope(TSqlBatch batch, ModuleWalker walker)
        {
            var visitor = new Batch10PreScanVisitor(this, walker);
            batch.Accept(visitor);
        }

        private static bool IsColumnsUpdatedCall(ScalarExpression? expression) =>
            UnwrapParens(expression) is FunctionCall { CallTarget: null, FunctionName.Value: var name }
            && name.Equals("COLUMNS_UPDATED", StringComparison.OrdinalIgnoreCase);

        private static List<(string Name, bool IsOutput)> ParseSpExecuteSqlDeclarations(string definition)
        {
            var result = new List<(string, bool)>();
            var depth = 0;
            var start = 0;
            for (var i = 0; i <= definition.Length; i++)
            {
                if (i < definition.Length)
                {
                    var ch = definition[i];
                    if (ch == '(')
                    {
                        depth++;
                    }
                    else if (ch == ')')
                    {
                        depth--;
                    }
                    else if (ch != ',' || depth != 0)
                    {
                        continue;
                    }
                }

                var piece = definition[start..i].Trim();
                start = i + 1;
                if (piece.Length == 0)
                {
                    continue;
                }

                var tokens = piece.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0 || !tokens[0].StartsWith('@'))
                {
                    continue;
                }

                var last = tokens[^1];
                var isOutput = tokens.Length > 2
                    && (last.Equals("OUTPUT", StringComparison.OrdinalIgnoreCase) || last.Equals("OUT", StringComparison.OrdinalIgnoreCase));
                result.Add((tokens[0], isOutput));
            }

            return result;
        }

        private sealed class Batch10PreScanVisitor(Rule owner, ModuleWalker walker) : TSqlFragmentVisitor
        {
            private string? _triggerTable;

            public override void ExplicitVisit(ExecuteStatement node)
            {
                if (node.ExecuteSpecification?.ExecutableEntity is ExecutableProcedureReference
                    {
                        ProcedureReference.ProcedureReference.Name: { } name,
                    } reference)
                {
                    if (name.BaseIdentifier.Value.Equals("sp_executesql", StringComparison.OrdinalIgnoreCase))
                    {
                        InspectSpExecuteSql(node, reference);
                    }
                    else
                    {
                        InspectProcedureCall(node, reference, name);
                    }
                }

                base.ExplicitVisit(node);
            }

            private void InspectProcedureCall(ExecuteStatement node, ExecutableProcedureReference reference, SchemaObjectName name)
            {
                var qualified = owner.Catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(name));
                if (!owner.Catalog.TryGetProcedureParameters(qualified, out var formals))
                {
                    return;
                }

                var byName = formals.ToDictionary(f => f.Name, owner.Catalog.IdentifierComparer);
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
                        owner.EmitBatch6(
                            ControlFlowRiskFindingKind.ProcOutputKeywordOmitted,
                            node,
                            $"Argument {variable.Name} for OUTPUT parameter {formal.Name} of {qualified} is passed without OUTPUT, so the caller's variable keeps its old value",
                            walker);
                        return;
                    }
                }
            }

            private void InspectSpExecuteSql(ExecuteStatement node, ExecutableProcedureReference reference)
            {
                if (reference.Parameters.Count < 3
                    || reference.Parameters[1].ParameterValue is not StringLiteral definition)
                {
                    return;
                }

                var declared = ParseSpExecuteSqlDeclarations(definition.Value);
                var byName = declared.ToDictionary(d => d.Name, d => d.IsOutput, owner.Catalog.IdentifierComparer);
                var cursor = 0;
                for (var i = 2; i < reference.Parameters.Count; i++)
                {
                    var actual = reference.Parameters[i];
                    var isOutputFormal = false;
                    var formalName = string.Empty;
                    if (actual.Variable is { } named)
                    {
                        formalName = named.Name;
                        byName.TryGetValue(formalName, out isOutputFormal);
                    }
                    else if (cursor < declared.Count)
                    {
                        (formalName, isOutputFormal) = declared[cursor++];
                    }

                    if (isOutputFormal && !actual.IsOutput && actual.ParameterValue is VariableReference variable)
                    {
                        owner.EmitBatch6(
                            ControlFlowRiskFindingKind.ProcOutputKeywordOmitted,
                            node,
                            $"Argument {variable.Name} for OUTPUT parameter {formalName} of sp_executesql is passed without OUTPUT, so the caller's variable keeps its old value",
                            walker);
                        return;
                    }
                }
            }

            public override void ExplicitVisit(CreateTriggerStatement node) => VisitTrigger(node, base.ExplicitVisit);

            public override void ExplicitVisit(AlterTriggerStatement node) => VisitTrigger(node, base.ExplicitVisit);

            public override void ExplicitVisit(CreateOrAlterTriggerStatement node) => VisitTrigger(node, base.ExplicitVisit);

            private void VisitTrigger<T>(T node, Action<T> visitBase) where T : TriggerStatementBody
            {
                var previous = _triggerTable;
                _triggerTable = node.TriggerObject?.Name is { } table ? NormalizeObjectKey(table) : null;
                try
                {
                    visitBase(node);
                }
                finally
                {
                    _triggerTable = previous;
                }
            }

            private bool TriggerTableHasMoreThanEightColumns() =>
                _triggerTable is not null
                && owner.Catalog.Find(_triggerTable, walker.CurrentProcScope) is { Columns.Count: > 8 };

            public override void ExplicitVisit(BinaryExpression node)
            {
                if (node.BinaryExpressionType is BinaryExpressionType.BitwiseAnd or BinaryExpressionType.BitwiseOr or BinaryExpressionType.BitwiseXor
                    && (IsColumnsUpdatedCall(node.FirstExpression) || IsColumnsUpdatedCall(node.SecondExpression)))
                {
                    ReportColumnsUpdated(node, "bitwise operator");
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(BooleanComparisonExpression node)
            {
                if ((IsColumnsUpdatedCall(node.FirstExpression) && UnwrapParens(node.SecondExpression) is IntegerLiteral)
                    || (IsColumnsUpdatedCall(node.SecondExpression) && UnwrapParens(node.FirstExpression) is IntegerLiteral))
                {
                    ReportColumnsUpdated(node, "integer comparison");
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CastCall node)
            {
                if (IsColumnsUpdatedCall(node.Parameter) && IsIntegerType(node.DataType))
                {
                    ReportColumnsUpdated(node, "integer conversion");
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ConvertCall node)
            {
                if (IsColumnsUpdatedCall(node.Parameter) && IsIntegerType(node.DataType))
                {
                    ReportColumnsUpdated(node, "integer conversion");
                }

                base.ExplicitVisit(node);
            }

            private static bool IsIntegerType(DataTypeReference type) =>
                type is SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.TinyInt or SqlDataTypeOption.SmallInt or SqlDataTypeOption.Int or SqlDataTypeOption.BigInt };

            private void ReportColumnsUpdated(TSqlFragment node, string use)
            {
                if (TriggerTableHasMoreThanEightColumns())
                {
                    owner.EmitBatch6(
                        ControlFlowRiskFindingKind.ColumnsUpdatedIntegerConversion,
                        node,
                        $"COLUMNS_UPDATED() used in an {use} on a table with more than 8 columns is read as a big-endian integer, so bit tests hit the wrong columns and bytes beyond the integer width are dropped",
                        walker);
                }
            }

            public override void ExplicitVisit(UpdateSpecification node)
            {
                if (node.Target is not null
                    && DmlWriteTargetResolver.FindTable(node.Target, walker.CurrentProcScope, owner.Catalog) is { } table)
                {
                    foreach (var set in node.SetClauses.OfType<AssignmentSetClause>())
                    {
                        if (set.Column?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value is { } columnName
                            && UnwrapParens(set.NewValue) is FunctionCall { CallTarget: null, FunctionName.Value: var function }
                            && SilentNullCryptoFunctions.Contains(function)
                            && table.FindColumn(columnName, owner.Catalog.IdentifierComparer) is { IsNullable: true })
                        {
                            owner.EmitBatch6(
                                ControlFlowRiskFindingKind.CryptoFunctionNullOverwritesColumn,
                                set,
                                $"{function.ToUpperInvariant()} returns NULL instead of raising an error when it fails, so this UPDATE can overwrite nullable column {columnName} with NULL",
                                walker);
                            break;
                        }
                    }
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(GrantStatement node)
            {
                CheckAllPermission(node, node.Permissions);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(DenyStatement node)
            {
                CheckAllPermission(node, node.Permissions);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(RevokeStatement node)
            {
                CheckAllPermission(node, node.Permissions);
                base.ExplicitVisit(node);
            }

            private void CheckAllPermission(TSqlFragment node, IList<Permission> permissions)
            {
                if (permissions.Any(p => p.Identifiers.Count > 0 && p.Identifiers[0].Value.Equals("ALL", StringComparison.OrdinalIgnoreCase)))
                {
                    owner.EmitBatch6(
                        ControlFlowRiskFindingKind.PermissionAllIsNotEveryPermission,
                        node,
                        "The ALL permission is deprecated and does not include every permission on the securable (ALTER, CONTROL, VIEW DEFINITION and TAKE OWNERSHIP are left out)",
                        walker);
                }
            }

            public override void ExplicitVisit(CreateSequenceStatement node)
            {
                CheckSequenceCache(node, node.SequenceOptions);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AlterSequenceStatement node)
            {
                CheckSequenceCache(node, node.SequenceOptions);
                base.ExplicitVisit(node);
            }

            private void CheckSequenceCache(TSqlFragment node, IList<SequenceOption> options)
            {
                if (options.OfType<ScalarExpressionSequenceOption>().Any(o =>
                    o.OptionKind == SequenceOptionKind.Cache && !o.NoValue && UnwrapParens(o.OptionValue) is IntegerLiteral { Value: "1" }))
                {
                    owner.EmitBatch6(
                        ControlFlowRiskFindingKind.SequenceCacheOneBecomesNoCache,
                        node,
                        "CACHE 1 is silently turned into NO CACHE, so every NEXT VALUE FOR writes to disk",
                        walker);
                }
            }

            public override void ExplicitVisit(AlterTableSwitchStatement node)
            {
                InspectSwitchPartition(node, node.SchemaObjectName, node.SourcePartitionNumber);
                if (node.TargetTable is not null)
                {
                    InspectSwitchPartition(node, node.TargetTable, node.TargetPartitionNumber);
                }

                base.ExplicitVisit(node);
            }

            private void InspectSwitchPartition(TSqlFragment node, SchemaObjectName table, ScalarExpression? partitionNumber)
            {
                if (partitionNumber is not null
                    && owner.Catalog.Find(SchemaObjectNameHelper.Qualify(table), walker.CurrentProcScope) is { Kind: CatalogTableKind.Table, PartitionSchemeName: null })
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.PartitioningDdlWarning,
                        node,
                        $"ALTER TABLE SWITCH names a partition number for the unpartitioned table {NormalizeObjectKey(table)}, which is ignored with warning 4903.",
                        FindingConfidence.High,
                        walker);
                }
            }
        }
    }
}
