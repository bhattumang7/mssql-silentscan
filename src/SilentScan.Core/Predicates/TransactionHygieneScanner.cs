using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Predicates;

public static class TransactionHygieneScanner
{
    public static IReadOnlyList<TransactionHygieneFinding> Scan(SqlParseResult parseResult)
    {
        var rule = CreateRule(parseResult.SourcePath);
        var walker = new ModuleWalker(parseResult.SourcePath, new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }
    internal static Rule CreateRule(string sourcePath) => new(sourcePath);

    internal static IReadOnlyList<TransactionHygieneFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.BeginTransactionLine)
                .ThenBy(f => f.BeginTransactionColumn)
                .ThenBy(f => f.UnresolvedExitLine)
                .ThenBy(f => f.UnresolvedExitColumn),
        ];


    private readonly record struct FlowState(TSqlStatement? OpenSite, bool Declined, bool ImplicitTransactionsOn, bool XactAbortOn, int TranDepth = 0)
    {
        public static readonly FlowState NotTracking = new(null, false, false, false, 0);
        public static readonly FlowState DeclinedState = new(null, true, false, false, 0);
    }

    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath) : IModuleRule
    {
        public List<TransactionHygieneFinding> Findings { get; } = [];

        public void OnEnterProcedureOrFunctionBody(ProcedureStatementBodyBase node, ModuleWalker walker)
        {
            if (node is ProcedureStatementBody)
            {
                AnalyzeScope(node.StatementList);
            }
        }

        private void AnalyzeScope(StatementList? statementList)
        {

            if (statementList is null)
            {
                return;
            }

            var statements = Unwrap(statementList.Statements);

            var finalState = AnalyzeSequential(statements, FlowState.NotTracking);

            if (finalState is { Declined: false, OpenSite: { } openSite and not BeginTransactionStatement })
            {
                var exitAnchor = statements.Count > 0 ? statements[^1] : openSite;
                Findings.Add(new TransactionHygieneFinding(
                    TransactionHygieneFindingKind.ImplicitTransactionUnresolvedOnSomePath,
                    sourcePath,
                    openSite.StartLine,
                    openSite.StartColumn,
                    exitAnchor.StartLine,
                    exitAnchor.StartColumn));
            }
        }

        private static IList<TSqlStatement> Unwrap(IList<TSqlStatement> statements) =>
            statements is [BeginEndBlockStatement singleBlock] ? singleBlock.StatementList.Statements : statements;

        private static FlowState ApplyTransactionStatement(FlowState state, TSqlStatement statement)
        {
            if (statement is BeginTransactionStatement begin)
            {
                return state.OpenSite is null
                    ? state with { OpenSite = begin, TranDepth = 1 }
                    : state with { TranDepth = state.TranDepth + 1 };
            }

            if (statement is CommitTransactionStatement)
            {
                return state.TranDepth > 1
                    ? state with { TranDepth = state.TranDepth - 1 }
                    : state with { OpenSite = null, TranDepth = 0 };
            }

            return statement is RollbackTransactionStatement { Name: null }
                ? state with { OpenSite = null, TranDepth = 0 }
                : state;
        }

        private FlowState AnalyzeSequential(IList<TSqlStatement> statements, FlowState state)
        {
            foreach (var statement in statements)
            {
                if (state.Declined)
                {
                    return state;
                }

                switch (statement)
                {
                    case PredicateSetStatement { Options: var options, IsOn: var isOn }:
                        state = ApplySetOptions(state, options, isOn);
                        break;

                    case BeginTransactionStatement or CommitTransactionStatement or RollbackTransactionStatement:
                        state = ApplyTransactionStatement(state, statement);
                        break;

                    case ReturnStatement or ThrowStatement:
                        return ExitWithUnresolvedFinding(state, statement);

                    case GoToStatement:

                        return FlowState.DeclinedState;

                    case BeginEndBlockStatement block:
                        state = AnalyzeSequential(block.StatementList.Statements, state);
                        break;

                    case IfStatement ifStatement:
                        state = AnalyzeIf(ifStatement, state);
                        break;

                    case WhileStatement whileStatement:
                        state = AnalyzeWhile(whileStatement, state);
                        break;

                    case TryCatchStatement tryCatch:
                        state = AnalyzeTryCatch(tryCatch, state);
                        break;

                    default:
                        state = MaybeOpenImplicitTransaction(state, statement);
                        break;
                }
            }

            return state;
        }

        private FlowState ExitWithUnresolvedFinding(FlowState state, TSqlStatement exitStatement)
        {
            if (state.OpenSite is { } openSite and not BeginTransactionStatement
                && !Findings.Any(f =>
                    f.BeginTransactionLine == openSite.StartLine
                    && f.BeginTransactionColumn == openSite.StartColumn
                    && f.UnresolvedExitLine == exitStatement.StartLine
                    && f.UnresolvedExitColumn == exitStatement.StartColumn))
            {
                Findings.Add(new TransactionHygieneFinding(
                    TransactionHygieneFindingKind.ImplicitTransactionUnresolvedOnSomePath,
                    sourcePath,
                    openSite.StartLine,
                    openSite.StartColumn,
                    exitStatement.StartLine,
                    exitStatement.StartColumn));
            }

            return state with { OpenSite = null, TranDepth = 0 };
        }

        private static FlowState ApplySetOptions(FlowState state, SetOptions options, bool isOn)
        {
            if ((options & (SetOptions.ImplicitTransactions | SetOptions.AnsiDefaults)) != 0)
            {
                state = state with { ImplicitTransactionsOn = isOn };
            }

            if ((options & SetOptions.XactAbort) != 0)
            {
                state = state with { XactAbortOn = isOn };
            }

            return state;
        }

        private static FlowState MaybeOpenImplicitTransaction(FlowState state, TSqlStatement statement) =>
            state.OpenSite is null && state.ImplicitTransactionsOn && OpensImplicitTransaction(statement)
                ? state with { OpenSite = statement, TranDepth = 1 }
                : state;

        private static bool OpensImplicitTransaction(TSqlStatement statement) => statement switch
        {
            InsertStatement or UpdateStatement or DeleteStatement or MergeStatement or TruncateTableStatement => true,
            BulkInsertStatement or ReceiveStatement => true,
            CreateTableStatement or CreateIndexStatement or AlterIndexStatement => true,
            CreateStatisticsStatement or UpdateStatisticsStatement or DropStatisticsStatement => true,
            CreateViewStatement or CreateOrAlterViewStatement or AlterViewStatement or DropViewStatement => true,
            CreateProcedureStatement or CreateOrAlterProcedureStatement or AlterProcedureStatement or DropProcedureStatement => true,
            CreateFunctionStatement or CreateOrAlterFunctionStatement or AlterFunctionStatement or DropFunctionStatement => true,
            CreateTriggerStatement or CreateOrAlterTriggerStatement or AlterTriggerStatement or DropTriggerStatement => true,
            CreateTypeStatement or DropTypeStatement or CreateSchemaStatement or DropSchemaStatement => true,
            CreateSynonymStatement or DropSynonymStatement or CreateSequenceStatement or AlterSequenceStatement or DropSequenceStatement => true,
            DropTableStatement or DropIndexStatement or AlterTableStatement => true,
            GrantStatement or RevokeStatement => true,
            OpenCursorStatement or FetchCursorStatement => true,
            SelectStatement { Into: not null } => true,
            SelectStatement select => ReadsARealTable(select, select.WithCtesAndXmlNamespaces),
            DeclareVariableStatement declare => declare.Declarations.Any(d => d.Value is not null && ReadsARealTable(d.Value, null)),
            SetVariableStatement { Expression: { } expression } => ReadsARealTable(expression, null),
            _ => false,
        };

        private static bool ReadsARealTable(TSqlFragment fragment, WithCtesAndXmlNamespaces? with)
        {
            var cteNames = (with?.CommonTableExpressions ?? [])
                .Select(c => c.ExpressionName.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var collector = new NamedTableCollector();
            fragment.Accept(collector);
            return collector.ReadsTableVariable
                || collector.Names.Any(n => n.SchemaIdentifier is not null || !cteNames.Contains(n.BaseIdentifier.Value));
        }

        private sealed class NamedTableCollector : TSqlFragmentVisitor
        {
            public List<SchemaObjectName> Names { get; } = [];

            public bool ReadsTableVariable { get; private set; }

            public override void ExplicitVisit(NamedTableReference node)
            {
                Names.Add(node.SchemaObject);
            }

            public override void ExplicitVisit(VariableTableReference node)
            {
                ReadsTableVariable = true;
            }
        }

        private FlowState AnalyzeIf(IfStatement ifStatement, FlowState enteringState)
        {
            if (enteringState.Declined)
            {
                return enteringState;
            }

            var thenResult = AnalyzeSequential(ToStatementList(ifStatement.ThenStatement), enteringState);

            var elseEntering = ImpliesNoOpenTransactionWhenFalse(ifStatement.Predicate)
                ? enteringState with { OpenSite = null }
                : enteringState;

            var elseResult = ifStatement.ElseStatement is not null
                ? AnalyzeSequential(ToStatementList(ifStatement.ElseStatement), elseEntering)
                : elseEntering;

            return MergeBranches(thenResult, elseResult);
        }

        private static bool ImpliesNoOpenTransactionWhenFalse(BooleanExpression predicate)
        {
            while (predicate is BooleanParenthesisExpression parenthesis)
            {
                predicate = parenthesis.Expression;
            }

            if (predicate is not BooleanComparisonExpression comparison)
            {
                return false;
            }

            var (probe, literal, type) = comparison.FirstExpression is IntegerLiteral
                ? (comparison.SecondExpression, comparison.FirstExpression as IntegerLiteral, Mirror(comparison.ComparisonType))
                : (comparison.FirstExpression, comparison.SecondExpression as IntegerLiteral, comparison.ComparisonType);

            if (literal is null)
            {
                return false;
            }

            if (probe is GlobalVariableExpression { Name: var name } && name.Equals("@@TRANCOUNT", StringComparison.OrdinalIgnoreCase))
            {
                return literal.Value == "0" && type is BooleanComparisonType.GreaterThan or BooleanComparisonType.NotEqualToExclamation
                        or BooleanComparisonType.NotEqualToBrackets
                    || literal.Value == "1" && type == BooleanComparisonType.GreaterThanOrEqualTo;
            }

            return probe is FunctionCall { CallTarget: null, FunctionName.Value: var function } && function.Equals("XACT_STATE", StringComparison.OrdinalIgnoreCase)
                && literal.Value == "0" && type is BooleanComparisonType.NotEqualToExclamation or BooleanComparisonType.NotEqualToBrackets;
        }

        private static BooleanComparisonType Mirror(BooleanComparisonType type) => type switch
        {
            BooleanComparisonType.GreaterThan => BooleanComparisonType.LessThan,
            BooleanComparisonType.LessThan => BooleanComparisonType.GreaterThan,
            BooleanComparisonType.GreaterThanOrEqualTo => BooleanComparisonType.LessThanOrEqualTo,
            BooleanComparisonType.LessThanOrEqualTo => BooleanComparisonType.GreaterThanOrEqualTo,
            _ => type,
        };

        private FlowState AnalyzeWhile(WhileStatement whileStatement, FlowState enteringState)
        {
            if (enteringState.Declined)
            {
                return enteringState;
            }

            var bodyStmts = ToStatementList(whileStatement.Statement);
            var head = enteringState;
            var bodyResult = head;
            for (var i = 0; i < 3; i++)
            {
                bodyResult = AnalyzeSequential(bodyStmts, head);
                if (bodyResult.Declined)
                {
                    return FlowState.DeclinedState;
                }

                var nextHead = head with
                {
                    ImplicitTransactionsOn = head.ImplicitTransactionsOn || bodyResult.ImplicitTransactionsOn,
                    XactAbortOn = head.XactAbortOn || bodyResult.XactAbortOn,
                    OpenSite = head.OpenSite ?? bodyResult.OpenSite,
                    TranDepth = head.OpenSite is not null ? head.TranDepth : bodyResult.TranDepth,
                };
                if (nextHead == head)
                {
                    break;
                }

                head = nextHead;
            }

            var exitState = MergeBranches(enteringState, bodyResult);
            return ImpliesNoOpenTransactionWhenFalse(whileStatement.Predicate) ? exitState with { OpenSite = null, TranDepth = 0 } : exitState;
        }

        private FlowState AnalyzeTryCatch(TryCatchStatement tryCatch, FlowState enteringState)
        {
            if (enteringState.Declined)
            {
                return enteringState;
            }

            var tryResult = AnalyzeSequential(tryCatch.TryStatements.Statements, enteringState);
            var catchEnteringState = MergeBranches(enteringState, tryResult) with
            {
                ImplicitTransactionsOn = enteringState.ImplicitTransactionsOn || tryResult.ImplicitTransactionsOn,
            };

            var catchResult = AnalyzeSequential(tryCatch.CatchStatements.Statements, catchEnteringState);

            return MergeBranches(tryResult, catchResult);
        }

        private static FlowState MergeBranches(FlowState a, FlowState b)
        {
            if (a.Declined || b.Declined)
            {
                return FlowState.DeclinedState;
            }

            var implicitTransactionsOn = a.ImplicitTransactionsOn && b.ImplicitTransactionsOn;
            var xactAbortOn = a.XactAbortOn && b.XactAbortOn;

            if (a.OpenSite is null && b.OpenSite is null)
            {
                return FlowState.NotTracking with { ImplicitTransactionsOn = implicitTransactionsOn, XactAbortOn = xactAbortOn };
            }

            if (a.OpenSite is null)
            {
                return b with { ImplicitTransactionsOn = implicitTransactionsOn, XactAbortOn = xactAbortOn };
            }

            if (b.OpenSite is null)
            {
                return a with { ImplicitTransactionsOn = implicitTransactionsOn, XactAbortOn = xactAbortOn };
            }

            return ReferenceEquals(a.OpenSite, b.OpenSite)
                ? a with { ImplicitTransactionsOn = implicitTransactionsOn, XactAbortOn = xactAbortOn, TranDepth = Math.Max(a.TranDepth, b.TranDepth) }
                : FlowState.DeclinedState;
        }

        private static IList<TSqlStatement> ToStatementList(TSqlStatement statement) =>
            statement is BeginEndBlockStatement block ? block.StatementList.Statements : [statement];
    }
}
