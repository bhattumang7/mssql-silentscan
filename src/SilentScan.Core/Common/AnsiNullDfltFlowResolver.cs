using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

internal enum AnsiNullDfltSetting
{
    Unknown,
    SessionOn,
    SessionOff,
    DatabaseDefault,
}

internal static class AnsiNullDfltFlowResolver
{
    public static Dictionary<TSqlStatement, bool?> Resolve(TSqlFragment fragment) =>
        ResolveSettings(fragment).ToDictionary(
            e => e.Key,
            e => e.Value switch
            {
                AnsiNullDfltSetting.SessionOn => (bool?)true,
                AnsiNullDfltSetting.SessionOff => false,
                _ => null,
            },
            (IEqualityComparer<TSqlStatement>)ReferenceEqualityComparer.Instance);

    public static bool? DefaultNullable(AnsiNullDfltSetting setting, bool? databaseDefault, bool isTempTable) =>
        setting switch
        {
            AnsiNullDfltSetting.SessionOn => true,
            AnsiNullDfltSetting.SessionOff => false,
            AnsiNullDfltSetting.DatabaseDefault => isTempTable ? false : databaseDefault,
            _ => null,
        };

    public static Dictionary<TSqlStatement, AnsiNullDfltSetting> ResolveSettings(TSqlFragment fragment)
    {
        var map = new Dictionary<TSqlStatement, FlowState>(ReferenceEqualityComparer.Instance);
        var policy = new Policy(map);
        SetOptionByStatementResolver.WalkFragment(fragment, policy, new FlowState(Reachable: true, Setting: AnsiNullDfltSetting.SessionOn));

        return map.ToDictionary(e => e.Key, e => e.Value.Setting, (IEqualityComparer<TSqlStatement>)ReferenceEqualityComparer.Instance);
    }

    private readonly record struct FlowState(bool Reachable, AnsiNullDfltSetting Setting);

    private sealed class Policy(Dictionary<TSqlStatement, FlowState> map) : JumpingFlowPolicy<FlowState>
    {
        protected override FlowState Unreachable => default;

        protected override FlowState ModuleEntry => new(Reachable: true, Setting: AnsiNullDfltSetting.SessionOn);

        protected override FlowState Union(FlowState a, FlowState b)
        {
            if (!a.Reachable)
            {
                return b;
            }

            return !b.Reachable || a == b ? a : new FlowState(Reachable: true, Setting: AnsiNullDfltSetting.Unknown);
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
                if (isOn)
                {
                    return state with { Setting = AnsiNullDfltSetting.SessionOn };
                }

                return state.Setting is AnsiNullDfltSetting.SessionOn or AnsiNullDfltSetting.DatabaseDefault
                    ? state with { Setting = AnsiNullDfltSetting.DatabaseDefault }
                    : state;
            }

            if ((options & SetOptions.AnsiNullDfltOff) != 0)
            {
                if (isOn)
                {
                    return state with { Setting = AnsiNullDfltSetting.SessionOff };
                }

                return state.Setting is AnsiNullDfltSetting.SessionOff or AnsiNullDfltSetting.DatabaseDefault
                    ? state with { Setting = AnsiNullDfltSetting.DatabaseDefault }
                    : state;
            }

            return state;
        }
    }
}
