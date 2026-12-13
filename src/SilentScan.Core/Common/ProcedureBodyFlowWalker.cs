using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

internal interface IStatementFlowPolicy<TState>
{
    bool IsDeclined(TState state);

    bool IsDone(TState state);

    TState PerStatement(TSqlStatement statement, TState state);

    TState OnReturn(TState state, TSqlStatement statement);

    TState OnThrow(TState state);

    TState OnGoTo(TState state);

    TState CloneForBranch(TState state);

    TState Merge(TState a, TState b);

    int WhileFixpointCap => 1;

    bool StatesEqual(TState a, TState b) => true;

    TState MarkApproximateOnCapExceeded(TState state) => state;

    bool CatchEntersOnlyThroughExplicitRaise => false;

    bool ModelsLoopJumps => false;

    bool ContinuesPastJumps => false;

    TState OnLoopIterationEnd(TState state) => state;

    bool CatchMayEnterFromAnyTryStatement => false;

    void OnLoopBackEdge(WhileStatement loop, TState state)
    {
    }

    IDictionary<(WhileStatement Loop, TState Entering), (TState Exit, TState[] Raised)>? LoopOutcomes => null;

    void OnEnterLoop()
    {
    }

    TState OnLoopJump(TState state) => state;

    TState OnExitLoop(TState state) => state;
}

internal static class ProcedureBodyFlowWalker
{
    public static TState Walk<TState>(
        IList<TSqlStatement> statements, TState state, IStatementFlowPolicy<TState> policy, List<TState>? catchEntries = null)
    {
        foreach (var statement in statements)
        {
            if (policy.IsDeclined(state))
            {
                return state;
            }

            if (policy.IsDone(state))
            {
                continue;
            }

            if (policy.CatchMayEnterFromAnyTryStatement)
            {
                catchEntries?.Add(policy.CloneForBranch(state));
            }

            state = policy.PerStatement(statement, state);

            if (!policy.CatchMayEnterFromAnyTryStatement && RaisesIntoCatch(statement))
            {
                catchEntries?.Add(policy.CloneForBranch(state));
            }

            if (LeavesTheList(statement, policy, catchEntries))
            {
                state = StateAfterLeaving(statement, state, policy);
                if (!policy.ContinuesPastJumps)
                {
                    return state;
                }

                continue;
            }

            state = WalkNested(statement, state, policy, catchEntries);
        }

        return state;
    }

    private static TState WalkNested<TState>(
        TSqlStatement statement, TState state, IStatementFlowPolicy<TState> policy, List<TState>? catchEntries) =>
        statement switch
        {
            BeginEndBlockStatement block => Walk(block.StatementList.Statements, state, policy, catchEntries),
            IfStatement ifStatement => WalkIf(ifStatement, state, policy, catchEntries),
            WhileStatement whileStatement => WalkWhile(whileStatement, state, policy, catchEntries),
            TryCatchStatement tryCatch => WalkTryCatch(tryCatch, state, policy, catchEntries),
            _ => state,
        };

    private static bool LeavesTheList<TState>(TSqlStatement statement, IStatementFlowPolicy<TState> policy, List<TState>? catchEntries) =>
        statement switch
        {
            ReturnStatement or ThrowStatement or GoToStatement => true,
            BreakStatement or ContinueStatement => policy.ModelsLoopJumps,
            RaiseErrorStatement raise => EndsConnection(raise) || (catchEntries is not null && RaisesIntoCatch(raise)),
            _ => false,
        };

    private static TState StateAfterLeaving<TState>(TSqlStatement statement, TState state, IStatementFlowPolicy<TState> policy) =>
        statement switch
        {
            ReturnStatement => policy.OnReturn(state, statement),
            GoToStatement => policy.OnGoTo(state),
            BreakStatement or ContinueStatement => policy.OnLoopJump(state),
            _ => policy.OnThrow(state),
        };

    private static bool RaisesIntoCatch(TSqlStatement statement) =>
        statement is ThrowStatement
        || (statement is RaiseErrorStatement raise && !EndsConnection(raise) && Severity(raise) >= 11);

    private static bool EndsConnection(RaiseErrorStatement statement) =>
        statement.RaiseErrorOptions.HasFlag(RaiseErrorOptions.Log) && Severity(statement) >= 20;

    private static int? Severity(RaiseErrorStatement statement) =>
        statement.SecondParameter is IntegerLiteral literal && int.TryParse(literal.Value, out var level) ? level : null;

    private static TState WalkIf<TState>(
        IfStatement ifStatement, TState enteringState, IStatementFlowPolicy<TState> policy, List<TState>? catchEntries)
    {
        if (policy.IsDeclined(enteringState))
        {
            return enteringState;
        }

        var thenResult = Walk(ToStatementList(ifStatement.ThenStatement), policy.CloneForBranch(enteringState), policy, catchEntries);
        var elseResult = ifStatement.ElseStatement is not null
            ? Walk(ToStatementList(ifStatement.ElseStatement), policy.CloneForBranch(enteringState), policy, catchEntries)
            : enteringState;

        return policy.Merge(thenResult, elseResult);
    }

    private static TState WalkWhile<TState>(
        WhileStatement whileStatement, TState enteringState, IStatementFlowPolicy<TState> policy, List<TState>? catchEntries)
    {
        if (policy.IsDeclined(enteringState))
        {
            return enteringState;
        }

        if (policy.LoopOutcomes is not { } outcomes)
        {
            return WalkLoop(whileStatement, enteringState, policy, catchEntries);
        }

        if (!outcomes.TryGetValue((whileStatement, enteringState), out var outcome))
        {
            var raised = catchEntries is null ? null : new List<TState>();
            var exit = WalkLoop(whileStatement, enteringState, policy, raised);
            outcome = (exit, raised?.Distinct().ToArray() ?? []);
            outcomes[(whileStatement, enteringState)] = outcome;
        }

        catchEntries?.AddRange(outcome.Raised);
        return outcome.Exit;
    }

    private static TState WalkLoop<TState>(
        WhileStatement whileStatement, TState enteringState, IStatementFlowPolicy<TState> policy, List<TState>? catchEntries)
    {
        policy.OnEnterLoop();
        return policy.OnExitLoop(WalkLoopBody(whileStatement, enteringState, policy, catchEntries));
    }

    private static TState WalkLoopBody<TState>(
        WhileStatement whileStatement, TState enteringState, IStatementFlowPolicy<TState> policy, List<TState>? catchEntries)
    {
        var current = enteringState;
        for (var iteration = 0; iteration < policy.WhileFixpointCap; iteration++)
        {
            var bodyResult = policy.OnLoopIterationEnd(
                Walk(ToStatementList(whileStatement.Statement), policy.CloneForBranch(current), policy, catchEntries));
            var next = policy.Merge(enteringState, bodyResult);
            policy.OnLoopBackEdge(whileStatement, next);
            if (policy.CatchMayEnterFromAnyTryStatement)
            {
                catchEntries?.Add(policy.CloneForBranch(next));
            }

            if (policy.StatesEqual(next, current))
            {
                return next;
            }

            current = next;
        }

        return policy.MarkApproximateOnCapExceeded(current);
    }

    private static TState WalkTryCatch<TState>(
        TryCatchStatement tryCatch, TState enteringState, IStatementFlowPolicy<TState> policy, List<TState>? outerCatchEntries)
    {
        if (policy.IsDeclined(enteringState))
        {
            return enteringState;
        }

        if (policy.CatchMayEnterFromAnyTryStatement)
        {
            var anyPointStates = new List<TState> { policy.CloneForBranch(enteringState) };
            var tryEnded = Walk(tryCatch.TryStatements.Statements, policy.CloneForBranch(enteringState), policy, anyPointStates);
            var anyPointEntry = anyPointStates.Aggregate(policy.Merge);
            var catchEnded = Walk(tryCatch.CatchStatements.Statements, anyPointEntry, policy, outerCatchEntries);
            return policy.Merge(tryEnded, catchEnded);
        }

        if (!policy.CatchEntersOnlyThroughExplicitRaise)
        {
            var tryOnly = Walk(tryCatch.TryStatements.Statements, policy.CloneForBranch(enteringState), policy, outerCatchEntries);
            var catchOnly = Walk(tryCatch.CatchStatements.Statements, policy.CloneForBranch(enteringState), policy, outerCatchEntries);
            return policy.Merge(tryOnly, catchOnly);
        }

        var raisedStates = new List<TState>();
        var tryResult = Walk(tryCatch.TryStatements.Statements, policy.CloneForBranch(enteringState), policy, raisedStates);
        if (raisedStates.Count == 0)
        {
            return tryResult;
        }

        var catchEntry = raisedStates.Aggregate(policy.Merge);
        var catchResult = Walk(tryCatch.CatchStatements.Statements, catchEntry, policy, outerCatchEntries);
        return policy.Merge(tryResult, catchResult);
    }

    public static IList<TSqlStatement> ToStatementList(TSqlStatement statement) =>
        statement is BeginEndBlockStatement block ? block.StatementList.Statements : [statement];
}
