using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private int _transactionDepth;
        private bool _hasActiveMark;

        private static readonly HashSet<string> ValidAppLockModes = new(StringComparer.OrdinalIgnoreCase)
        {
            "Shared",
            "Update",
            "Exclusive",
            "IntentExclusive",
            "IntentShared",
        };

        private static readonly HashSet<string> ValidAppLockOwners = new(StringComparer.OrdinalIgnoreCase)
        {
            "Transaction",
            "Session",
        };

        private void ResetTransactionMarkTracking()
        {
            _transactionDepth = 0;
            _hasActiveMark = false;
        }

        public void OnEnterSetTextSizeStatement(SetTextSizeStatement node, ModuleWalker walker)
        {
            if (LiteralComparisonFolder.TryFoldToNumeric(node.TextSize) is not { } value
                || decimal.Truncate(value) != value
                || (value != 0m && value >= -1m))
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.SetTextSizeSilentCap,
                CurrentModule(walker),
                sourcePath,
                node.StartLine,
                node.StartColumn,
                $"SET TEXTSIZE {value.ToString(System.Globalization.CultureInfo.InvariantCulture)} silently resets TEXTSIZE to 4096 bytes instead of unlimited (-1), truncating LOB results.",
                FindingConfidence.High));
        }

        public void OnEnterPredicateSetStatement(PredicateSetStatement node, ModuleWalker walker)
        {
            if (!node.IsOn)
            {
                return;
            }

            if ((node.Options & SetOptions.ArithIgnore) != 0)
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.SetArithIgnoreSuppressesWarnings,
                    CurrentModule(walker),
                    sourcePath,
                    node.StartLine,
                    node.StartColumn,
                    "SET ARITHIGNORE ON silently suppresses overflow and divide-by-zero warnings when ARITHABORT and ANSI_WARNINGS are OFF.",
                    FindingConfidence.High));
            }

            if ((node.Options & SetOptions.ForcePlan) != 0)
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.SetForcePlanFreezesJoinOrder,
                    CurrentModule(walker),
                    sourcePath,
                    node.StartLine,
                    node.StartColumn,
                    "SET FORCEPLAN ON forces the query optimizer to join tables in the exact syntactic order they appear in the query.",
                    FindingConfidence.High));
            }
        }

        public void OnEnterBeginTransactionStatement(BeginTransactionStatement node, ModuleWalker walker)
        {
            if (node.MarkDefined)
            {
                if (_transactionDepth > 0 && _hasActiveMark)
                {
                    Findings.Add(new ControlFlowRiskFinding(
                        ControlFlowRiskFindingKind.NestedBeginTranWithMarkIgnored,
                        CurrentModule(walker),
                        sourcePath,
                        node.StartLine,
                        node.StartColumn,
                        "Nested BEGIN TRANSACTION ... WITH MARK silently ignores the WITH MARK option because an outer transaction mark is already active.",
                        FindingConfidence.High));
                }
                else if (_transactionDepth == 0)
                {
                    _hasActiveMark = true;
                }
            }

            _transactionDepth++;
        }

        public void OnEnterCommitTransactionStatement(CommitTransactionStatement node, ModuleWalker walker)
        {
            if (_transactionDepth > 0)
            {
                _transactionDepth--;
                if (_transactionDepth == 0)
                {
                    _hasActiveMark = false;
                }
            }
        }

        public void OnEnterRollbackTransactionStatement(RollbackTransactionStatement node, ModuleWalker walker)
        {
            if (node.Name is null)
            {
                ResetTransactionMarkTracking();
            }
        }

        private void InspectBatch3ExecuteStatement(ExecuteStatement node, ModuleWalker walker)
        {
            if (node.ExecuteSpecification?.ExecutableEntity is not ExecutableProcedureReference { ProcedureReference.ProcedureReference.Name: { } procName } procRef)
            {
                return;
            }

            var baseName = procName.BaseIdentifier.Value;
            if (string.Equals(baseName, "sp_getapplock", StringComparison.OrdinalIgnoreCase) && IsSysOrUnqualified(procName))
            {
                InspectSpGetAppLock(node, procRef, walker);
            }
            else if (string.Equals(baseName, "sp_send_dbmail", StringComparison.OrdinalIgnoreCase) && IsMsdbOrUnqualified(procName))
            {
                InspectSpSendDbMail(node, procRef, walker);
            }
            else if (IsSysOrUnqualified(procName))
            {
                InspectLegacySystemProc(procRef, baseName, walker);
                InspectBatch5Execute(node, procRef, baseName, walker);
            }
        }

        private static bool IsSysOrUnqualified(SchemaObjectName name) =>
            name.SchemaIdentifier is null || string.Equals(name.SchemaIdentifier.Value, "sys", StringComparison.OrdinalIgnoreCase);

        private static bool IsMsdbOrUnqualified(SchemaObjectName name) =>
            (name.DatabaseIdentifier is null || string.Equals(name.DatabaseIdentifier.Value, "msdb", StringComparison.OrdinalIgnoreCase))
            && (name.SchemaIdentifier is null || string.Equals(name.SchemaIdentifier.Value, "dbo", StringComparison.OrdinalIgnoreCase));

        private void InspectSpGetAppLock(ExecuteStatement node, ExecutableProcedureReference procRef, ModuleWalker walker)
        {
            var lockModeParam = FindParameter(procRef.Parameters, "LockMode", 1);
            var lockOwnerParam = FindParameter(procRef.Parameters, "LockOwner", 2);

            if (lockModeParam?.ParameterValue is StringLiteral modeLiteral && !ValidAppLockModes.Contains(modeLiteral.Value))
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.SpGetAppLockPitfall,
                    CurrentModule(walker),
                    sourcePath,
                    node.StartLine,
                    node.StartColumn,
                    $"sp_getapplock with invalid @LockMode '{modeLiteral.Value}' emits a severity-10 message and returns -999 without entering CATCH.",
                    FindingConfidence.High));
                return;
            }

            if (lockOwnerParam?.ParameterValue is StringLiteral ownerLiteral && !ValidAppLockOwners.Contains(ownerLiteral.Value))
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.SpGetAppLockPitfall,
                    CurrentModule(walker),
                    sourcePath,
                    node.StartLine,
                    node.StartColumn,
                    $"sp_getapplock with invalid @LockOwner '{ownerLiteral.Value}' emits a severity-10 message and returns -999 without entering CATCH.",
                    FindingConfidence.High));
                return;
            }

            if (node.ExecuteSpecification.Variable is null)
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.SpGetAppLockPitfall,
                    CurrentModule(walker),
                    sourcePath,
                    node.StartLine,
                    node.StartColumn,
                    "EXEC sp_getapplock without capturing its return code silently ignores lock failures (-1, -2, -3, -999), which never enter TRY...CATCH.",
                    FindingConfidence.High));
            }
        }

        private void InspectSpSendDbMail(ExecuteStatement node, ExecutableProcedureReference procRef, ModuleWalker walker)
        {
            var queryParam = FindParameter(procRef.Parameters, "query", 9);
            var subjectParam = FindParameter(procRef.Parameters, "subject", 4);
            var excludeOutput = FindParameter(procRef.Parameters, "exclude_query_output", 13);
            var appendError = FindParameter(procRef.Parameters, "append_query_error", 14);
            var noTruncate = FindParameter(procRef.Parameters, "query_no_truncate", 18);

            if (subjectParam?.ParameterValue is StringLiteral subjectLiteral && subjectLiteral.Value.Length > 255)
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.SpSendDbMailPitfall,
                    CurrentModule(walker),
                    sourcePath,
                    node.StartLine,
                    node.StartColumn,
                    "sp_send_dbmail truncates @subject at 255 characters (NVARCHAR(255)).",
                    FindingConfidence.High));
                return;
            }

            if (queryParam?.ParameterValue is null or NullLiteral)
            {
                return;
            }

            var isExcludeOutput = IsBitOne(excludeOutput);
            var isAppendError = IsBitOne(appendError);
            if (isExcludeOutput && !isAppendError && node.ExecuteSpecification.Variable is null)
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.SpSendDbMailPitfall,
                    CurrentModule(walker),
                    sourcePath,
                    node.StartLine,
                    node.StartColumn,
                    "sp_send_dbmail with @query, @exclude_query_output = 1, @append_query_error = 0, and no return-code check silently suppresses query errors and skips sending mail.",
                    FindingConfidence.High));
                return;
            }

            var isNoTruncate = IsBitOne(noTruncate);
            if (!isExcludeOutput && !isNoTruncate)
            {
                Findings.Add(new ControlFlowRiskFinding(
                    ControlFlowRiskFindingKind.SpSendDbMailPitfall,
                    CurrentModule(walker),
                    sourcePath,
                    node.StartLine,
                    node.StartColumn,
                    "sp_send_dbmail with @query and @query_no_truncate = 0 (default) silently truncates large variable-length result columns at 256 characters.",
                    FindingConfidence.Medium));
            }
        }

        private void InspectLegacySystemProc(ExecutableProcedureReference procRef, string baseName, ModuleWalker walker)
        {
            if (string.Equals(baseName, "sp_updatestats", StringComparison.OrdinalIgnoreCase))
            {
                var resample = FindParameter(procRef.Parameters, "resample", 0);
                if (resample?.ParameterValue is not StringLiteral lit || !string.Equals(lit.Value, "RESAMPLE", StringComparison.OrdinalIgnoreCase))
                {
                    AddSystemProcFinding(procRef, "sp_updatestats without @resample = 'RESAMPLE' silently downgrades FULLSCAN statistics to default sampling and skips columnstore indexes.", walker);
                }
            }
            else if (string.Equals(baseName, "sp_helptext", StringComparison.OrdinalIgnoreCase))
            {
                AddSystemProcFinding(procRef, "sp_helptext splits lines at 255 characters and ignores lone LF line breaks; use OBJECT_DEFINITION() or sys.sql_modules.", walker);
            }
            else if (string.Equals(baseName, "sp_depends", StringComparison.OrdinalIgnoreCase))
            {
                AddSystemProcFinding(procRef, "sp_depends reads stale sysdepends metadata and misses cross-database or deferred-name dependencies; use sys.dm_sql_referencing_entities.", walker);
            }
            else if (string.Equals(baseName, "sp_rename", StringComparison.OrdinalIgnoreCase))
            {
                AddSystemProcFinding(procRef, "sp_rename updates catalog names without updating sys.sql_modules definitions, leaving module text out of sync.", walker);
            }
            else if (string.Equals(baseName, "sp_addtype", StringComparison.OrdinalIgnoreCase))
            {
                var owner = FindParameter(procRef.Parameters, "owner", 3);
                if (owner?.ParameterValue is StringLiteral ownerLit && !string.Equals(ownerLit.Value, "dbo", StringComparison.OrdinalIgnoreCase))
                {
                    AddSystemProcFinding(procRef, $"sp_addtype silently ignores @owner = '{ownerLit.Value}' and creates the type in dbo schema.", walker);
                }
            }
        }

        private void AddSystemProcFinding(ExecutableProcedureReference procRef, string detail, ModuleWalker walker) =>
            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.SystemProcAntiPattern,
                CurrentModule(walker),
                sourcePath,
                procRef.StartLine,
                procRef.StartColumn,
                detail,
                FindingConfidence.High));

        private static bool IsBitOne(ExecuteParameter? parameter) =>
            parameter?.ParameterValue is { } expr && LiteralComparisonFolder.TryFoldToNumeric(expr) == 1m;

        private static ExecuteParameter? FindParameter(IList<ExecuteParameter> parameters, string name, int positionalIndex)
        {
            var expectedVariable = "@" + name;
            foreach (var parameter in parameters)
            {
                if (parameter.Variable is { Name: var paramName } && string.Equals(paramName, expectedVariable, StringComparison.OrdinalIgnoreCase))
                {
                    return parameter;
                }
            }

            if (positionalIndex < parameters.Count && parameters[positionalIndex].Variable is null)
            {
                return parameters[positionalIndex];
            }

            return null;
        }
    }
}
