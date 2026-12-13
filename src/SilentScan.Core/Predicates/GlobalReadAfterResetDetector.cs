using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal static class GlobalReadAfterResetDetector
{
    internal readonly record struct Hit(
        string GlobalName, GlobalVariableExpression Read, TSqlStatement FirstReset, TSqlStatement LastReset, TSqlStatement? Replacement = null);

    private static readonly string[] TrackedGlobals = ["@@ROWCOUNT", "@@ERROR"];

    public static IEnumerable<Hit> Detect(IList<TSqlStatement> statements)
    {
        for (var index = 1; index < statements.Count; index++)
        {
            var reads = ReadsOf(statements[index]);
            foreach (var global in TrackedGlobals)
            {
                if (HitFor(statements, index, global, reads) is { } hit)
                {
                    yield return hit;
                }
            }

            if (statements[index] is IfStatement branching && FollowsTheProducer(statements, index))
            {
                foreach (var hit in HitsInsideBranches(branching))
                {
                    yield return hit;
                }
            }
        }
    }

    private static Hit? HitFor(IList<TSqlStatement> statements, int index, string global, List<GlobalVariableExpression> reads)
    {
        if (reads.FirstOrDefault(read => string.Equals(read.Name, global, StringComparison.OrdinalIgnoreCase)) is not { } firstRead)
        {
            return null;
        }

        var cursor = index - 1;
        TSqlStatement? nearestReset = null;
        TSqlStatement? earliestReset = null;
        while (cursor >= 0 && (ResetsTheGlobal(statements[cursor], global) || LeavesTheGlobalAlone(statements[cursor])))
        {
            if (ResetsTheGlobal(statements[cursor], global))
            {
                nearestReset ??= statements[cursor];
                earliestReset = statements[cursor];
            }

            cursor--;
        }

        return nearestReset is not null && earliestReset is not null && cursor >= 0 && ProducesTheGlobal(statements[cursor])
            ? new Hit(global, firstRead, earliestReset, nearestReset)
            : null;
    }

    private static bool FollowsTheProducer(IList<TSqlStatement> statements, int index)
    {
        var cursor = index - 1;
        while (cursor >= 0 && LeavesTheGlobalAlone(statements[cursor]))
        {
            cursor--;
        }

        return cursor >= 0 && ProducesTheGlobal(statements[cursor]);
    }

    private static IEnumerable<Hit> HitsInsideBranches(IfStatement branching)
    {
        foreach (var branch in new[] { branching.ThenStatement, branching.ElseStatement })
        {
            if (FirstStatementOf(branch) is not { } first)
            {
                continue;
            }

            var reads = ReadsOf(first);
            foreach (var global in TrackedGlobals)
            {
                if (reads.FirstOrDefault(read => string.Equals(read.Name, global, StringComparison.OrdinalIgnoreCase)) is { } read)
                {
                    yield return new Hit(global, read, branching, branching, first);
                }
            }
        }
    }

    private static TSqlStatement? FirstStatementOf(TSqlStatement? branch) =>
        branch is BeginEndBlockStatement block
            ? FirstStatementOf(block.StatementList.Statements.FirstOrDefault(inner => !LeavesTheGlobalAlone(inner)))
            : branch;

    public static string TextOf(TSqlFragment first, TSqlFragment last) =>
        first.ScriptTokenStream is { } tokens && first.FirstTokenIndex >= 0 && last.LastTokenIndex >= first.FirstTokenIndex
            ? TokenRun(tokens, first.FirstTokenIndex, last.LastTokenIndex)
            : string.Empty;

    public static string TokenRun(IList<TSqlParserToken> tokens, int from, int to) =>
        to < from ? string.Empty : string.Concat(Enumerable.Range(from, to - from + 1).Select(i => tokens[i].Text));

    private static bool LeavesTheGlobalAlone(TSqlStatement statement) =>
        statement is DeclareVariableStatement declare && declare.Declarations.All(declaration => declaration.Value is null);

    private static bool ProducesTheGlobal(TSqlStatement statement) =>
        statement is InsertStatement or UpdateStatement or DeleteStatement or MergeStatement;

    private static bool ResetsTheGlobal(TSqlStatement statement, string global) => statement switch
    {
        PredicateSetStatement or SetVariableStatement or PrintStatement or WaitForStatement
            or BeginTransactionStatement or CommitTransactionStatement => true,
        RaiseErrorStatement raise => raise.SecondParameter is IntegerLiteral { Value: var severity }
            && int.TryParse(severity, System.Globalization.CultureInfo.InvariantCulture, out var level) && level <= 10,
        DeclareVariableStatement declare => declare.Declarations.Any(declaration => declaration.Value is not null),
        SelectStatement select => select.QueryExpression is QuerySpecification { SelectElements: var elements }
            && elements.OfType<SelectSetVariable>().Any() && ReadsOf(statement).Any(read => string.Equals(read.Name, global, StringComparison.OrdinalIgnoreCase)),
        IfStatement ifStatement => BranchLeavesNoValue(ifStatement.ThenStatement, global)
            && (ifStatement.ElseStatement is null || BranchLeavesNoValue(ifStatement.ElseStatement, global)),
        _ => false,
    };

    private static bool BranchLeavesNoValue(TSqlStatement statement, string global) => statement switch
    {
        BeginEndBlockStatement block => block.StatementList.Statements.All(inner => BranchLeavesNoValue(inner, global)),
        ReturnStatement or ThrowStatement => true,
        _ => LeavesTheGlobalAlone(statement) || ResetsTheGlobal(statement, global),
    };

    private static List<GlobalVariableExpression> ReadsOf(TSqlStatement statement)
    {
        var collector = new ReadCollector();
        switch (statement)
        {
            case IfStatement ifStatement:
                ifStatement.Predicate.Accept(collector);
                break;
            case WhileStatement whileStatement:
                whileStatement.Predicate.Accept(collector);
                break;
            case TryCatchStatement or BeginEndBlockStatement:
                break;
            default:
                statement.Accept(collector);
                break;
        }

        return collector.Reads;
    }

    private sealed class ReadCollector : TSqlFragmentVisitor
    {
        public List<GlobalVariableExpression> Reads { get; } = [];

        public override void ExplicitVisit(GlobalVariableExpression node) => Reads.Add(node);

        public override void ExplicitVisit(StatementList node)
        {
            _ = node;
        }
    }
}
