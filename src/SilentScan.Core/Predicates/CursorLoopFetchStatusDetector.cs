using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal static class CursorLoopFetchStatusDetector
{
    private const string FetchStatus = "@@FETCH_STATUS";

    internal readonly record struct Hit(
        TSqlStatement Offender, TSqlStatement First, TSqlStatement Last, TSqlStatement? Moved, FetchCursorStatement Fetch, string Message);

    public static IEnumerable<Hit> Detect(IList<TSqlStatement> statements, StringComparer comparer)
    {
        for (var index = 1; index < statements.Count; index++)
        {
            if (statements[index] is not WhileStatement loop || !TestsFetchStatus(loop.Predicate))
            {
                continue;
            }

            if (DrivingCursor(statements, index) is { } cursor && HitFor(loop, cursor, comparer) is { } hit)
            {
                yield return hit;
            }
            else if (UnprimedHit(statements, index, loop) is { } unprimed)
            {
                yield return unprimed;
            }
        }
    }

    private static Hit? UnprimedHit(IList<TSqlStatement> statements, int index, WhileStatement loop)
    {
        if (!TestsForSuccess(loop.Predicate) || FetchesIn(loop) is not [var fetch, ..])
        {
            return null;
        }

        for (var earlier = index - 1; earlier >= 0; earlier--)
        {
            var statement = statements[earlier];
            if (statement is WhileStatement finished && TestsFetchStatus(finished.Predicate) && !LeavesTheIteration(finished))
            {
                return new Hit(
                    loop, loop, loop, null, fetch,
                    $"This loop over cursor '{CursorName(fetch)}' has no FETCH of its own before it, so it tests the status the previous cursor loop ended with and never runs.");
            }

            if (statement is FetchCursorStatement or ExecuteStatement || FetchesIn(statement).Count > 0)
            {
                return null;
            }
        }

        return null;
    }

    private static bool TestsForSuccess(BooleanExpression predicate) =>
        predicate switch
        {
            BooleanParenthesisExpression parenthesis => TestsForSuccess(parenthesis.Expression),
            BooleanComparisonExpression comparison => comparison.ComparisonType == BooleanComparisonType.Equals,
            _ => false,
        };

    private static string? DrivingCursor(IList<TSqlStatement> statements, int loop)
    {
        for (var index = loop - 1; index >= 0; index--)
        {
            if (statements[index] is FetchCursorStatement fetch)
            {
                return CursorName(fetch);
            }

            if (FetchesIn(statements[index]).Count > 0)
            {
                return null;
            }
        }

        return null;
    }

    private static Hit? HitFor(WhileStatement loop, string cursor, StringComparer comparer)
    {
        IList<TSqlStatement> body = loop.Statement is BeginEndBlockStatement block ? block.StatementList.Statements : [loop.Statement];
        var last = body.Count - 1;
        while (last >= 0 && FetchesIn(body[last]).Count == 0)
        {
            if (LeavesTheIteration(body[last]))
            {
                return null;
            }

            last--;
        }

        if (last < 0 || !ReadsAnotherCursor(body[last], cursor, comparer))
        {
            return null;
        }

        for (var own = last - 1; own >= 0; own--)
        {
            if (body[own] is FetchCursorStatement fetch && comparer.Equals(CursorName(fetch), cursor))
            {
                return new Hit(
                    body[last], fetch, body[^1], body[own + 1], fetch,
                    $"The loop driven by cursor '{cursor}' tests @@FETCH_STATUS after another cursor was fetched, so it tests that cursor's status.");
            }
        }

        return null;
    }

    private static bool ReadsAnotherCursor(TSqlStatement statement, string cursor, StringComparer comparer) =>
        statement switch
        {
            FetchCursorStatement fetch => !comparer.Equals(CursorName(fetch), cursor),
            WhileStatement inner => TestsFetchStatus(inner.Predicate)
                && FetchesIn(inner).All(fetch => !comparer.Equals(CursorName(fetch), cursor)),
            _ => false,
        };

    private static string CursorName(FetchCursorStatement fetch) => fetch.Cursor.Name.Value;

    private static bool TestsFetchStatus(BooleanExpression predicate) =>
        predicate switch
        {
            BooleanParenthesisExpression parenthesis => TestsFetchStatus(parenthesis.Expression),
            BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals, FirstExpression: GlobalVariableExpression global, SecondExpression: IntegerLiteral { Value: "0" } } =>
                string.Equals(global.Name, FetchStatus, StringComparison.OrdinalIgnoreCase),
            BooleanComparisonExpression
            {
                ComparisonType: BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation,
                FirstExpression: GlobalVariableExpression global,
                SecondExpression: UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral { Value: "1" } },
            } => string.Equals(global.Name, FetchStatus, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

    private static List<FetchCursorStatement> FetchesIn(TSqlFragment fragment)
    {
        var collector = new FetchCollector();
        fragment.Accept(collector);
        return collector.Fetches;
    }

    private static bool LeavesTheIteration(TSqlStatement statement)
    {
        var collector = new ExitCollector();
        statement.Accept(collector);
        return collector.Found;
    }

    private sealed class FetchCollector : TSqlFragmentVisitor
    {
        public List<FetchCursorStatement> Fetches { get; } = [];

        public override void Visit(FetchCursorStatement node) => Fetches.Add(node);
    }

    private sealed class ExitCollector : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(BreakStatement node) => Found = true;

        public override void Visit(GoToStatement node) => Found = true;

        public override void Visit(ReturnStatement node) => Found = true;

        public override void Visit(ThrowStatement node) => Found = true;
    }
}
