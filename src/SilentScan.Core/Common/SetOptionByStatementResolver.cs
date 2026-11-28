using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

internal static class SetOptionByStatementResolver
{
    public static Dictionary<TSqlStatement, bool> Resolve(TSqlFragment fragment, SetOptions flag, bool setting) =>
        Observe(fragment, flag, setting).ToDictionary(e => e.Key, e => e.Value.MayBeSet, (IEqualityComparer<TSqlStatement>)ReferenceEqualityComparer.Instance);

    public static Dictionary<TSqlStatement, bool> ResolveCertain(TSqlFragment fragment, SetOptions flag, bool setting) =>
        Observe(fragment, flag, setting).ToDictionary(e => e.Key, e => e.Value.MustBeSet, (IEqualityComparer<TSqlStatement>)ReferenceEqualityComparer.Instance);

    public static (bool MaySet, bool MustSet) ResolveFinal(TSqlFragment fragment, SetOptions flag, bool setting)
    {
        var state = Walk(fragment, new Policy([], flag, setting));
        return (state.MayBeSet, state.MustBeSet);
    }

    private static Dictionary<TSqlStatement, FlowState> Observe(TSqlFragment fragment, SetOptions flag, bool setting)
    {
        var map = new Dictionary<TSqlStatement, FlowState>(ReferenceEqualityComparer.Instance);
        Walk(fragment, new Policy(map, flag, setting));
        return map;
    }

    private static FlowState Walk(TSqlFragment fragment, Policy policy)
    {
        var state = new FlowState(MayBeSet: false, MayBeUnset: true);
        if (fragment is TSqlScript script)
        {
            foreach (var batch in script.Batches)
            {
                state = ProcedureBodyFlowWalker.Walk(batch.Statements, state, policy);
            }
        }

        return state;
    }

    private readonly record struct FlowState(bool MayBeSet, bool MayBeUnset)
    {
        public bool MustBeSet => MayBeSet && !MayBeUnset;

        public FlowState Union(FlowState other) => new(MayBeSet || other.MayBeSet, MayBeUnset || other.MayBeUnset);
    }

    private sealed class Policy(Dictionary<TSqlStatement, FlowState> map, SetOptions flag, bool setting) : IStatementFlowPolicy<FlowState>
    {
        private static StatementList? GetScopedStatementList(TSqlStatement statement) => statement switch
        {
            ProcedureStatementBodyBase p => p.StatementList,
            TriggerStatementBody t => t.StatementList,
            _ => null,
        };

        public bool IsDeclined(FlowState state) => false;

        public bool IsDone(FlowState state) => false;

        public FlowState PerStatement(TSqlStatement statement, FlowState state)
        {
            map[statement] = state.Union(map.GetValueOrDefault(statement));

            if (GetScopedStatementList(statement) is { Statements: var nestedStatements })
            {
                ProcedureBodyFlowWalker.Walk(nestedStatements, new FlowState(MayBeSet: false, MayBeUnset: true), this);
            }

            if (statement is not PredicateSetStatement { Options: var options, IsOn: var isOn } || (options & flag) == 0)
            {
                return state;
            }

            return new FlowState(MayBeSet: isOn == setting, MayBeUnset: isOn != setting);
        }

        public FlowState OnReturn(FlowState state, TSqlStatement statement) => state;

        public FlowState OnThrow(FlowState state) => state;

        public FlowState OnGoTo(FlowState state) => state;

        public FlowState CloneForBranch(FlowState state) => state;

        public FlowState Merge(FlowState a, FlowState b) => a.Union(b);
    }
}
