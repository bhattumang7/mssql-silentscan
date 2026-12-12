using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

internal static class SetOptionByStatementResolver
{
    private const SetOptions SetByAnsiDefaults =
        SetOptions.AnsiNulls | SetOptions.AnsiNullDfltOn | SetOptions.AnsiPadding | SetOptions.AnsiWarnings
        | SetOptions.CursorCloseOnCommit | SetOptions.ImplicitTransactions | SetOptions.QuotedIdentifier;

    public static SetOptions OptionsSetBy(SetOptions named) =>
        (named & SetOptions.AnsiDefaults) != 0 ? named | SetByAnsiDefaults : named;

    public static Dictionary<TSqlStatement, bool> Resolve(TSqlFragment fragment, SetOptions flag, bool setting) =>
        StatesByStatement(fragment, flag, setting).ToDictionary(e => e.Key, e => e.Value.MayBeSet, (IEqualityComparer<TSqlStatement>)ReferenceEqualityComparer.Instance);

    public static Dictionary<TSqlStatement, bool> ResolveCertain(TSqlFragment fragment, SetOptions flag, bool setting) =>
        StatesByStatement(fragment, flag, setting).ToDictionary(e => e.Key, e => e.Value.MustBeSet, (IEqualityComparer<TSqlStatement>)ReferenceEqualityComparer.Instance);

    public static (bool MaySet, bool MustSet) ResolveFinal(TSqlFragment fragment, SetOptions flag, bool setting)
    {
        var state = Walk(fragment, new Policy([], flag, setting));
        return (state.MayBeSet, state.MustBeSet);
    }

    private static Dictionary<TSqlStatement, FlowState> StatesByStatement(TSqlFragment fragment, SetOptions flag, bool setting)
    {
        var map = new Dictionary<TSqlStatement, FlowState>(ReferenceEqualityComparer.Instance);
        Walk(fragment, new Policy(map, flag, setting));
        return map;
    }

    private static FlowState Walk(TSqlFragment fragment, Policy policy) =>
        WalkFragment(fragment, policy, new FlowState(MayBeSet: false, MayBeUnset: true));

    internal static TState WalkFragment<TState>(TSqlFragment fragment, JumpingFlowPolicy<TState> policy, TState initialState)
        where TState : struct, IEquatable<TState>
    {
        var state = initialState;
        if (fragment is TSqlScript script)
        {
            foreach (var batch in script.Batches)
            {
                state = policy.RunScope(batch.Statements, state);
            }
        }
        else if (fragment is StatementList list)
        {
            state = policy.RunScope(list.Statements, state);
        }
        else if (fragment is ProcedureStatementBody proc && proc.StatementList is not null)
        {
            state = policy.RunScope(proc.StatementList.Statements, state);
        }
        else if (fragment is TriggerStatementBody trigger && trigger.StatementList is not null)
        {
            state = policy.RunScope(trigger.StatementList.Statements, state);
        }
        else if (fragment is FunctionStatementBody func && func.StatementList is not null)
        {
            state = policy.RunScope(func.StatementList.Statements, state);
        }

        return state;
    }

    private readonly record struct FlowState(bool MayBeSet, bool MayBeUnset)
    {
        public bool MustBeSet => MayBeSet && !MayBeUnset;

        public FlowState Union(FlowState other) => new(MayBeSet || other.MayBeSet, MayBeUnset || other.MayBeUnset);
    }

    private sealed class Policy(Dictionary<TSqlStatement, FlowState> map, SetOptions flag, bool setting) : JumpingFlowPolicy<FlowState>
    {
        protected override FlowState Unreachable => default;

        protected override FlowState ModuleEntry => new(MayBeSet: false, MayBeUnset: true);

        public override void OnLoopBackEdge(WhileStatement loop, FlowState state) =>
            map[loop] = state.Union(map.GetValueOrDefault(loop));

        protected override FlowState Union(FlowState a, FlowState b) => a.Union(b);

        protected override bool IsReachable(FlowState state) => state != default;

        protected override void Observe(TSqlStatement statement, FlowState state) =>
            map[statement] = state.Union(map.GetValueOrDefault(statement));

        protected override FlowState Apply(TSqlStatement statement, FlowState state)
        {
            if (statement is not PredicateSetStatement { Options: var options, IsOn: var isOn })
            {
                return state;
            }

            if ((OptionsSetBy(options) & flag) != 0)
            {
                return new FlowState(MayBeSet: isOn == setting, MayBeUnset: isOn != setting);
            }

            if ((flag == SetOptions.AnsiNullDfltOn && (options & SetOptions.AnsiNullDfltOff) != 0)
                || (flag == SetOptions.AnsiNullDfltOff && (options & SetOptions.AnsiNullDfltOn) != 0))
            {
                return isOn
                    ? new FlowState(MayBeSet: !setting, MayBeUnset: setting)
                    : new FlowState(MayBeSet: true, MayBeUnset: true);
            }

            return state;
        }
    }
}
