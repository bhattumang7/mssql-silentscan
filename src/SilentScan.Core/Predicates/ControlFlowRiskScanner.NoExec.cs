using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private void InspectNoExecOn(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            if (node is not ProcedureStatementBody { StatementList: { } list })
            {
                return;
            }

            InspectExecutionSkipSetOption(
                list,
                SetOptions.NoExec,
                ControlFlowRiskFindingKind.NoExecSkipsRestOfModule,
                "SET NOEXEC ON makes the engine skip every later statement of this procedure, with no error or message, until a SET NOEXEC OFF - data changes and result sets after it never run.",
                "SET NOEXEC OFF",
                walker);

            InspectExecutionSkipSetOption(
                list,
                SetOptions.FmtOnly,
                ControlFlowRiskFindingKind.SetFmtOnlyOrParseOnlySkipsExecution,
                "SET FMTONLY ON skips executing every later statement of this procedure, returning only metadata until SET FMTONLY OFF.",
                "SET FMTONLY OFF",
                walker);

            InspectExecutionSkipSetOption(
                list,
                SetOptions.ParseOnly,
                ControlFlowRiskFindingKind.SetFmtOnlyOrParseOnlySkipsExecution,
                "SET PARSEONLY ON executes at parse time and skips running every later statement until SET PARSEONLY OFF.",
                "SET PARSEONLY OFF",
                walker);
        }

        private void InspectExecutionSkipSetOption(
            StatementList list,
            SetOptions targetOption,
            ControlFlowRiskFindingKind kind,
            string detail,
            string replacement,
            ModuleWalker walker)
        {
            if (ContainsJumpOrLabel(list))
            {
                return;
            }

            var statements = new List<TSqlStatement>();
            if (!FlattenPlainBlocks(list.Statements, statements, targetOption))
            {
                return;
            }

            PredicateSetStatement? enabledOn = null;
            var skippedStatements = 0;
            foreach (var statement in statements)
            {
                if (statement is PredicateSetStatement setStatement && (setStatement.Options & targetOption) != 0)
                {
                    if (setStatement.IsOn)
                    {
                        enabledOn ??= setStatement;
                    }
                    else
                    {
                        ReportExecutionSkipSetOption(enabledOn, skippedStatements, kind, detail, replacement, walker);
                        enabledOn = null;
                        skippedStatements = 0;
                    }

                    continue;
                }

                if (enabledOn is null)
                {
                    if (statement is ReturnStatement)
                    {
                        return;
                    }

                    continue;
                }

                if (statement is not (DeclareVariableStatement or DeclareTableVariableStatement or PredicateSetStatement))
                {
                    skippedStatements++;
                }
            }

            ReportExecutionSkipSetOption(enabledOn, skippedStatements, kind, detail, replacement, walker);
        }

        private static bool ContainsJumpOrLabel(StatementList list)
        {
            var finder = new JumpOrLabelFinder();
            list.Accept(finder);
            return finder.Found;
        }

        private static bool FlattenPlainBlocks(IList<TSqlStatement> statements, List<TSqlStatement> flattened, SetOptions targetOption)
        {
            foreach (var statement in statements)
            {
                if (statement is BeginEndBlockStatement block)
                {
                    if (!FlattenPlainBlocks(block.StatementList.Statements, flattened, targetOption))
                    {
                        return false;
                    }

                    continue;
                }

                if (statement is not PredicateSetStatement && ContainsSetOption(statement, targetOption))
                {
                    return false;
                }

                flattened.Add(statement);
            }

            return true;
        }

        private static bool ContainsSetOption(TSqlStatement statement, SetOptions targetOption)
        {
            var finder = new SetOptionFinder(targetOption);
            statement.Accept(finder);
            return finder.Found;
        }

        private void ReportExecutionSkipSetOption(
            PredicateSetStatement? enabledOn,
            int skippedStatements,
            ControlFlowRiskFindingKind kind,
            string detail,
            string replacement,
            ModuleWalker walker)
        {
            if (enabledOn is null || skippedStatements == 0)
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                kind,
                CurrentModule(walker), sourcePath, enabledOn.StartLine, enabledOn.StartColumn,
                detail,
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(enabledOn, enabledOn),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(enabledOn),
                ReplacementFragmentText: replacement));
        }

        private sealed class SetOptionFinder(SetOptions targetOption) : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(PredicateSetStatement node)
            {
                if ((node.Options & targetOption) != 0)
                {
                    Found = true;
                }
            }
        }

        private sealed class JumpOrLabelFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(GoToStatement node) => Found = true;

            public override void ExplicitVisit(LabelStatement node) => Found = true;
        }
    }
}
