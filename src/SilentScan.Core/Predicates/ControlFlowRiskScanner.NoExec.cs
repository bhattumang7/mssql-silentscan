using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private void InspectNoExecOn(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            if (node is not ProcedureStatementBody { StatementList: { } list } || ContainsJumpOrLabel(list))
            {
                return;
            }

            var statements = new List<TSqlStatement>();
            if (!FlattenPlainBlocks(list.Statements, statements))
            {
                return;
            }

            PredicateSetStatement? noExecOn = null;
            var skippedStatements = 0;
            foreach (var statement in statements)
            {
                if (statement is PredicateSetStatement setStatement && (setStatement.Options & SetOptions.NoExec) != 0)
                {
                    if (setStatement.IsOn)
                    {
                        noExecOn ??= setStatement;
                    }
                    else
                    {
                        ReportNoExecOn(noExecOn, skippedStatements, walker);
                        noExecOn = null;
                        skippedStatements = 0;
                    }

                    continue;
                }

                if (noExecOn is null)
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

            ReportNoExecOn(noExecOn, skippedStatements, walker);
        }

        private static bool ContainsJumpOrLabel(StatementList list)
        {
            var finder = new JumpOrLabelFinder();
            list.Accept(finder);
            return finder.Found;
        }

        private static bool FlattenPlainBlocks(IList<TSqlStatement> statements, List<TSqlStatement> flattened)
        {
            foreach (var statement in statements)
            {
                if (statement is BeginEndBlockStatement block)
                {
                    if (!FlattenPlainBlocks(block.StatementList.Statements, flattened))
                    {
                        return false;
                    }

                    continue;
                }

                if (statement is not PredicateSetStatement && ContainsNoExecSet(statement))
                {
                    return false;
                }

                flattened.Add(statement);
            }

            return true;
        }

        private static bool ContainsNoExecSet(TSqlStatement statement)
        {
            var finder = new NoExecSetFinder();
            statement.Accept(finder);
            return finder.Found;
        }

        private void ReportNoExecOn(PredicateSetStatement? noExecOn, int skippedStatements, ModuleWalker walker)
        {
            if (noExecOn is null || skippedStatements == 0)
            {
                return;
            }

            Findings.Add(new ControlFlowRiskFinding(
                ControlFlowRiskFindingKind.NoExecSkipsRestOfModule,
                CurrentModule(walker), sourcePath, noExecOn.StartLine, noExecOn.StartColumn,
                "SET NOEXEC ON makes the engine skip every later statement of this procedure, with no error or message, until a SET NOEXEC OFF - data changes and result sets after it never run.",
                FindingConfidence.High,
                RewritableFragmentText: GlobalReadAfterResetDetector.TextOf(noExecOn, noExecOn),
                FragmentOffsetInModule: walker.OffsetInCurrentModule(noExecOn),
                ReplacementFragmentText: "SET NOEXEC OFF"));
        }

        private sealed class NoExecSetFinder : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(PredicateSetStatement node)
            {
                if ((node.Options & SetOptions.NoExec) != 0)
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
