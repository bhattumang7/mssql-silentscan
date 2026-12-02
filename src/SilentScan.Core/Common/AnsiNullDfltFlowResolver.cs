using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

internal static class AnsiNullDfltFlowResolver
{
    public static Dictionary<TSqlStatement, bool?> Resolve(TSqlFragment fragment)
    {
        var map = new Dictionary<TSqlStatement, FlowState>(ReferenceEqualityComparer.Instance);
        if (fragment is TSqlScript script)
        {
            var policy = new Policy(map);
            var state = new FlowState(Reachable: true, Override: null);
            foreach (var batch in script.Batches)
            {
                state = policy.RunScope(batch.Statements, state);
            }
        }

        return map.ToDictionary(e => e.Key, e => e.Value.Override, (IEqualityComparer<TSqlStatement>)ReferenceEqualityComparer.Instance);
    }

    private readonly record struct FlowState(bool Reachable, bool? Override);

    private sealed class Policy(Dictionary<TSqlStatement, FlowState> map) : JumpingFlowPolicy<FlowState>
    {
        protected override FlowState Unreachable => default;

        protected override FlowState ModuleEntry => new(Reachable: true, Override: null);

        protected override FlowState Union(FlowState a, FlowState b)
        {
            if (!a.Reachable)
            {
                return b;
            }

            return !b.Reachable || a == b ? a : new FlowState(Reachable: true, Override: null);
        }

        protected override bool IsReachable(FlowState state) => state.Reachable;

        protected override void Observe(TSqlStatement statement, FlowState state) =>
            map[statement] = Union(state, map.GetValueOrDefault(statement));

        protected override FlowState Apply(TSqlStatement statement, FlowState state)
        {
            if (statement is not PredicateSetStatement { Options: var options, IsOn: var isOn })
            {
                return state;
            }

            if ((options & (SetOptions.AnsiNullDfltOn | SetOptions.AnsiDefaults)) != 0)
            {
                return state with { Override = isOn };
            }

            return (options & SetOptions.AnsiNullDfltOff) != 0 && isOn ? state with { Override = false } : state;
        }
    }
}
